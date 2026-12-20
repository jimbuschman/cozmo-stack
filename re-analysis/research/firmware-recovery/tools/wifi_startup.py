"""Offline LX106 execution of selected networking paths in two pinned Cozmo images."""
import argparse
import hashlib
import json
from pathlib import Path
import socket
import struct
import subprocess
import tempfile
import time


IROM = 0x40203000
STACK = 0x3ffb0000
FIXTURE = 0x3ffa0000
STOP = 0x40203000
U32 = struct.Struct("<I")
# All code locations are virtual addresses. RAM pointers are read from the
# original PC-relative literal pools. Columns are the 8a9fdc6 build and 2457.
LOCATIONS = {
    "boot_mode_arg": (0x40207ca8, 0x40207e4c),
    "after_mode_call": (0x40207cad, 0x40207e51),
    "sdk_boot": (0x4020f2c0, 0x4020f460),
    "after_auto": (0x4020f306, 0x4020f4a6),
    "mode_set": (0x4020c964, 0x4020cb04),
    "mode_current": (0x4020c978, 0x4020cb18),
    "mode_get": (0x4020c718, 0x4020c8b8),
    "driver_mode": (0x4021fbc8, 0x4021ff60),
    "station_start": (0x40226fbc, 0x40227358),
    "hotspot_start": (0x40221574, 0x4022190c),
    "auto_get": (0x4020d338, 0x4020d4d8),
    "auto_literal": (0x4020d334, 0x4020d4d4),
    "station_connect": (0x4020d44c, 0x4020d5ec),
    "driver_state_literal": (0x4020b97c, 0x4020bb1c),
    "station_readiness": (0x4020b4ec, 0x4020b694),
    "radio_join": (0x402273a8, 0x40227744),
    "flags": (0x40208450, 0x402085f4),
    "config_init": (0x40208284, 0x40208428),
    "config_string": (0x40208350, 0x402084f4),
    "sdk_ap_get": (0x4020d9cc, 0x4020db6c),
    "sdk_sta_get": (0x4020cca4, 0x4020ce44),
    "snprintf": (0x4020fa34, 0x4020fbd4),
    "memcpy_literal": (0x402034a4, 0x40203a8c),
    "memset_literal": (0x40203030, 0x40203030),
    "runtime_mode_dispatch": (0x4020c740, 0x4020c8e0),
    "sdk_settings_literal": (0x4020b8e8, 0x4020ba88),
    "sdk_initialized_literal": (0x4020c864, 0x4020ca04),
    "sta_config": (0x4020d130, 0x4020d2d0),
    "reconnect_policy": (0x4020d5d0, 0x4020d770),
    "station_dhcp": (0x4020c57c, 0x4020c71c),
    "ap_config": (0x4020dd4c, 0x4020deec),
    "event": (0x40207944, 0x40207a9c),
    "client_idle": (0x402077b5, 0x40207991),
    "timestamp_literal": (0x402076f8, 0x402078d0),
    "timer_literal": (0x4020370c, 0x40203450),
    "printf_literal": (0x402034a0, 0x40203854),
    "after_client": (0x402077e4, 0x402079c0),
}
HASHES = ("08692c7adc285c78a6603054625c80c78521a42f72fbc338a0a7e6b018fb83e0",
          "96c411b5892ccefb055961d58f541db91084a2b9c9a3743779e00e898072f8ce")


def check(condition, message):
    if not condition:
        raise ValueError(message)


