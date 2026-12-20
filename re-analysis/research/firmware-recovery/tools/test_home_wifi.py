"""Compare the lab home-Wi-Fi request across the matched builds and stock 2457."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import struct
import subprocess
import tempfile

from verify_wifi_lab import run as verify_package
from wifi_startup import FIXTURE, HASHES, IROM, LOCATIONS, STOP, U32, check, run_fixture


LAB = 0x20000
DUAL_DHCP = 0x41c0
HOME = LAB | DUAL_DHCP
SSID = b"Desk router offline test"
PASSWORD = b"synthetic-passphrase-for-QEMU-only"
AP = b"Cozmo_test".ljust(32,b"\0") + b"local-test-only".ljust(64,b"\0")
SDK = {
    "flags":"18ProcessConfigFlags", "strings":"19ProcessConfigString", "init":"4InitEv",
    "dispatch":"_ZN4Anki5Cozmo8Messages14ProcessMessageERNS0_14RobotInterface13EngineToRobotE",
    "get_ap":"wifi_softap_get_config", "get_sta":"wifi_station_get_config_default",
    "mode":"wifi_get_opmode", "set_mode":"wifi_set_opmode_current",
    "set_ap":"wifi_softap_set_config_current", "set_sta":"wifi_station_set_config_current",
    "reconnect":"wifi_station_set_reconnect_policy", "dhcp":"wifi_station_dhcpc_start",
    "connect":"wifi_station_connect", "join":"cnx_sta_connect_cmd",
    "event":"wifi_event_callback", "client":"clientUpdate", "timestamp":"reliable_disconnect_timestamp",
    "connection":"clientConnection", "clock":"system_get_time", "log":"os_printf_plus",
    "format":"ets_snprintf", "station_start":"wifi_station_start", "ap_start":"wifi_softap_start",
    "driver_mode":"wifi_mode_set", "ready_flag":"user_init_flag"}


def symbols(nm, elf, image):
    with tempfile.TemporaryDirectory() as tmp:
        data = Path(tmp)/"irom"
        objcopy = nm.with_name(nm.name[:-2]+"objcopy")
        subprocess.run([objcopy,"-O","binary","-j",".irom0.text",elf,data],check=True)
        check(image[48:].startswith(data.read_bytes()) and data.stat().st_size > 200000, "ELF/image mismatch")
    table = {}
    for line in subprocess.check_output([nm,"-n",elf],text=True).splitlines():
        m = re.fullmatch(r"([0-9a-f]+) \w (\S+)",line)
        if m:
            table[m[2]] = int(m[1],16)
    loc = {}
    for name, symbol in SDK.items():
        if name in ("flags","strings","init"):
            prefix = "_ZN4Anki5Cozmo17WiFiConfiguration"+symbol
            loc[name], = [addr for key,addr in table.items() if key.startswith(prefix)]
        else:
            loc[name] = table[symbol]
    return loc


def stock_symbols(image):
    check(hashlib.sha256(image).hexdigest() == HASHES[1],"stock image")
    names = {"flags":"flags", "strings":"config_string","init":"config_init",
             "get_ap":"sdk_ap_get","get_sta":"sdk_sta_get","mode":"mode_get","set_mode":"mode_current",
             "set_ap":"ap_config","set_sta":"sta_config","reconnect":"reconnect_policy",
             "dhcp":"station_dhcp","connect":"station_connect","join":"radio_join","event":"event",
             "format":"snprintf","driver_mode":"driver_mode","ap_start":"hotspot_start","station_start":"station_start"}
    loc = {key:LOCATIONS[name][1] for key,name in names.items()}
    for key, addr in (("connection",0x40207528),("timestamp",0x402078d0),("clock",0x40203450),
                      ("log",0x40203854),("ready_flag",0x4020ca04)):
        loc[key] = U32.unpack_from(image,addr-IROM)[0]
    return dict(loc,dispatch=0x402058c8,client=0x40207954)


def sdk_locations(loc, image):
    # Resolve two L32R literal loads and the second CALL0 in the matching SDK
    # connect routine. Verify the first CALL0 resolves to the named mode getter.
    start = loc["connect"]
    def literal(offset):
        pc = start+offset
        insn = image[pc-IROM:pc-IROM+3]
        check(insn[0]&15 == 1, "L32R expected")
        address = ((pc+3)&~3) + (int.from_bytes(insn[1:],"little")-65536)*4
        return U32.unpack_from(image,address-IROM)[0]
    def target(offset):
        pc = start+offset
        word = int.from_bytes(image[pc-IROM:pc-IROM+3],"little")
        check(word&63 == 5, "CALL0 expected")
        disp = word >> 6
        if disp & (1<<17):
            disp -= 1<<18
        return (pc&~3)+4+disp*4
    check(target(15) == loc["mode"], "SDK connect call graph")
    return dict(loc,driver=literal(6),settings=literal(0x5d),readiness=target(0x28))


def exercise(guest, loc, candidate):
    calls, tests = [], {}
    state = {"mode":2,"ap":AP,"time":0,"fail":None}
    mem = {"memcpy":0x400018b4,"memset":0x400018a4,"strlen":0x40002ac8}
    def hook(name):
        def invoke(arg, pc):
            calls.append(name)
            if state["fail"] == name:
                return 0
            if name in ("set_mode","driver_mode"):
                state["mode"] = arg
                state.setdefault("mode_sequence",[]).append(arg)
            if name == "mode":
                return state["mode"]
            if name == "clock":
                return state["time"]
            if name in ("get_ap","get_sta"):
                guest.memory(arg,state["ap"] if name == "get_ap" else bytes(96))
            if name in ("set_ap","set_sta"):
                state["ap" if name=="set_ap" else "sta"] = guest.read(arg,96)
            if name in ("memcpy","memset"):
                regs = guest.regs()
                n = regs[4]
                check(n in (6,16,32,64),"copy size")
                guest.memory(arg,guest.read(regs[3],n) if name == "memcpy" else bytes([regs[3]])*n)
                return arg
            if name == "strlen":
                return len(guest.read(arg,32).split(b"\0",1)[0])
            if name == "join" and state.get("observe_sdk_credentials"):
                state["credentials_at_join"] = (guest.read(loc["settings"]+16,32) +
                                                guest.read(loc["settings"]+55,64))
            return 1
        return invoke
    hooks = {loc[name]:hook(name) for name in ("get_ap","get_sta","mode","set_mode","set_ap",
        "set_sta","reconnect","dhcp","join","clock","log","format","readiness",
        "driver_mode","ap_start","station_start")}
    hooks.update({address:hook(name) for name,address in mem.items()})
    guest.word(loc["driver"]+16,FIXTURE+0x1000)
    guest.word(loc["driver"]+0x204,1)

    def execute(name, arg=None):
        calls.clear()
        return guest.run(loc[name], STOP, hooks, {2:arg} if arg is not None else {})

    def message(tag, payload, handler):
        guest.memory(FIXTURE,b"\0\0\0"+bytes([tag])+payload)
        pcs = execute("dispatch",FIXTURE)
        check(hex(loc[handler]) in pcs, "dispatcher did not reach "+handler)
        return pcs

    def stage(password,omit=(),ssid=SSID):
        fields = ssid.ljust(32,b"\0")+password.ljust(64,b"\0")
        for i in range(6):
            if i in omit:
                continue
            message(0xaa,bytes([6+i])+fields[16*i:16*i+16],"strings")
            if candidate:
                check("format" not in calls,"unexpected string formatting")
        return fields

    def apply(name, flags):
        pcs = message(0xab,struct.pack("<IIH7B",flags,0xffffffff,65535,255,1,3,3,255,255,255),"flags")
        row = {"calls":list(calls),"mode":state["mode"],"connect_entries":pcs.count(hex(loc["connect"])),
               "radio_join_calls":calls.count("join"),"hotspot_credentials_intact":state["ap"] == AP,
               "executed_steps":len(pcs)}
        tests[name] = row
        return row

    def reset():
        state.update(mode=2,ap=AP,sta=None,fail=None,mode_sequence=[])
        execute("init")

    def outcome(name, event, reason):
        buf = bytearray(64)
        U32.pack_into(buf,0,event)
        buf[43] = reason
        guest.memory(FIXTURE,buf)
        pcs = execute("event",FIXTURE)
        check(not calls and state["mode"] == 3 and state["ap"] == AP, "station event changed hotspot")
        tests[name] = {"sdk_event":event,"reason":reason,"mode":3,"calls":list(calls),
                       "executed_steps":len(pcs),"hotspot_credentials_intact":True}

    for name,pw in (("valid",PASSWORD),("wrong_password",b"test-incorrect")):
        reset()
        staged = stage(pw)
        row = apply(name,HOME)
        check(row["connect_entries"] == row["radio_join_calls"] == int(candidate),name+" join count")
        check(row["hotspot_credentials_intact"] and row["mode"] == 3 and "set_ap" not in calls,"hotspot")
        if candidate:
            check(state["sta"] == staged,"station credentials")
            check([s for s in calls if s not in ("log","mode","readiness")] ==
                  ["set_mode","set_sta","reconnect","dhcp","join"],"request order")
            if state["sta"][32:].rstrip(b"\0") == PASSWORD:
                outcome("associated",0,0)
                outcome("got_ip",3,0)
                outcome("router_lost",1,200)
            else:
                outcome("auth_failed",1,202)
            replay = apply(name+"_repeated_without_restaging",HOME)
            check(replay["connect_entries"] == 0 and "set_sta" not in calls,"duplicate apply")
    reset()
    stage(PASSWORD)
    legacy = apply("original_dual_apply",DUAL_DHCP | 0xc0000000)
    check(legacy["connect_entries"] == 0 and state["ap"] == bytes(96),"legacy comparison")
    if candidate:
        for name,omit,ssid,flags in (("missing_password_fragment",(5,),SSID,HOME),
                                     ("empty_ssid",(),b"",HOME),("conflicting_flags",(),SSID,HOME|2)):
            reset()
            stage(PASSWORD,omit,ssid)
            row = apply(name,flags)
            check(row["connect_entries"] == 0 and row["mode"] == 2 and calls == ["log","log"],name)
        for failure in ("set_mode","set_sta","reconnect","dhcp"):
            reset()
            stage(PASSWORD)
            state["fail"] = failure
            row = apply("failed_"+failure,HOME)
            check(failure in calls and calls[-2:] == [failure,"log"] and
                  row["connect_entries"] == 0 and row["hotspot_credentials_intact"],failure)
        reset()
        stage(PASSWORD)
        guest.word(loc["driver"]+16,0)
        row = apply("station_driver_unavailable",HOME)
        check(row["connect_entries"] == 1 and row["radio_join_calls"] == 0 and
              calls[-1] == "log" and state["mode"] == 3 and state["ap"] == AP, "SDK rejected join")
        guest.word(loc["driver"]+16,FIXTURE+0x1000)
        stage(PASSWORD)
        row = apply("restaged_after_driver_recovery",HOME)
        check(row["radio_join_calls"] == 1 and "set_mode" not in calls and state["ap"] == AP,
              "retry while already in dual mode")
        # Execute both SDK setters and wifi_station_connect in the same dispatch.
        reset()
        staged = stage(PASSWORD)
        guest.memory(loc["settings"],bytes(0x484))
        guest.memory(loc["settings"]+8,b"\x02")
        guest.memory(loc["ready_flag"],b"\x01")
        state["observe_sdk_credentials"] = True
        restore = {loc[name]:hooks.pop(loc[name]) for name in ("set_mode","set_sta")}
        row = apply("full_sdk_setters_and_join",HOME)
        check(state.get("credentials_at_join") == staged, "SDK credential copy at radio join entry")
        row["staged_credentials_matched_at_radio_join"] = True
        check(row["connect_entries"] == row["radio_join_calls"] == 1 and
              row["hotspot_credentials_intact"] and row["mode"] == 3,"full SDK")
        hooks.update(restore)
    state.update(mode=3,ap=AP,mode_sequence=[],fail=None)
    guest.word(loc["connection"],0)
    for name,timestamp,elapsed in (("no_previous_client",0,31000000),("disconnect_30s",1,30000000),
                                   ("disconnect_30s_plus_1us",1,30000001)):
        guest.word(loc["timestamp"],timestamp)
        state["time"] = timestamp + elapsed
        execute("client")
        seq = state.pop("mode_sequence",[])
        check(seq == ([0,2] if elapsed == 30000001 else []) and state["ap"] == AP,"fallback")
        tests[name] = {"calls":list(calls),"mode_sequence":seq,"mode":state["mode"],
                       "hotspot_credentials_intact":True}
    return tests


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for arg in ("qemu","nm","artifacts","stock_package","stock_image","output"):
        parser.add_argument(arg,type=Path)
    parser.add_argument("--label",choices=("LAB_HOME_WIFI","LAB_HOME_ANIM2457"),default="LAB_HOME_WIFI")
    a = parser.parse_args()
    result = {"package":verify_package(a.artifacts,a.stock_package,a.stock_image,a.label),
              "qemu":subprocess.check_output([a.qemu,"--version"],text=True).splitlines()[0],
              "patch_sha256":hashlib.sha256(Path(__file__).with_name("home_wifi.patch").read_bytes()).hexdigest()}
    if a.label == "LAB_HOME_ANIM2457":
        result["animation_patch_sha256"] = hashlib.sha256(Path(__file__).with_name("animation_2457.patch").read_bytes()).hexdigest()
    for name in ("control","custom","2457"):
        stock = name == "2457"
        image = (a.stock_image if stock else a.artifacts/(name+".bin")).read_bytes()
        loc = stock_symbols(image) if stock else symbols(a.nm,a.artifacts/(name+".elf"),image)
        loc = sdk_locations(loc,image)
        tests = run_fixture(a.qemu,image,lambda guest:exercise(guest,loc,name=="custom"))
        result[name] = {"sha256":hashlib.sha256(image).hexdigest(),"symbols":{k:hex(v) for k,v in loc.items()},
                        "cases":tests}
    a.output.write_text(json.dumps(result,indent=2)+"\n")
