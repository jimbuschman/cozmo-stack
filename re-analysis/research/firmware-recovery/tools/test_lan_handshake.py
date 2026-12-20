"""Replay the first captured reliable transport exchange on two offline QEMU interfaces."""
import argparse
import base64
import hashlib
import ipaddress
from itertools import islice
import json
import struct
import subprocess
from pathlib import Path

from wifi_startup import FIXTURE, STACK, STOP, U32, check, run_fixture


INTERFACES = {"station": ("192.168.50.40", "192.168.50.75"),
              "hotspot": ("172.31.1.1", "172.31.1.22")}
CLIENT_PORT = 47817
OUTPUT = STOP + 4
WATCH = ("clientInit", "espconn_udp_server", "udp_bind", "ip_input", "udp_input", "socketRecvCB",
         "Receiver_OnConnectionRequest", "ReliableTransport_FinishConnection", "espconn_udp_sent",
         "ip_route", "udp_sendto_if", "ip_output_if","ReceivePing","clientUpdate")


def packed(address):
    return ipaddress.IPv4Address(address).packed


def checksum(data):
    data += bytes(len(data) % 2)
    value = sum(struct.unpack("!%dH" % (len(data)//2), data))
    while value >> 16:
        value = (value & 65535) + (value >> 16)
    return ~value & 65535


def ip_datagram(src, dst, payload, peer_port=CLIENT_PORT):
    udp = struct.pack("!HHHH", peer_port,5551,8+len(payload),0) + payload
    hdr = struct.pack("!BBHHHBBH4s4s",0x45,0,20+len(udp),1,0,64,17,0,packed(src),packed(dst))
    return hdr[:10]+struct.pack("!H",checksum(hdr))+hdr[12:]+udp


def trial(g, syms, interface, accept, frames, session=None):
    ifs = [FIXTURE, FIXTURE+256]
    selected = list(INTERFACES).index(interface)
    other = 1-selected
    # Put the other interface first and make it default. The correct reply
    # must win by subnet, independent of interface order or the default.
    for index, (local, _) in enumerate(INTERFACES.values()):
        ni = bytearray(100)
        U32.pack_into(ni,0,ifs[selected] if index == other else 0)
        ni[4:8] = packed(local)
        ni[8:12] = packed("255.255.255.0")
        U32.pack_into(ni,20,OUTPUT)
        ni[57] = 3  # lwIP NETIF_FLAG_UP | NETIF_FLAG_BROADCAST
        g.memory(ifs[index],ni)
    g.word(syms["netif_list"],ifs[other])
    g.word(syms["netif_default"],ifs[other])
    next_alloc = FIXTURE+0x3000
    live, freed = {}, []
    now_us = 1000000
    sent, path, binds = [], [], []
    watch = {syms[name]:name for name in WATCH}
    def u32(addr):
        return U32.unpack(g.read(addr,4))[0]
    def allocate(size):
        nonlocal next_alloc
        check(0 < size < 32768,"allocator size")
        size = (size+15) & ~15
        for i, (ptr, capacity) in enumerate(freed):
            if capacity >= size:
                freed.pop(i)
                live[ptr] = capacity
                g.memory(ptr, bytes(size))
                return ptr
        ptr = next_alloc
        next_alloc += size
        live[ptr] = size
        check(next_alloc < STACK-4096,"fixture heap")
        return ptr
    def release(ptr, b, c):
        if ptr in live:
            freed.append((ptr, live.pop(ptr)))
        return 0
    def pbuf_bytes(p):
        data = bytearray()
        while p:
            nxt,ptr,total,n = struct.unpack("<IIHH",g.read(p,12))
            check(n <= total < 2048,"pbuf length")
            data.extend(g.read(ptr,n))
            p = nxt
        return bytes(data)
    def output(a,b,c):
        raw = pbuf_bytes(b)
        check(a in ifs and raw[0] == 0x45 and raw[9] == 17 and checksum(raw[:20]) == 0,"IPv4 output")
        src,dst = map(lambda s:str(ipaddress.IPv4Address(s)),(raw[12:16],raw[16:20]))
        sport,dport,length,udp_crc = struct.unpack("!4H",raw[20:28])
        check(len(raw) == 20+length == int.from_bytes(raw[2:4],"big"),"datagram length")
        if udp_crc:
            check(checksum(raw[12:20]+struct.pack("!BBH",0,17,length)+raw[20:])==0,"UDP checksum")
        sent.append({"interface":list(INTERFACES)[ifs.index(a)],"source":src,"destination":dst,
                     "source_port":sport,"destination_port":dport,"payload_hex":raw[28:].hex()})
        return 0
    def move(a,b,n):
        if n:
            g.memory(a,g.read(b,n))
        return a
    def fill(a,b,n):
        if n:
            g.memory(a,bytes([b&255])*n)
        return a
    def compare(a,b,n):
        left,right = g.read(a,n),g.read(b,n)
        return (left>right)-(left<right)
    services = {"pvPortMalloc":lambda a,b,c:allocate(a), "pvPortZalloc":lambda a,b,c:allocate(a),
                "vPortFree":release, "xPortGetFreeHeapSize":lambda a,b,c:60000,
                "system_get_time":lambda a,b,c:now_us, "os_printf_plus":lambda a,b,c:0,
                "wifi_get_opmode":lambda a,b,c:3,"eagle_lwip_getif":lambda a,b,c:ifs[a],
                "ets_memcpy":move,"ets_memmove":move,"ets_memset":fill,"ets_memcmp":compare,
                "ets_strncmp":compare,"ets_bzero":lambda a,b,c:fill(a,0,b),
                "ets_intr_lock":lambda a,b,c:0,"ets_intr_unlock":lambda a,b,c:0,
                "ets_post":lambda a,b,c:0}
    callbacks = {syms[name]:fn for name,fn in services.items()}
    callbacks[OUTPUT] = output
    if session:
        callbacks[syms["ProcessMessage"]] = lambda ptr,n,c: session.host_message(g.read(ptr,n))
        bus_input = []
        if session.native_animation:
            def read_bus(ptr,b,c):
                if not bus_input:
                    return 0
                packet = bus_input.pop()
                g.memory(ptr,packet)
                return len(packet)
            callbacks[syms["i2spiGetCladMessage"]] = read_bus
            callbacks[syms["i2spiUpdateRtipQueueEstimate"]] = lambda a,b,c:0
            callbacks[syms["i2spiQueueMessage"]] = lambda ptr,n,c:session.bus_command(g.read(ptr,n))
        if session.metadata:
            callbacks[syms["i2spiSetAppConnected"]] = lambda a,b,c:0
            callbacks[syms["_ZN4Anki5Cozmo7Factory7SetModeEiji"]] = lambda a,b,c:0
            callbacks[syms["ets_strlen"]] = lambda ptr,b,c:g.read(ptr,1024).index(0)
        for addr in set(callbacks) | {STOP, syms["udp_bind"]}:
            check(g.packet(f"Z0,{addr:x},1") == "OK","guest breakpoint")
    def call(name,*args):
        regs = g.regs()
        regs[:17] = [0]*17
        regs[0],regs[1],regs[16] = STOP,STACK,syms[name]
        regs[2:2+len(args)] = args
        g.setregs(regs)
        for _ in range(20000):
            pc = regs[16]
            if pc == STOP:
                return regs[2]
            if pc in watch:
                path.append(watch[pc])
            if pc == syms["udp_bind"]:
                binds.append([str(ipaddress.IPv4Address(g.read(regs[3],4))),regs[4]])
            if pc in callbacks:
                result = callbacks[pc](*regs[2:5])
                if result is None:  # observe this entry, then run the actual guest function
                    check(g.packet("s").startswith(("T05","S05")),"guest dispatch")
                else:
                    regs[2] = result & 0xffffffff
                    regs[16] = regs[0]
                    g.setregs(regs)
            else:
                check(pc >= 0x40100080, f"unmodelled service at {pc:#x}, return {regs[0]:#x}, {path[-4:]}")
                step = not session or pc == syms["udp_bind"]
                check(g.packet("s" if step else "c").startswith(("T05","S05")),f"QEMU execution from {pc:#x}")
            regs = g.regs()
        raise ValueError(f"step limit at {regs[16]:#x}: {path[-4:]}")
    check(call("clientInit") == 0 and binds == [["0.0.0.0",5551]],"listener bind")
    check(u32(syms["udp_pcbs"]) != 0,"registered UDP listener")
    if accept:
        call("clientAccept",1)
    local,peer = INTERFACES[interface]
    def receive(payload, peer_port=CLIENT_PORT):
        packet = ip_datagram(peer,local,payload,peer_port)
        p,ptr = FIXTURE+0x800,FIXTURE+0x1000
        g.memory(ptr,packet)
        g.memory(p,struct.pack("<IIHHBBH",0,ptr,len(packet),len(packet),0,0,1))
        call("ip_input",p,ifs[selected])
    if session:
        if session.native_animation:
            call("_ZN4Anki5Cozmo19AnimationController4InitEv")
        def generate_identity():
            # GetVersionInfo returns the cached flash address used by this build.
            # Supply factoryData's two device fields and the lab metadata there.
            addr = call("_ZN4Anki5Cozmo17UpgradeController14GetVersionInfoEv")
            g.memory(addr, session.metadata.ljust(1024,b"\0"))
            serial, hw = struct.unpack("<IH",session.inputs["c9"][1][1:])
            g.memory(syms["factoryData"],struct.pack("<II",serial,hw))
            for _ in range(3):
                call("_ZN4Anki5Cozmo14BackgroundTask33RadioConnectionStateMachineUpdateEv")
            return hex(addr)
        def advance(microseconds):
            nonlocal now_us
            now_us += microseconds
        def enqueue(payload, reliable):
            if session.native_animation:
                bus_input.append(payload)
                call("_ZN4Anki5Cozmo4RTIP6UpdateEv")
                check(not bus_input,"RTIP did not read the fixture")
                return
            addr = FIXTURE+0x2000
            g.memory(addr,payload)
            check(call("clientSendMessage",addr,len(payload),0,int(reliable),0)==1,"controller enqueue")
        def animate():
            # Give the counter a nonzero high byte and low byte so its wire
            # truncation is observable independently of a real packet loss.
            g.word(syms["dropCount"],0x123)
            call("_ZN4Anki5Cozmo19AnimationController6UpdateEv")
        return session.run(receive, enqueue, advance, lambda:call("clientUpdate"), sent, generate_identity, animate)
    receive(frames[0])
    check("Receiver_OnConnectionRequest" in path,"request did not reach connection handler")
    check(u32(syms["clientConnectionId"]) == int(accept),"connection state")
    pending = []
    if accept:
        expected = {"interface":interface,"source":local,"destination":peer,"source_port":5551,
                    "destination_port":CLIENT_PORT,"payload_hex":frames[1].hex()}
        check(sent == [expected],f"transport response differs: {sent}")
        pending.append(call("ReliableConnection_GetNumPendingMessages",syms["g_conn"]))
        now_us += 38000
        receive(frames[2])
        pending.append(call("ReliableConnection_GetNumPendingMessages",syms["g_conn"]))
        check(pending == [1,0] and "ReceivePing" in path,"response acknowledgement")
        now_us += 30000
        call("clientUpdate")
        # The hardware trace carries this same ping in a mixed packet alongside
        # body/RTIP messages. Only the captured ping submessage is comparable.
        echo = b"\x0b"+struct.pack("<H",len(frames[2])-14)+frames[2][14:]
        check(frames[4][14:].startswith(echo),"capture ping comparison")
        check(len(sent) == 2 and bytes.fromhex(sent[1]["payload_hex"])[14:] == echo,"ping echo")
        check(all(sent[1][key] == expected[key] for key in expected if key != "payload_hex"),"echo route")
        check(u32(syms["clientConnectionId"]) == 1,"connection lost after ping")
    else:
        check("ReliableTransport_FinishConnection" not in path and not sent,"early connection accepted")
    return {"bind":binds[0],"peer":peer,"default_interface":list(INTERFACES)[other],"path":path,
            "socket_output":sent,"pending_response_before_and_after_ack":pending,
            "connection_id":u32(syms["clientConnectionId"])}


if __name__ == "__main__":
    p = argparse.ArgumentParser(description=__doc__)
    for arg in ("qemu","nm","folder","capture","output"):
        p.add_argument(arg,type=Path)
    a = p.parse_args()
    with a.capture.open() as stream:
        frame_rows = [json.loads(line) for line in islice(stream,5)]
    check([r["outbound"] for r in frame_rows] == [True,False,True,False,False],"capture directions")
    frames = [base64.b64decode(r["rawBase64"]) for r in frame_rows]
    report = {"qemu":subprocess.check_output([a.qemu,"--version"],text=True).splitlines()[0],
              "capture_sha256":hashlib.sha256(a.capture.read_bytes()).hexdigest(),
              "first_two_payloads":[x.hex() for x in frames[:2]],"ping_request":frames[2].hex(),"images":{}}
    for name in ("custom","control"):
        image = (a.folder/(name+".bin")).read_bytes()
        elf = a.folder/(name+".elf")
        expected = json.loads((Path(__file__).resolve().parents[1]/"results/home-wifi.json").read_text())
        digest = hashlib.sha256(image).hexdigest()
        check(digest == expected[name]["sha256"] and
              hashlib.sha256(elf.read_bytes()).hexdigest()==expected["package"]["elf_sha256"][name],"fixture identity")
        symbols = {}
        for line in subprocess.check_output([a.nm,"-n",elf],text=True).splitlines():
            fields = line.split()
            if len(fields) == 3:
                symbols[fields[2]] = int(fields[0],16)
        cases = {}
        for iface, accept in (("station",True),("hotspot",True),("station",False)):
            case = iface if accept else "before_accept"
            cases[case] = run_fixture(a.qemu,image,lambda g:trial(g,symbols,iface,accept,frames))
        report["images"][name] = {"sha256":digest,"symbols":{k:hex(symbols[k]) for k in WATCH},"cases":cases}
    a.output.write_text(json.dumps(report,indent=2)+"\n")
