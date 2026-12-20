"""Classify historical robot packages and compare AXF load bytes to recovered ARM apps."""
import argparse
from collections import Counter
import hashlib
import json
from pathlib import Path
import re
import struct
import subprocess
import tempfile
import zlib
from public_blobs import COZMO
from recover import PAGE, RECORD, sha, write_once


def elf_load(data):
    if data[:6] != b"\x7fELF\x01\x01":
        return None
    ph, sh = struct.unpack_from("<II",data,28)
    psz,pnum,ssz,snum,names = struct.unpack_from("<5H",data,42)
    sections = [struct.unpack_from("<10I",data,sh+i*ssz) for i in range(snum)]
    st = sections[names][4]
    labels = [data[st+s[0]:data.index(0,st+s[0])] for s in sections]
    segs = []
    for i in range(pnum):
        typ,off,va,_,size = struct.unpack_from("<5I",data,ph+i*psz)
        if typ==1 and size and va+size<=0x40000:
            segs.append((va,data[off:off+size]))
    if not segs:
        return None
    base = min(a for a,_ in segs)
    img = bytearray(b"\xff"*(max(a+len(b) for a,b in segs)-base))
    for va,b in segs:
        img[va-base:va-base+len(b)] = b
    return base,img,b".symtab" in labels,b".debug_info" in labels


def main():
    p=argparse.ArgumentParser(description=__doc__)
    for arg in ("repo","images","results"):
        p.add_argument(arg,type=Path)
    a=p.parse_args()
    rows=json.loads((a.results/"packages.json").read_text())
    wanted={}
    for r in rows:
        for name in ("rtip","body"):
            v=r["metadata"]["version"]
            img=(a.images/str(v)/(name+".bin")).read_bytes()
            wanted.setdefault((name,sha(img[128:])),[]).append(v)
    seen={}
    for line in subprocess.check_output(["git","-C",str(a.repo),"rev-list","--objects","--all"]).decode(errors="replace").splitlines():
        oid,_,path=line.partition(" ")
        if re.fullmatch(r"(?:robot|block)/(?:releases|binaries|(?:syscon/)?build)/[^/]+\.(?:safe|unsafe|axf)",path,re.I):
            seen[oid]=path
    result, examples=[],{}
    with tempfile.TemporaryFile() as f:
        f.write("".join(k+"\n" for k in seen).encode())
        f.seek(0)
        with subprocess.Popen(["git","-C",str(a.repo),"cat-file","--batch"],stdin=f,stdout=subprocess.PIPE) as proc:
            for _ in seen:
                oid,_,size=proc.stdout.readline().split()
                b=proc.stdout.read(int(size))
                if proc.stdout.read(1)!=b"\n":
                    raise ValueError("incomplete git blob")
                oid=oid.decode()
                path=seen[oid]
                item={"blob":oid,"path":path,"bytes":len(b),"sha256":sha(b)}
                if path.endswith(".axf"):
                    load=elf_load(b)
                    if load:
                        base,img,syms,debug=load
                        name={0x1000:"rtip",0x18000:"body"}.get(base)
                        item.update(base=hex(base),load_size=len(img),symbol_table=syms,debug_info=debug,
                                    matched_after_header=wanted.get((name,sha(img[128:])),[]))
                        if name and syms and debug and img[4:8]==b"CZM0" and name not in examples:
                            dest=a.images/"historical-symbols"/(name+"-"+oid[:12]+".axf")
                            write_once(dest,b)
                            examples[name]=dest.name
                else:
                    # Older releases include size-prefixed factory files, signed files
                    # without a JSON page, and early non-page formats.
                    skip=4 if len(b)>=4 and struct.unpack_from("<I",b)[0]==len(b)-4 else 0
                    d=b[skip:]
                    item["page_crc_layout"]=False
                    if len(d)>=RECORD and len(d)%RECORD==0:
                        tags=[]
                        for i in range(0,len(d),RECORD):
                            tag,crc=struct.unpack_from("<II",d,i+PAGE)
                            if zlib.crc32(d[i:i+PAGE])!=crc:
                                break
                            tags.append(tag)
                        else:
                            item.update(page_crc_layout=True, prefix_bytes=skip,records=len(tags),
                                        leading_tags=[hex(t) for t in tags[:4]],last_tag=hex(tags[-1]))
                            if 0xfffffffc in tags:
                                at=tags.index(0xfffffffc)*RECORD
                                try:
                                    j=json.loads(d[at:at+PAGE].split(b"\0",1)[0])
                                    item["comment_version"]=j.get("version")
                                except (UnicodeError,ValueError):
                                    pass
                result.append(item)
    if proc.returncode:
        raise RuntimeError("git cat-file failed")
    fixture=a.images/"factory-reference"
    for name in ("esp.boot.bin","esp.factory.bin","robot.bin","syscon.bin"):
        raw=subprocess.check_output(["git","-C",str(a.repo),"show",f"{COZMO}:robot/fixture/releases/{name}"])
        write_once(fixture/name,raw)
    result.sort(key=lambda r:(r["path"],r["blob"]))
    out={"selection":"reachable unique blobs with a representative robot/block releases, binaries or build path",
         "counts_by_path":dict(Counter(r["path"] for r in result)), "debug_examples":examples,"blobs":result}
    (a.results/"historical-artifacts.json").write_text(json.dumps(out,indent=1)+"\n")
    print(len(result),"historical artifact revisions;",examples)


if __name__=="__main__":
    main()