class Guest:
    """QEMU's local Unix debugger socket. No device or network transport."""
    def __init__(self, sock):
        self.io = sock.makefile("rwb", buffering=0)

    def packet(self, command):
        data = command.encode()
        self.io.write(b"$" + data + b"#" + f"{sum(data)%256:02x}".encode())
        check(self.io.read(1) == b"+" and self.io.read(1) == b"$", "QEMU debugger framing")
        payload = bytearray()
        while True:
            char = self.io.read(1)
            check(bool(char), "QEMU exited")
            if char == b"#":
                break
            payload.extend(char)
        check(int(self.io.read(2),16) == sum(payload)%256, "QEMU checksum")
        self.io.write(b"+")
        return payload.decode()

    def regs(self):
        data = bytes.fromhex(self.packet("g"))
        return list(struct.unpack(f"<{len(data)//4}I", data))

    def setregs(self, regs):
        check(self.packet("G"+struct.pack(f"<{len(regs)}I", *regs).hex()) == "OK", "register write")

    def memory(self, addr, data):
        check(self.packet(f"M{addr:x},{len(data):x}:"+data.hex()) == "OK", "fixture write")

    def word(self, addr, value):
        self.memory(addr, U32.pack(value))

    def read(self, addr, length):
        return bytes.fromhex(self.packet(f"m{addr:x},{length:x}"))

    def run(self, start, end, callbacks, inputs=None, step_limit=400):
        regs = self.regs()
        regs[:17] = [0]*17
        regs[0], regs[1], regs[16] = STOP, STACK, start
        for k, v in (inputs or {}).items():
            regs[k] = v
        self.setregs(regs)
        visits = []
        for _ in range(step_limit):
            pc = regs[16]
            if pc == end:
                return visits
            visits.append(hex(pc))
            if pc in callbacks:
                regs[2] = callbacks[pc](regs[2], pc)
                regs[16] = regs[0]
                self.setregs(regs)
            else:
                signal = self.packet("s")
                check(signal.startswith("T05") or signal.startswith("S05"), f"QEMU {signal} at {pc:#x}")
            regs = self.regs()
        last = visits[-1]
        first = visits.index(last)
        raise ValueError(f"instruction limit at {last}; first reached via {visits[max(0,first-12):first]}")


