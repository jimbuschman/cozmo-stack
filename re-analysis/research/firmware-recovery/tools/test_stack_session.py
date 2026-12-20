"""Join the Windows production stack and the LX106 guest over a loopback-only relay (WSL)."""
import argparse
import base64
import hashlib
import json
from pathlib import Path
import struct
import subprocess

from test_lan_handshake import INTERFACES, trial
from wifi_startup import check, run_fixture


CAPTURE_HASH = "6e1c974a293f7b5d7c0d2f5afbbf52d0d8c724aa1822c5b2011885a212fedfd3"
CASES = ("full", "no_telemetry", "no_animation", "no_head_finish", "no_lift_finish")


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def messages(data):
    ft, body = data[7], data[14:]
    while body:
        if ft in (7, 8, 9):
            kind, size = struct.unpack_from("<BH", body)
            msg, body = body[3:3+size], body[3+size:]
            check(len(msg) == size, "truncated packet")
        else:
            kind, msg, body = ft, body, b""
        yield kind, msg


def samples(capture):
    check(sha(capture) == CAPTURE_HASH, "reference session changed")
    selected = {}
    for row, line in enumerate(capture.open(), 1):
        r = json.loads(line)
        if r["atMs"] > 5050:
            break
        if r["outbound"]:
            continue
        data = base64.b64decode(r["rawBase64"], validate=True)
        for kind,msg in messages(data):
            if kind not in (4, 5) or not msg or msg[0] not in (0xc9,0xee,0xed,0xf1,0xc2,0xd1,0xf0):
                continue
            # Only the first observation of each required report. Motor ID and
            # start/finish distinguish the four distinct calibration reports.
            key = msg.hex() if msg[0] == 0xd1 else f"{msg[0]:02x}"
            selected.setdefault(key, (row, msg, kind == 4))
    check(len(selected) == 10, "unexpected sample set")
    return selected


class Session:
    def __init__(self, case, inputs, dll, resources, interface, metadata, native_animation, corrected):
        self.case, self.inputs, self.interface = case, inputs, interface
        self.metadata = metadata
        self.native_animation, self.corrected = native_animation, corrected
        self.bus = {}
        self.command = ["dotnet.exe", *(subprocess.check_output(["wslpath","-w",p.resolve()],text=True).strip()
                                        for p in (dll, resources))]
        self.seen, self.delivered = {}, {}
        self.ms = 0

    def host_message(self, msg):
        self.seen.setdefault(msg[0], self.ms)
        if self.native_animation and msg[0] in (0x25,0x4b,0x9f):
            return None
        return 0

    def bus_command(self, msg):
        self.bus.setdefault(msg[0],self.ms)
        return 1

    def run(self, receive, enqueue, advance, update, sent, generate_identity, animate):
        first = None
        injected = set()
        sent_count = host_count = 0
        # Times are fixture pacing. The responses are conditional on real
        # host commands observed at the firmware's ProcessMessage boundary.
        triggers = {"c9": (None,150), "ee": (None,150), "ed": (0x25,0),
                    "f1": (0x9f,20), "c2": (0x4b,40), "d1020100": (0x4b,40),
                    "d1030100": (0x4b,40), "d1020000": (0x4b,760),
                    "d1030000": (0x4b,1020), "f0": (0x4b,1040)}
        omit = {"no_telemetry":"f0","no_animation":"f1",
                "no_head_finish":"d1030000","no_lift_finish":"d1020000"}.get(self.case)
        address = None
        if self.metadata:
            del triggers["c9"], triggers["ee"]
        if self.native_animation:
            del triggers["f1"]
        anim_packet = None
        proc = subprocess.Popen(self.command, stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True)
        try:
            for line in proc.stdout:
                if not line.startswith("FIXTURE "):
                    continue
                data = json.loads(line[8:])
                if data["kind"] == "result":
                    observation = data["observation"]
                    break
                if first is None:
                    first = data["ms"]
                now = data["ms"]-first
                advance((now-self.ms)*1000)
                self.ms = now
                for packet in data["packets"]:
                    receive(bytes.fromhex(packet), data["port"])
                    host_count += 1
                if self.metadata and address is None and now >= 150:
                    address = generate_identity()
                for key,(tag,delay) in triggers.items():
                    if key == omit or key in injected:
                        continue
                    clock = self.bus if self.native_animation and tag in (0x25,0x4b) else self.seen
                    when = 0 if tag is None else clock.get(tag)
                    if when is not None and now >= when+delay:
                        row, msg, reliable = self.inputs[key]
                        enqueue(msg, reliable)
                        self.delivered[key] = {"capture_line":row, "ms":now}
                        injected.add(key)
                if self.native_animation and 0x9f in self.seen and omit != "f1":
                    animate()
                update()
                replies = sent[sent_count:]
                local, peer = INTERFACES[self.interface]
                check(all((x["interface"],x["source"],x["destination"],x["source_port"],x["destination_port"])
                          == (self.interface,local,peer,5551,data["port"]) for x in replies),"reply route")
                sent_count = len(sent)
                if self.native_animation and anim_packet is None:
                    for reply in replies:
                        for kind, msg in messages(bytes.fromhex(reply["payload_hex"])):
                            if kind == 5 and msg.startswith(b"\xf1"):
                                anim_packet = msg.hex()
                proc.stdin.write(json.dumps([x["payload_hex"] for x in replies])+"\n")
                proc.stdin.flush()
            else:
                raise RuntimeError(f"stack exited without observation: {proc.wait()}, host commands {self.seen}, inputs {injected}")
            check(proc.wait(timeout=15) == 0,"stack exit")
        finally:
            proc.stdin.close()
            if proc.poll() is None:
                proc.kill()
                proc.wait()
        check(injected == set(triggers)-({omit} if omit else set()), "controller inputs incomplete")
        check(observation["hostReady"] and observation["validated"] and observation["TimeSynced"],"startup")
        expected_metadata = self.metadata or self.inputs["ee"][1][5:]
        check(observation["metadataSha256"] == hashlib.sha256(expected_metadata).hexdigest(), "firmware identity")
        check(observation["ready"] == (omit is None),f"unexpected readiness {observation}")
        flags = {"f0":observation["StateCount"]>0,"f1":observation["AnimationsEnabled"],
                 "d1030000":observation["HeadCalibrated"],"d1020000":observation["LiftCalibrated"]}
        check(all(value == (key != omit)
                  for key,value in flags.items()), f"unexpected gates {observation}")
        if self.native_animation and omit != "f1":
            check(anim_packet and len(bytes.fromhex(anim_packet)) == (16 if self.corrected else 15),"ESP animation layout")
            check(observation["animationDropCount"] == (0x23 if self.corrected else 0),"host drop counter")
        return {"host":observation,"capture_inputs":self.delivered, "guest_metadata_address":address,
                "first_native_animation_message":anim_packet,
                "first_bus_command_ms":{f"{tag:02x}":t for tag,t in self.bus.items()},
                "first_host_command_ms":{f"{tag:02x}":t for tag,t in self.seen.items()},
                "host_datagrams":host_count, "guest_datagrams":sent_count, "route":self.interface}


