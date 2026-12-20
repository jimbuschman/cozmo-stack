"""Run the recovered stock 2457 AnimationState sender with controlled drop counts."""
import argparse
import hashlib
import json
from pathlib import Path
import struct

from wifi_startup import HASHES, STOP, check, run_fixture


def experiment(g):
    # Virtual addresses in the hash-pinned stock application. The getter at
    # 0x402075b0 loads its pointer from 0x402075ac and reads that word.
    sender, radio = 0x40208af4, 0x40208294
    timer = struct.unpack("<I",g.read(0x40203450,4))[0]
    counter = struct.unpack("<I",g.read(0x402075ac,4))[0]
    rows = []
    for count in (0, 1, 255, 256, 0x123):
        observed = []
        def output(ptr, pc):
            _, length, tag = g.regs()[2:5]
            observed.append(bytes([tag])+g.read(ptr,length))
            return 1
        g.word(counter,count)
        visits = g.run(sender,STOP,{timer:lambda arg,pc:0x10203040,radio:output})
        check(hex(0x402075b0) in visits and len(observed)==1,"stock getter or send missing")
        msg = observed[0]
        check(msg[:5]==bytes.fromhex("f140302010") and len(msg)==16 and msg[-1]==count%256,"stock F1")
        rows.append({"counter_word":count,"message_hex":msg.hex(),"last_byte":msg[-1]})
    return {"sender":hex(sender),"radio_send":hex(radio),"counter_getter":"0x402075b0",
            "counter_ram":hex(counter),"samples":rows}


if __name__ == "__main__":
    p = argparse.ArgumentParser(description=__doc__)
    for name in ("qemu","image","output"):
        p.add_argument(name,type=Path)
    a = p.parse_args()
    image = a.image.read_bytes()
    digest = hashlib.sha256(image).hexdigest()
    check(digest==HASHES[1],"stock 2457 hash")
    result = run_fixture(a.qemu,image,experiment)
    a.output.write_text(json.dumps({"sha256":digest,**result},indent=2)+"\n")
