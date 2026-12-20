"""Check the public size-prefixed factory record stream against both companion binaries."""
import argparse
import json
from pathlib import Path
import struct
import subprocess
import zlib
from public_blobs import COZMO
from recover import PAGE, RECORD, require, sha


def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("repo",type=Path)
    p.add_argument("output",type=Path)
    args=p.parse_args()
    def fixture(name):
        return subprocess.check_output(["git","-C",str(args.repo),"show",
                                        f"{COZMO}:robot/fixture/releases/{name}"])
    raw=fixture("esp.safe.bin")
    declared,=struct.unpack_from("<I",raw)
    require(declared==len(raw)-4 and declared%RECORD==0,"size prefix")
    pages={}
    for off in range(4,len(raw),RECORD):
        block=raw[off:off+PAGE]
        tag,crc=struct.unpack_from("<II",raw,off+PAGE)
        require(tag not in pages and zlib.crc32(block)==crc,"factory tag/CRC")
        pages[tag]=block
    result={"firmware_path":"robot/fixture/releases/esp.safe.bin","bytes":len(raw),"sha256":sha(raw),
            "record_count":len(pages),"size_prefix":declared,"images":{}}
    for name,start in (("robot.bin",0x1000),("syscon.bin",0x80018000)):
        img=fixture(name)
        expected=img[:24]+b"\xff"*4+img[28:]
        recovered=b"".join(pages.pop(a) for a in range(start,start+len(img),PAGE))
        require(recovered==expected.ljust(len(recovered),b"\xff"),"companion binary mismatch")
        result["images"][name]={"tag":hex(start),"bytes":len(img),"original_sha256":sha(img),
                                "plaintext_matches_after_header_word_normalization":True}
    require(not pages,"unexpected extra records")
    boot=fixture("esp.boot.bin")
    marker=b"cboot\r\nVersion 2.1"
    result["boot_version_string_offset"]=boot.index(marker)
    args.output.write_text(json.dumps(result,indent=2)+"\n")


if __name__=="__main__":
    main()