if __name__ == "__main__":
    p = argparse.ArgumentParser(description=__doc__)
    for arg in ("qemu","nm","folder","capture","dll","resources","output"):
        p.add_argument(arg,type=Path)
    p.add_argument("--only",choices=CASES)
    p.add_argument("--native-animation",action="store_true")
    p.add_argument("--build-evidence",type=Path,default=Path(__file__).resolve().parents[1]/"results/home-wifi.json")
    a = p.parse_args()
    inputs = samples(a.capture)
    reference = json.loads(a.build_evidence.read_text())
    report = {"capture_sha256":CAPTURE_HASH,"stack_dll_sha256":sha(a.dll),
              "robot_dll_sha256":sha(a.dll.with_name("Cozmo.Robot.dll")),"cases":{}}
    matrix = [("custom","station",c) for c in CASES]+[("custom","hotspot","full")]
    if not a.native_animation:
        matrix.append(("control","station","full"))
    for name, interface, case in ([("custom","station",a.only)] if a.only else matrix):
        binfile, elf = (a.folder/(name+ext) for ext in (".bin",".elf"))
        check(sha(binfile)==reference[name]["sha256"] and sha(elf)==reference["package"]["elf_sha256"][name],"image hashes")
        symbols = {}
        for line in subprocess.check_output([a.nm,"-n",elf],text=True).splitlines():
            fields = line.split()
            if len(fields)==3:
                symbols[fields[2]]=int(fields[0],16)
        metadata = None
        if name == "custom":
            package = a.folder/"custom-lab.safe"
            check(sha(package)==reference["package"]["package_sha256"],"lab package hash")
            metadata = package.read_bytes()[:1024].split(b"\0",1)[0]
            check(len(metadata)<1024 and json.loads(metadata)==reference["package"]["metadata"],"lab header")
        corrected = reference["package"]["metadata"]["build"] == "LAB_HOME_ANIM2457"
        session = Session(case, inputs, a.dll, a.resources, interface, metadata, a.native_animation, corrected)
        key = "/".join([name,interface,case])
        print(key,flush=True)
        report["cases"][key] = run_fixture(a.qemu,binfile.read_bytes(),lambda g:trial(g,symbols,interface,True,None,session))
        report["cases"][key]["image_sha256"] = sha(binfile)
    a.output.write_text(json.dumps(report,indent=2)+"\n")
