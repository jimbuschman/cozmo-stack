"""Independent host experiments on public fixture files and recovered applications."""
import argparse
import ctypes
import hashlib
import io
import json
import os
from pathlib import Path
import re
import runpy
import struct
import subprocess
import tempfile
import zipfile
import zlib

import capstone as cs
from public_blobs import COZMO, VECTOR
from recover import PAGE, RECORD, inspect_arm, esp_segments, inspect_wifi, require, sha


def disassemble(image, cpu, address, offset):
    if cpu == "wifi":
        md = cs.Cs(cs.CS_ARCH_XTENSA, cs.CS_MODE_XTENSA_ESP8266)
    else:
        md = cs.Cs(cs.CS_ARCH_ARM, cs.CS_MODE_THUMB | cs.CS_MODE_MCLASS)
    instructions = list(md.disasm(image[offset:offset+32], address, count=4))
    require(len(instructions) == 4, f"could not disassemble {cpu} entry")
    return [{"address":hex(i.address), "bytes":bytes(i.bytes).hex(), "instruction":i.mnemonic+" "+i.op_str}
            for i in instructions]


def sample_image(img, run):
    part = run["name"]
    if part == "wifi":
        hdr = run["inner"]
        entry = int(hdr["entry"],16)
        seg = next(s for s in hdr["segments"] if int(s["load"],16) <= entry < int(s["load"],16)+s["bytes"])
        offset = seg["offset"] + entry - int(seg["load"],16)
    else:
        entry = int(run["reset_thumb"],16) & ~1
        offset = entry-int(run["load"],16)
    strings = list(re.finditer(rb"[ -~]{8,}", img))
    names = [m for m in strings if re.search(rb"upgrade|firmware|rtip|cozmo|wifi|sdk|boot|radio",m[0], re.I)]
    return {"entry_file_offset":offset, "instructions":disassemble(img,part,entry,offset),
            "printable_runs_ge8":len(strings),
            "sample_strings":[[m.start(),m[0][:100].decode("ascii")] for m in names[:6]]}


def host_decoder(cache, zig, tmp):
    files = ["crc32.cpp","crc32.h","aes.cpp","aes.h","random.h"]
    for name in files:
        args = ["git","-C",str(cache/"victor"),"show",f"{COZMO}:crypto/{name}"]
        (tmp/name).write_bytes(subprocess.check_output(args))
    # Expose only the two read-side routines. The omitted region contains the
    # random-padding and encoding functions and has no callers on the read path.
    aes = (tmp/"aes.cpp").read_text()
    lo, hi = aes.index("void aes_fix_block("), aes.index("void aes_cfb_decode(")
    (tmp/"aes-read.cpp").write_text(aes[:lo]+aes[hi:])
    wrapper = """#include <stdint.h>
#include "aes.h"
#include "crc32.h"
#ifdef _WIN32
#define EXPORT __declspec(dllexport)
#else
#define EXPORT __attribute__((visibility("default")))
#endif
extern "C" EXPORT uint32_t crc(const uint8_t* p,int n){return calc_crc32(p,n);}
extern "C" EXPORT void decode(const void*k,const void*i,const uint8_t*p,uint8_t*q,int n){
    aes_cfb_decode(k,i,p,q,n);
}
"""
    (tmp/"wrapper.cpp").write_text(wrapper)
    dll = tmp/("read.dll" if os.name == "nt" else "read.so")
    env = dict(os.environ, ZIG_GLOBAL_CACHE_DIR=str(tmp/"zig-cache"))
    cmd = [str(zig),"c++","-shared","-O2","-fno-exceptions","-fno-rtti","-nostdlib++",
           "wrapper.cpp","aes-read.cpp","crc32.cpp","-o",str(dll)]
    if os.name != "nt":
        cmd.append("-fPIC")
    subprocess.run(cmd, cwd=tmp, env=env, check=True)
    lib = ctypes.CDLL(str(dll))
    lib.crc.argtypes = [ctypes.c_void_p, ctypes.c_int]
    lib.crc.restype = ctypes.c_uint32
    lib.decode.argtypes = [ctypes.c_void_p]*4 + [ctypes.c_int]
    lib.decode.restype = None
    return lib


