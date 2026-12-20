"""Search reachability, filenames, commit messages, and locally materialized Git blob revisions."""
import argparse
from collections import Counter, defaultdict
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile

REPOS = ["victor", "victor-doom-rebuild", "wire-os-victor"]
TERMS = ("cozmo-one", "cozmo.safe", "cboot", "wifiSig", "rtipSig", "bodySig", "ESP8266",
         "Xtensa", "KL02", "MK02", "nRF51822", "AppConnectConfigString", "AppConnectConfigFlags",
         "AppConnectGetRobotIP", "factory firmware", "recovery firmware", "firmware update",
         "firmware packaging", "bootloader", "manufacturing", "diagnostic", "aes_cfb_decode",
         "verify_cert", "factory_upgrade", "syscon.dfu")
GIT_ENV = dict(os.environ, GIT_NO_LAZY_FETCH="1")


def git(repo, *args, data=None):
    return subprocess.check_output(["git","-C",str(repo),*args], input=data, env=GIT_ENV)


def search(repo, packages):
    refs = git(repo, "for-each-ref", "--format=%(objectname) %(refname)", "refs/heads", "refs/tags").decode().splitlines()
    commits = set(git(repo, "rev-list", "--all").decode().splitlines())
    paths, absent = {}, {}
    for line in git(repo,"rev-list","--objects","--all","--missing=print-info").decode(errors="replace").splitlines():
        if line.startswith("?"):
            oid, _, desc = line[1:].partition(" ")
            absent[oid] = desc.removeprefix("path=").rsplit(" type=",1)[0].strip('"')
        else:
            oid, _, path = line.partition(" ")
            if path:
                paths[oid] = path
    sizes = git(repo,"cat-file","--batch-check=%(objectname) %(objecttype) %(objectsize)",
                data="".join(k+"\n" for k in paths).encode())
    blobs = [s.split()[0].decode() for s in sizes.splitlines() if b" blob " in s]
    hits, examples = Counter(), defaultdict(list)
    sigs = {v["metadata"][k]:k for v in packages for k in ("bodySig","wifiSig","rtipSig")}
    sig_matches, historical_packages, elf_images = [], [], Counter()
    modules = set()
    blob_bytes = 0
    patterns = [(t,t.lower().encode()) for t in TERMS]
    # A temporary input file avoids pipe deadlock when git decompresses larger revisions.
    with tempfile.TemporaryFile() as requests:
        requests.write("".join(k+"\n" for k in blobs).encode())
        requests.seek(0)
        with subprocess.Popen(["git","-C",str(repo),"cat-file","--batch"], stdin=requests,
                              stdout=subprocess.PIPE, env=GIT_ENV) as proc:
            for _ in blobs:
                oid, kind, size = proc.stdout.readline().split()
                data = proc.stdout.read(int(size))
                if len(data) != int(size) or proc.stdout.read(1) != b"\n":
                    raise ValueError("truncated batch")
                blob_bytes += len(data)
                oid = oid.decode()
                path = paths[oid]
                if path.endswith(".gitmodules"):
                    modules.update(x.strip() for x in re.findall(r"(?m)^\s*url\s*=\s*(.+)$",data.decode(errors="replace")))
                digest = hashlib.sha1(data).hexdigest()
                if digest in sigs:
                    sig_matches.append([sigs[digest], digest, oid, path])
                if data.startswith(b"\x7fELF") and path.lower().endswith((".axf",".elf")):
                    elf_images[path] += 1
                if path.lower().endswith(("/cozmo.safe","/cozmo.unsafe")):
                    try:
                        comment = json.loads(data[:2048].split(b"\0",1)[0])
                    except (ValueError, UnicodeError):
                        comment = {}
                    historical_packages.append({"blob":oid,"path":path,"bytes":len(data),
                                                "version":comment.get("version"),"sha256":hashlib.sha256(data).hexdigest()})
                low = data.lower()
                for label, needle in patterns:
                    if needle in low:
                        hits[label] += 1
                        if len(examples[label]) < 4:
                            examples[label].append([oid,path])
            if proc.wait():
                raise RuntimeError("git cat-file failed")
    log = git(repo,"log","--all","--format=%H%x1f%B%x00").decode(errors="replace").lower().split("\0")
    all_paths = set(paths.values()) | set(absent.values())
    return {"head":git(repo,"rev-parse","HEAD").decode().strip(), "refs":refs,
            "commit_count":len(commits), "roots":git(repo,"rev-list","--all","--max-parents=0").decode().splitlines(),
            "header_commit_membership":{p["metadata"]["git-rev"]:p["metadata"]["git-rev"] in commits for p in packages},
            "scanned_blobs":len(blobs),"scanned_bytes":blob_bytes,"missing_objects":len(absent),
            "missing_firmware_examples":sorted({v for v in absent.values() if
                    re.search(r"(?i)(cozmo\.(un)?safe|robot/.*\.(elf|axf)|esp\.factory\.bin)",v)})[:35],
            "submodule_urls":sorted(modules), "raw_input_sha1_matches":sig_matches,
            "historical_packages":historical_packages, "elf_revisions_by_representative_path":dict(elf_images),
            "terms":{t:{"distinct_matching_blobs":hits[t],"examples":examples[t],
                        "matching_commit_messages":sum(t.lower() in x for x in log),
                        "representative_paths_with_name":sum(t.lower() in path.lower() for path in all_paths)}
                     for t in TERMS}}


if __name__ == "__main__":
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("cache",type=Path)
    p.add_argument("results",type=Path)
    args = p.parse_args()
    packages = json.loads((args.results/"packages.json").read_text())
    for name in REPOS:
        report = search(args.cache/name, packages)
        (args.results/f"history-{name}.json").write_text(json.dumps(report, indent=2)+"\n")
        print(name, report["commit_count"], report["scanned_blobs"], flush=True)