def experiment(guest, image, col):
    loc = {k:v[col] for k,v in LOCATIONS.items()}
    def literal(name):
        return U32.unpack_from(image, loc[name]-IROM)[0]

    observations = {}
    calls = []
    state = {"mode": 0, "time": 0}
    router = (b"LabRouter", b"test-credential")
    hotspot = (b"LabCozmo", b"test-hotspot")
    def config(pair):
        return pair[0].ljust(32,b"\0") + pair[1].ljust(64,b"\0")

    def service(name):
        def call(arg, pc):
            calls.append({"service":name, "at":hex(pc), "arg":arg})
            if name in ("mode_set","mode_current","driver_mode"):
                state["mode"] = arg
            if name == "mode_get":
                return state["mode"]
            if name == "timer":
                return state["time"]
            if name in ("sdk_ap_get","sdk_sta_get"):
                guest.memory(arg, config(hotspot if name == "sdk_ap_get" else router))
            if name in ("memcpy","memset"):
                regs = guest.regs()
                n = regs[4]
                check(n in (6,16,32,64), "unexpected ROM copy size")
                guest.memory(arg,guest.read(regs[3],n) if name == "memcpy" else bytes([regs[3]])*n)
                return arg
            if name in ("ap_config","sta_config"):
                state[name] = guest.read(arg,96)
            if name == "radio_join":
                state["association_requested"] = True
            if name == "rom_strlen":
                return guest.read(arg,32).index(0)
            return 1
        return call

    hooks = {loc[name]:service(name) for name in (
        "mode_set","mode_current","mode_get","driver_mode","station_start","hotspot_start",
        "station_readiness","radio_join","sta_config","ap_config","reconnect_policy","station_dhcp",
        "sdk_ap_get","sdk_sta_get","snprintf")}
    for key,name in (("timer_literal","timer"),("printf_literal","log"),
                     ("memcpy_literal","memcpy"),("memset_literal","memset")):
        hooks[literal(key)] = service(name)
    hooks[0x40002ac8] = service("rom_strlen")
    def trace(name, start, end, inputs=None):
        calls.clear()
        visits = guest.run(loc[start], loc[end] if end else STOP, hooks, inputs)
        observations[name] = {"calls":list(calls), "instructions_or_hook_entries":visits,
                              "requested_mode_after":state["mode"]}
        return [c["service"] for c in calls]

    trace("user_init_mode_request","boot_mode_arg","after_mode_call")
    check(state["mode"] == 2, "stock startup mode")
    driver = literal("driver_state_literal")
    guest.word(driver+16, FIXTURE+0x1000)
    guest.word(driver+0x204, 1)
    for mode, auto in ((2,0),(2,1),(3,0),(3,1)):
        state["mode"] = mode
        guest.memory(FIXTURE+128, bytes([mode]))
        guest.memory(literal("auto_literal")+128, bytes([auto]))
        name = f"sdk_boot_mode_{mode}_auto_{auto}"
        seen = trace(name,"sdk_boot","after_auto",{13:FIXTURE})
        visited = observations[name]["instructions_or_hook_entries"]
        check((hex(loc["station_connect"]) in visited) == bool(auto), "auto guard")
        check(("radio_join" in seen) == bool(auto and mode == 3), "radio join guard")
        check("hotspot_start" in seen and (("station_start" in seen) == (mode == 3)), "interface start")
    seen = trace("runtime_sdk_mode_3","runtime_mode_dispatch",None,{2:3})
    check(seen == ["driver_mode","station_start","hotspot_start"], "runtime SDK mode dispatch")
    for label, password, stage_ap in (("valid",router[1],True), ("wrong_password",b"incorrect",True),
                                      ("station_fields_only",router[1],False)):
        state["mode"] = 2
        trace(label+"_init","config_init",None)
        strings = [(6,router[0]), (8,password)]
        if stage_ap:
            strings.extend(((0,hotspot[0]),(2,hotspot[1])))
        for key, value in strings:
            guest.memory(FIXTURE,bytes([key])+value.ljust(16,b"\0"))
            trace(f"{label}_string_{key}","config_string",None,{2:FIXTURE})
        guest.memory(FIXTURE,struct.pack("<IIH7B",0xc00041c0,0xffffffff,0xffff,255,1,3,3,255,255,255))
        name = label+"_apply"
        seen = trace(name,"flags",None,{2:FIXTURE})
        check(seen == ["log","mode_get","mode_current","sta_config","reconnect_policy","station_dhcp","ap_config"], "flag call order")
        check(state["sta_config"] == config((router[0],password)), "staged station fields")
        check(state["ap_config"] == (config(hotspot) if stage_ap else bytes(96)), "staged hotspot fields")
        observations[name]["hotspot_fields_at_sdk"] = "match fixture" if stage_ap else "SSID and PSK both empty"
        if not stage_ap:
            continue
        # Supply a station-enabled boot with auto-connect on and the staged
        # station data. The router fixture emits events only after a join call.
        state["association_requested"] = False
        guest.memory(FIXTURE+128,b"\x03")
        guest.memory(literal("auto_literal")+128,b"\x01")
        trace(label+"_join_control","sdk_boot","after_auto",{13:FIXTURE})
        check(state["association_requested"], "no join reached fixture")
        accepted = state["sta_config"] == config(router)
        events = [("associated",0,0),("got_ip",3,0),("router_lost",1,200)] if accepted else [("auth_failed",1,202)]
        for outcome, event, reason in events:
            buf = bytearray(64)
            U32.pack_into(buf, 0, event)
            buf[4+39] = reason
            guest.memory(FIXTURE,buf)
            name = label+"_"+outcome
            check(trace(name,"event",None,{2:FIXTURE}) == [], "unexpected callback service")
            observations[name]["injected_event_and_reason"] = [event,reason]
    # Follow the synchronous SDK mode/config setters below the earlier hook
    # boundary. Use a ready, idle SDK with an empty station-profile list.
    settings = literal("sdk_settings_literal")
    guest.memory(settings,bytes(0x484))
    guest.memory(settings+8,b"\x02")
    guest.memory(literal("sdk_initialized_literal"),b"\x01")
    state["mode"] = 2
    current_hook = hooks.pop(loc["mode_current"])
    config_hook = hooks.pop(loc["sta_config"])
    guest.memory(FIXTURE,struct.pack("<IIH7B",0xc00041c0,0xffffffff,0xffff,255,1,3,3,255,255,255))
    seen = trace("runtime_sdk_setters_ready","flags",None,{2:FIXTURE})
    check(state["mode"] == 3 and "station_start" in seen and "hotspot_start" in seen, "runtime interfaces")
    check("radio_join" not in seen and hex(loc["station_connect"]) not in
          observations["runtime_sdk_setters_ready"]["instructions_or_hook_entries"], "unexpected synchronous join")
    check(guest.read(settings+16,32) == router[0].ljust(32,b"\0") and
          guest.read(settings+55,64) == router[1].ljust(64,b"\0"), "SDK retained staged credentials")
    hooks[loc["mode_current"]] = current_hook
    hooks[loc["sta_config"]] = config_hook
    # Positive control for event dispatch. A hotspot client arrives with AID 1.
    buf = bytearray(64)
    U32.pack_into(buf,0,5)
    buf[4:10] = b"\x02LAB01"
    buf[10] = 1
    guest.memory(FIXTURE,buf)
    check(trace("hotspot_client_event_control","event",None,{2:FIXTURE}) == ["memcpy"], "hotspot client event")
    dest = calls[-1]["arg"]
    check(guest.read(dest,6) == bytes(buf[4:10]), "hotspot client MAC recording")
    for name, timestamp, elapsed in (("never_had_client",0,31000000),
                                     ("disconnect_at_30s",1,30000000),
                                     ("disconnect_after_30s",1,30000001)):
        state["mode"] = 3
        state["time"] = timestamp+elapsed
        guest.word(literal("timestamp_literal"), timestamp)
        trace(name,"client_idle","after_client",{12:0})
        check(state["mode"] == (2 if name == "disconnect_after_30s" else 3), "client timer")
        if name == "disconnect_after_30s":
            check([c["arg"] for c in calls if c["service"] == "mode_current"] == [0,2], "reset order")
            check(guest.read(literal("timestamp_literal"),4) == bytes(4), "one-shot timer clear")
    return observations