def main():
    p = argparse.ArgumentParser(description=__doc__)
    for name in ("cache","engine","archives","images","attachments","results","zig"):
        p.add_argument("--"+name,type=Path,required=True)
    a = p.parse_args()
    old = a.cache/"sources"/COZMO
    new = a.cache/"sources"/VECTOR
    releases = old/"robot/fixture/releases"
    rows = json.loads((a.results/"packages.json").read_text())
    key = int(re.search(r"^AES_KEY=(\w+)",(old/"robot/Makefile").read_text(),re.M)[1],16).to_bytes(16,"little")
    observed = {}
    with tempfile.TemporaryDirectory() as td:
        lib = host_decoder(a.cache, a.zig.resolve(), Path(td))
        try:
            for r in rows:
                ver = str(r["metadata"]["version"])
                path = r["inputs"][0]
                raw = ((a.engine if "/" in path else a.archives)/path).read_bytes()
                for i in range(0,len(raw),RECORD):
                    require(lib.crc(raw[i:i+PAGE],PAGE) == struct.unpack_from("<I",raw,i+PAGE+4)[0], "native CRC")
                cipher = b"".join(raw[i:i+PAGE] for i in range(3*RECORD,len(raw)-RECORD,RECORD))
                result = ctypes.create_string_buffer(len(cipher))
                lib.decode(key,bytes.fromhex(r["iv"]),cipher,result,len(cipher))
                cursor, images = 0, {}
                for run in r["runs"]:
                    n = run["pages"]*PAGE
                    name = run["name"]
                    block = result.raw[cursor:cursor+n]
                    cursor += n
                    if name == "wifi_comment":
                        require(block==raw[:PAGE], "native comment")
                        continue
                    img = (a.images/ver/(name+".bin")).read_bytes()
                    require(block == img.ljust(n,b"\xff"), "native decode differs")
                    images[name] = sample_image(img,run)
                observed[ver] = {"native_crc_count":r["records"],"native_decoded_bytes":len(cipher),"images":images}
        finally:
            if os.name == "nt":
                import _ctypes
                _ctypes.FreeLibrary(lib._handle)
    factory = (releases/"esp.factory.bin").read_bytes()
    boot = (releases/"esp.boot.bin").read_bytes()
    ref = next(r for r in rows if r["format_version"] == 2)
    name = ref["inputs"][0]
    raw = ((a.engine if "/" in name else a.archives)/name).read_bytes()
    info = raw[RECORD:RECORD+PAGE]
    size_pos = 83+struct.unpack_from("<H",info,81)[0]
    size = struct.unpack_from("<H",info,size_pos)[0]
    public_modulus = info[size_pos+2:size_pos+2+size]
    anchor = factory.find(public_modulus)
    require(anchor >= 0 and all(r["public_modulus_sha256_le"]==sha(public_modulus) for r in rows),
            "public modulus differs from historical factory binary")
    # Execute the inspected upstream pure host-side header routine in memory.
    fix_image = runpy.run_path(str(old/"robot/tools/wifiAppImageHeader.py"))["fix_image"]
    buf = io.BytesIO()
    fix_image(io.BytesIO(factory), buf)
    wrapped = buf.getvalue()
    _, wrapped_checks = inspect_wifi(wrapped,hashlib.sha1(wrapped).hexdigest())
    fixture = {"esp.factory.bin":{"sha256":sha(factory),"corpus_rsa_modulus_offset":anchor,
                                  "raw_inner_e9":esp_segments(factory,16+struct.unpack_from("<I",factory,12)[0]),
                                  "host_reheader_sha256":sha(wrapped),"host_reheader_inner":wrapped_checks},
               "esp.boot.bin":{"sha256":sha(boot),"segments":esp_segments(boot,0),
                               "boot_strings":[[m.start(),m[0].decode()] for m in re.finditer(rb"(?i)cboot[^\x00\r\n]{0,32}",boot)]}}
    for name,base in [("robot.bin",0x1000),("syscon.bin",0x18000)]:
        data = (releases/name).read_bytes()
        _, checks = inspect_arm(data,base)
        fixture[name] = {"bytes":len(data),"sha256":sha(data),"header":checks}
    dfu = (new/"robot/fixture/stm/releases/syscon.dfu").read_bytes()
    dt = dfu[:16]
    require(dt == dfu[0x118:0x128] and len(dfu) == 0xe000,"Vector DFU parser")
    sp,reset = struct.unpack_from("<II",dfu,0x110)
    require(0x20000000 <= sp < 0x20010000 and 0x08002000 <= reset < 0x08010000 and reset&1,"Vector reset")
    vector = {"file":"robot/fixture/stm/releases/syscon.dfu","bytes":len(dfu),"sha256":sha(dfu),
              "version":dt.rstrip(b"\0").decode(),"version_copy_offset":0x118,"initial_sp":hex(sp),"reset_thumb":hex(reset),
              "signed_program_sha256":sha(dfu[0x110:]),"dfu_packet_count":(len(dfu)+1023)//1024,
              "entry_instructions":disassemble(dfu,"arm",reset&~1,(reset&~1)-0x08002000)}
    kit = next(a.attachments.rglob("cozmo-wifi-kit.zip"))
    pdf = next(a.attachments.rglob("cozmo-wifi-guide.pdf"))
    with zipfile.ZipFile(kit) as z:
        members = {f.filename:{"bytes":f.file_size,"sha256":sha(z.read(f))} for f in z.infolist()}
        require(members["cozmo-wifi-kit/cozmo-wifi-guide.pdf"]["sha256"]==sha(pdf.read_bytes()),"guide mismatch")
    result = {"capstone":cs.__version__, "compiler":"Zig "+subprocess.check_output([str(a.zig),"version"],text=True).strip(),
              "packages":observed, "cozmo_public_fixtures":fixture,"vector_public_fixture":vector,
              "wifi_kit":{"sha256":sha(kit.read_bytes()),"members":members}}
    (a.results/"host-checks.json").write_text(json.dumps(result,indent=2)+"\n")
    print(f"Independent native CRC and AES match for {len(rows)} packages. Cozmo and Vector fixture checks passed.")


if __name__ == "__main__":
    main()
