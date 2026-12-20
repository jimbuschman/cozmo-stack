"""Execute the documented AppConnect PHY option in the unmodified 2457 image, offline."""
import argparse
import hashlib
import json
from pathlib import Path
import struct

from wifi_startup import FIXTURE, HASHES, IROM, STOP, U32, check, run_fixture


SSID = b"Offline test router"
PASSWORD = b"dummy-QEMU-passphrase"
HOTSPOT = (b"LabCozmo", b"dummy-hotspot-pass")
DUAL_DHCP_RECONNECT = 0x41c0
APPLY = 0xc0000000
PHY = {"B":0x10, "G":0x20}
ADDR = {"dispatch":0x402058c8, "flags":0x402085f4, "strings":0x402084f4,
        "init":0x40208428, "phy":0x4020e374, "station_connect":0x4020d5ec,
        "join":0x40227744, "readiness":0x4020b694, "driver_mode":0x4021ff60,
        "station_start":0x40227358,"hotspot_start":0x4022190c,"station_stop":0x402273c8,
        "hotspot_stop":0x40221a78,"phy_init":0x40225024,"save":0x4020cc24,
        "get_ap":0x4020db6c,"get_sta":0x4020ce44,"set_ap":0x4020deec,
        "dhcp":0x4020c71c,"log":0x40100130,"format":0x4020fbd4,
        "memcpy":0x400018b4,"memset":0x400018a4,"strlen":0x40002ac8,"divide":0x4000e21c}


def packed_profile(name,password):
    return name.ljust(32,b"\0")+password.ljust(64,b"\0")


def experiment(g,image,sequence):
    def literal(addr):
        return U32.unpack_from(image,addr-IROM)[0]
    settings = literal(0x4020ba88)
    driver = literal(0x4020bb1c)
    g.memory(settings,bytes(0x484))
    g.memory(settings+8,b"\x02")  # stock boot's SoftAP mode
    g.word(literal(0x4020ca08)+0x33c,2)  # initial radio PHY G
    g.memory(literal(0x4020ca04),b"\x01")  # initialized SDK
    g.word(driver+16,FIXTURE+0x1000)
    g.word(driver+0x204,1)
    flash = FIXTURE+0x1800
    g.word(literal(0x4020ba8c),flash)
    g.word(flash+4,2**21)
    g.word(flash+12,4096)
    hotspot = packed_profile(*HOTSPOT)
    expected = packed_profile(SSID,PASSWORD)
    events = []

    def service(name):
        def handler(a,pc):
            _,b,c = g.regs()[2:5]
            if name == "get_ap":
                g.memory(a,hotspot)
            elif name == "get_sta":
                g.memory(a,bytes(96))
            elif name == "set_ap":
                check(g.read(a,96)==hotspot,"hotspot fields at SDK")
            elif name == "divide":
                return a//b
            elif name == "strlen":
                return g.read(a,256).index(0)
            elif name in ("memcpy","memset"):
                check(c<=256,"ROM helper length")
                g.memory(a,g.read(b,c) if name=="memcpy" else bytes([b&255])*c)
                return a
            elif name in ("save","join"):
                if name=="save":
                    check(b==settings and c==0x484,"save source and size")
                match = g.read(settings+16,32)+g.read(settings+55,64)==expected
                events.append({"service":name,"router_profile_matches":match})
                return 1
            if name not in ("log","format"):
                events.append({"service":name})
            return 1
        return handler
    hooks = {addr:service(name) for name,addr in ADDR.items()
             if name not in ("dispatch","flags","strings","init","phy","station_connect")}
    def message(tag,payload,handler):
        g.memory(FIXTURE,b"\0\0\0"+bytes([tag])+payload)
        visits = g.run(ADDR["dispatch"],STOP,hooks,{2:FIXTURE},step_limit=2000)
        check(hex(ADDR[handler]) in visits,"CLAD dispatch")
        return visits
    g.run(ADDR["init"],STOP,hooks)
    for base,profile in ((0,hotspot),(6,expected)):
        for i in range(6):
            message(0xaa,bytes([base+i])+profile[i*16:i*16+16],"strings")
    rows = []
    for flags in sequence:
        events.clear()
        payload = struct.pack("<IIH7B",flags,0xffffffff,65535,255,1,3,3,255,255,255)
        visits = message(0xab,payload,"flags")
        rows.append({"flags":hex(flags),"phy_called":hex(ADDR["phy"]) in visits,
                     "station_connect_called":hex(ADDR["station_connect"]) in visits,
                     "services":events.copy(),"opmode":g.read(settings+8,1)[0]})
    return rows


if __name__ == "__main__":
    p=argparse.ArgumentParser(description=__doc__)
    for arg in ("qemu","image","output"):
        p.add_argument(arg,type=Path)
    a=p.parse_args()
    image=a.image.read_bytes()
    digest=hashlib.sha256(image).hexdigest()
    check(digest==HASHES[1],"stock 2457 Wi-Fi image")
    normal=APPLY|DUAL_DHCP_RECONNECT
    change=DUAL_DHCP_RECONNECT|PHY["B"]
    cases={"ordinary_apply":[normal], "same_phy":[normal,DUAL_DHCP_RECONNECT|PHY["G"]],
           "combined_change_and_apply":[normal|PHY["B"]], "separate_apply_then_change":[normal,change,change]}
    result={k:run_fixture(a.qemu,image,lambda g:experiment(g,image,v)) for k,v in cases.items()}
    expected={"ordinary_apply":[], "same_phy":[], "combined_change_and_apply":[False],
              "separate_apply_then_change":[True]}
    for key,rows in result.items():
        for name in ("save","join"):
            actual=[s["router_profile_matches"] for row in rows for s in row["services"] if s["service"]==name]
            check(actual==expected[key],f"{key}: {name} {actual}")
        check(all(row["opmode"]==3 for row in rows),"dual mode")
        for row in rows:
            names=[e["service"] for e in row["services"]]
            if "join" in names:
                phy_services=names[names.index("save"):]
                check(row["station_connect_called"] and phy_services.index("hotspot_stop")
                      <phy_services.index("join")<phy_services.index("hotspot_start"),f"PHY path order: {names}")
    a.output.write_text(json.dumps({"image_sha256":digest,"sdk_save_bytes":0x484,
        "initial_fixture":"hotspot mode, PHY G, ready idle driver, no saved station profile",
        "boundaries":"PHY and connect functions executed; radio, SDK parameter save and network services modeled",
        "addresses":{k:hex(v) for k,v in ADDR.items()},"cases":result},indent=2)+"\n")