def run_fixture(qemu, image, execute):
    with tempfile.TemporaryDirectory() as temp:
        flash = Path(temp)/"irom.bin"
        flash.write_bytes(image[:16+U32.unpack_from(image,12)[0]])
        sockpath = str(Path(temp)/"qemu.sock")
        # The compiled CLAD string switch uses a jump table in loaded .rodata.
        pos = 16+U32.unpack_from(image,12)[0]
        check(image[pos] == 0xe9, "ESP segment header")
        count = image[pos+1]
        pos += 8
        loaders = []
        for index in range(count):
            addr,size = struct.unpack_from("<II",image,pos)
            pos += 8
            part = Path(temp)/f"seg{index}.bin"
            part.write_bytes(image[pos:pos+size])
            pos += size
            loaders.extend(["-device", f"loader,file={part},addr={addr},force-raw=on"])
        proc = subprocess.Popen([qemu, "-M", "sim", "-cpu", "lx106", "-S", "-display", "none",
                                 "-monitor", "none", "-serial", "none", "-nodefaults",
                                 "-gdb", f"unix:{sockpath},server=on,wait=off",
                                 "-device", f"loader,file={flash},addr={IROM},force-raw=on", *loaders])
        try:
            for _ in range(150):
                if Path(sockpath).exists() or proc.poll() is not None:
                    break
                time.sleep(.02)
            with socket.socket(socket.AF_UNIX) as sock:
                sock.settimeout(5)
                sock.connect(sockpath)
                return execute(Guest(sock))
        finally:
            proc.terminate()
            try:
                proc.wait(2)
            except subprocess.TimeoutExpired:
                proc.kill()
                proc.wait()


def run(qemu, image, col):
    check(hashlib.sha256(image).hexdigest() == HASHES[col], "image identity")
    return run_fixture(qemu, image, lambda guest: experiment(guest, image, col))


if __name__ == "__main__":
    p = argparse.ArgumentParser(description=__doc__)
    for arg in ("qemu","historical","stock","output"):
        p.add_argument(arg,type=Path)
    args = p.parse_args()
    result = {"qemu":subprocess.check_output([args.qemu,"--version"],text=True).splitlines()[0],
              "image_sha256":dict(zip(("historical","2457"),HASHES)),
              "locations_historical_then_2457":{name:[hex(x) for x in pair] for name,pair in LOCATIONS.items()},
              "fixture":"SDK services simulated, actual Xtensa branch instructions. Station-enabled boot is counterfactual. Events are injected; radio and DHCP traffic are outside the model."}
    for col, (key, file) in enumerate((("historical",args.historical),("2457",args.stock))):
        result[key] = run(args.qemu, file.read_bytes(), col)
    args.output.write_text(json.dumps(result,indent=2)+"\n")
