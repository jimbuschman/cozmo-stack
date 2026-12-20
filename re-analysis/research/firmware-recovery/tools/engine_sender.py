"""Record the shipped ARM32 engine sender and selected updater state instructions."""
import argparse
import hashlib
import json
from pathlib import Path
import struct
import capstone as cs


def inspect(path):
    data = path.read_bytes()
    if data[:6] != b"\x7fELF\x01\x01":
        raise ValueError("expected a little-endian ELF32")
    shoff, = struct.unpack_from("<I",data,32)
    size, count = struct.unpack_from("<HH",data,46)
    sections = [struct.unpack_from("<10I",data,shoff+i*size) for i in range(count)]
    md = cs.Cs(cs.CS_ARCH_ARM, cs.CS_MODE_THUMB)
    matches = {}
    for tab in sections:
        if tab[1] != 11:
            continue
        names = sections[tab[6]][4]
        for off in range(tab[4],tab[4]+tab[5],tab[9]):
            ix, value, n, _, _, sec = struct.unpack_from("<IIIBBH",data,off)
            name = data[names+ix:data.index(0,names+ix)].decode(errors="replace")
            if "FirmwareUpdater" not in name:
                continue
            method = next((s for s in ("SendWriteMessages","LoadHeaderData","UpdateSubState") if s in name),None)
            if not method or not n or not sec:
                continue
            address = value & ~1
            section = sections[sec]
            file_offset = address - section[3] + section[4]
            instructions = []
            for ins in md.disasm(data[file_offset:file_offset+n],address):
                if method=="SendWriteMessages" or (method=="UpdateSubState" and "#0x5c" in ins.op_str) or (
                        method=="LoadHeaderData" and 0x677ce0 <= ins.address <= 0x677d36):
                    instructions.append(f"{ins.address:08x} {ins.bytes.hex()} {ins.mnemonic} {ins.op_str}")
            matches[method] = {"symbol":name,"address":hex(address),"bytes":n,"file_offset":file_offset,
                               "instructions":instructions}
    if set(matches) != {"SendWriteMessages","LoadHeaderData","UpdateSubState"}:
        raise ValueError("missing updater symbol")
    return {"sha256":hashlib.sha256(data).hexdigest(),"methods":matches}


if __name__=="__main__":
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("elf",type=Path)
    p.add_argument("output",type=Path)
    args=p.parse_args()
    args.output.write_text(json.dumps(inspect(args.elf),indent=2)+"\n")
