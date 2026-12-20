"""Compare stock and an in-memory backpack sync indicator on the recovered 2457 body."""
import argparse
import hashlib
import json
from pathlib import Path
import struct

from unicorn import Uc, UC_ARCH_ARM, UC_MODE_THUMB, UC_MODE_MCLASS, UC_HOOK_CODE
from unicorn.arm_const import UC_ARM_REG_LR, UC_ARM_REG_PC, UC_ARM_REG_SP


BASE = 0x18000
ENTRY = 0x1be9c
APPLY = 0x1958c
RETURN = 0x1df00
SHA = "ed9014eee9ee595ecc9d69cbc7654c077932c4c76e1aaea3013b41ed4ed3c792"


def run(image, color, selected):
    cpu = Uc(UC_ARCH_ARM, UC_MODE_THUMB | UC_MODE_MCLASS)
    cpu.mem_map(BASE, 0x6000)
    cpu.mem_write(BASE, image)
    cpu.mem_map(0x20000000, 0x8000)
    def literal(va):
        return struct.unpack("<I", cpu.mem_read(va,4))[0]
    source = literal(0x1bebc)
    state = literal(0x1beb8)
    destination = literal(0x1bcf8) + 20
    def solid(rgb):
        return struct.pack("<HH6x", rgb, rgb)
    stock = solid(0x7fe0)*2 + solid(0)
    if bytes(cpu.mem_read(source,30)) != stock:
        raise ValueError("sync preset differs from the historical source")
    expected = solid(color)*2 + solid(0)
    cpu.mem_write(source, expected)
    cpu.mem_write(state,bytes([selected]))
    cpu.mem_write(destination-1,b"\xa5"*32)
    updates = []
    def observe(emu,addr,size,user):
        updates.append(bytes(emu.mem_read(destination,30)).hex())
        # The LED output driver is the end of the measured path.
        emu.reg_write(UC_ARM_REG_PC, emu.reg_read(UC_ARM_REG_LR))
    cpu.hook_add(UC_HOOK_CODE,observe,begin=APPLY,end=APPLY)
    def invoke():
        cpu.reg_write(UC_ARM_REG_SP,0x20007ff0)
        cpu.reg_write(UC_ARM_REG_LR,RETURN|1)
        cpu.emu_start(ENTRY|1,RETURN,count=2000)
        if cpu.reg_read(UC_ARM_REG_PC) != RETURN:
            raise ValueError("routine did not return")
    invoke()
    actual = bytes(cpu.mem_read(destination-1,32))
    if actual != b"\xa5"+expected+b"\xa5" or bytes(cpu.mem_read(state+7,1)) != b"\x01":
        raise ValueError("unexpected light state or sync flag")
    # Overwrite the RAM destination so a second copy cannot pass unnoticed.
    cpu.mem_write(destination,b"\x5a"*30)
    invoke()
    if bytes(cpu.mem_read(destination,30)) != b"\x5a"*30 or updates != ([expected.hex()] if selected==0 else []):
        raise ValueError("layer selection or repeated-sync behavior differs")
    return {"selected_layer":selected,"preset_source":hex(source),"destination":hex(destination),
            "colors_after_first_sync":[hex(struct.unpack_from("<H",actual,1+i*10)[0]) for i in range(3)],
            "output_update_calls":len(updates),"repeat_skipped_copy":True}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("image",type=Path)
    parser.add_argument("result",type=Path)
    args = parser.parse_args()
    data = args.image.read_bytes()
    if hashlib.sha256(data).hexdigest() != SHA:
        raise ValueError("requires the recovered stock 2457 body.bin")
    results = {"image_sha256":SHA,"sync_entry":hex(ENTRY),"output_driver_boundary":hex(APPLY),
               "cases":{name:[run(data,color,layer) for layer in (0,2)]
                        for name,color in (("stock",0x7fe0),("blue_example",0x001f))}}
    args.result.write_text(json.dumps(results,indent=2)+"\n")
