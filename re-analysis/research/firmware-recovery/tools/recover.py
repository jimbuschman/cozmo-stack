"""Read-only Cozmo CZM0 v1/v2 analyzer. Requires cryptography. No device I/O."""
import argparse
from collections import Counter
import csv
import hashlib
from itertools import combinations, groupby
import json
import math
from pathlib import Path
import re
import struct
import io
import zipfile
import zlib

from cryptography.hazmat.primitives.ciphers import Cipher, algorithms
try:
    from cryptography.hazmat.decrepit.ciphers.modes import CFB
except ImportError:
    from cryptography.hazmat.primitives.ciphers.modes import CFB

PAGE, RECORD = 2048, 2056
SPECIAL = {0xfffffffc, 0xfffffffe, 0xffffffff}
NAMES = {0x80018000: "body", 0x1000: "rtip", 0x40000000: "wifi", 0x4007b800: "wifi_comment"}
sha = lambda b: hashlib.sha256(b).hexdigest()


def require(test, message):
    if not test:
        raise ValueError(message)


def entropy(data):
    return -sum((n / len(data)) * math.log2(n / len(data)) for n in Counter(data).values())


def length_prefix(a, b):
    return next((i for i, (x, y) in enumerate(zip(a, b)) if x != y), min(len(a), len(b)))


def vector_candidates(data, base):
    hits = []
    for i in range(0, len(data) - 15, 4):
        sp, reset, nmi, hard = struct.unpack_from("<4I", data, i)
        if 0x1fffe000 <= sp <= 0x20004000 and sp % 4 == 0 and all(
                ptr & 1 and base <= ptr - 1 < base + len(data) for ptr in (reset, nmi, hard)):
            hits.append(i)
    return hits


def esp_segments(data, offset):
    """ESP8266 legacy header, also used by the second stage of an EA image."""
    if len(data) < offset + 8 or data[offset] != 0xe9 or not 1 <= data[offset+1] <= 16:
        return None
    count = data[offset+1]
    entry, = struct.unpack_from("<I", data, offset+4)
    if not 0x40000000 <= entry < 0x40300000:
        return None
    pos, check, sections = offset + 8, 0xef, []
    for _ in range(count):
        if pos+8 > len(data):
            return None
        addr, size = struct.unpack_from("<II", data, pos)
        pos += 8
        if not 0x3ffe0000 <= addr < 0x40300000 or not 0 < size <= len(data)-pos:
            return None
        sections.append({"offset": pos, "load": hex(addr), "bytes": size})
        for val in data[pos:pos+size]:
            check ^= val
        pos += size
    end = pos | 15
    # In EA wrappers the whole second stage may be shifted by a prefix.
    if end >= len(data) or data[end] != check:
        return None
    return {"header_offset": offset, "entry": hex(entry), "segments": sections, "checksum_offset": end}


def verify_certificate(record, data, modulus, oid):
    size, = struct.unpack_from("<I", record)
    require(size == (modulus.bit_length()+7)//8, "certificate size")
    raw = int.from_bytes(record[4:4+size], "little")
    bits = modulus.bit_length()-1
    encoded = pow(raw, 65537, modulus) >> (bits % 8)
    msg = encoded.to_bytes(bits//8, "little")
    digest, db = msg[:64], bytearray(msg[64:])
    for start in range(0, len(db), 64):
        mask = hashlib.sha512(digest + struct.pack("<I", start//64)).digest()
        for j in range(min(64, len(db)-start)):
            db[start+j] ^= mask[j]
    pad = (b"\x00\x01\xff\xff" + oid[::-1] + b"\xff\xff\x00")[::-1]
    require(db.endswith(pad), "certificate padding")
    require(hashlib.sha512(db[:-len(pad)] + hashlib.sha512(data).digest() + pad).digest() == digest,
            "certificate digest")


def inspect_arm(data, base):
    entry, magic, table, begin, size, crc = struct.unpack_from("<I4s4I", data)
    require(magic == b"CZM0" and begin == base+128, "ARM application header")
    length = size+128
    require(length <= len(data) and data[length:] == b"\xff"*(len(data)-length), "ARM tail")
    require(zlib.crc32(data[128:length]) == crc, "ARM application CRC")
    require(entry & 1 and base <= entry-1 < base+length, "ARM Thumb entry")
    return data[:length], {"load": hex(base), "reset_thumb": hex(entry), "vector_address": hex(table),
                           "crc32_after_header": hex(crc), "vector_candidate_offsets": vector_candidates(data[:length], base)}


def inspect_wifi(data, sig):
    length = 16 + struct.unpack_from("<I", data, 16)[0]
    require(data[:2] == b"\xea\x04" and 48 < length <= len(data), "Wi-Fi image header")
    image = data[:length]
    require(data[length:] == b"\xff"*(len(data)-length), "Wi-Fi tail")
    require(hashlib.sha1(image[48:]).digest() == image[28:48], "Wi-Fi inner digest")
    require(hashlib.sha1(image).hexdigest() == sig, "Wi-Fi input digest")
    inner = 16 + struct.unpack_from("<I", image, 12)[0]
    layout = esp_segments(image, inner)
    require(layout, "Wi-Fi embedded E9 segments/checksum")
    return image, {"inner_sha1": image[28:48].hex(), "image_sha1": sig,
                   "irom_file_offset": 16, "irom_length": inner-16, "inner": layout}


def analyze(data, key):
    require(len(data) % RECORD == 0, "partial record")
    pages, tags = [], []
    for off in range(0, len(data), RECORD):
        page = data[off:off+PAGE]
        tag, crc = struct.unpack_from("<II", data, off+PAGE)
        require(zlib.crc32(page) == crc, f"record CRC at {off:#x}")
        pages.append(page)
        tags.append(tag)
    require(tags[:3] == [0xfffffffc, 0xfffffffe, 0xffffffff] and tags[-1] == 0xffffffff,
            "unexpected envelope")
    json_len = pages[0].index(0)
    header = json.loads(pages[0][:json_len])
    require(pages[0][json_len:1024] == bytes(1024-json_len) and pages[0][1024:] == b"\xff"*1024,
            "comment padding")
    info = pages[1]
    magic, version, iv, timestamp, date, rev, model = struct.unpack_from("<4sI16sI32s20sB", info)
    require(version in (1, 2) and (magic, timestamp, rev[::-1].hex()) ==
            (b"CZM0", header["time"], header["git-rev"]), "CZM0 header inconsistent")
    oid_offset = 81 if version == 2 else 80
    oid_size, = struct.unpack_from("<H", info, oid_offset)
    oid = info[oid_offset+2:oid_offset+2+oid_size]
    pos = oid_offset+2+oid_size
    size, = struct.unpack_from("<H", info, pos)
    mod_bytes = info[pos+2:pos+2+size]
    modulus = int.from_bytes(mod_bytes, "little")
    verify_certificate(pages[2], data[:2*RECORD], modulus, oid)
    verify_certificate(pages[-1], data[3*RECORD:-RECORD], modulus, oid)

    decryptor = Cipher(algorithms.AES(key), CFB(iv)).decryptor()
    runs, images, stored = [], {}, {}
    indexes = range(3, len(tags)-1)
    for _, group in groupby(indexes, key=lambda i: tags[i] - PAGE*i):
        seq = list(group)
        start = tags[seq[0]]
        name = NAMES[start]
        require(name not in stored, "unexpected repeated run")
        ciphertext = b"".join(pages[i] for i in seq)
        stored[name] = ciphertext
        block = decryptor.update(ciphertext)
        run = {"name": name, "tag": hex(start), "first_record": seq[0], "file_offset": seq[0]*RECORD,
               "pages": len(seq), "stored_sha256": sha(ciphertext)}
        if name == "wifi_comment":
            require(block == pages[0], "decrypted copy of JSON page")
        else:
            if name == "wifi":
                img, checks = inspect_wifi(block, header["wifiSig"])
            else:
                img, checks = inspect_arm(block, start & 0x3fffffff)
            images[name] = img
            run.update(checks, image_bytes=len(img), image_sha256=sha(img))
        runs.append(run)
    require(set(stored) == set(NAMES.values()) and not decryptor.finalize(), "unexpected payload")
    cipher = b"".join(stored.values())
    blocks = Counter(cipher[i:i+16] for i in range(0, len(cipher), 16))
    wrapper_signatures = {"gzip": b"\x1f\x8b\x08", "bzip2": b"BZh", "xz": b"\xfd7zXZ\x00",
                          "zip": b"PK\x03\x04", "zstd": b"\x28\xb5\x2f\xfd", "lz4": b"\x04\x22\x4d\x18"}
    magic_hits = {typ: [m.start() for m in re.finditer(re.escape(prefix), cipher)]
                  for typ, prefix in wrapper_signatures.items()}
    text_hits = sorted(re.finditer(rb"[ -~]{8,}", cipher), key=lambda m: -len(m[0]))
    scans = {"coordinate": "concatenated encrypted data pages including wifi_comment",
             "compression_magic_offsets": magic_hits,
             "valid_legacy_esp_headers": [m.start() for m in re.finditer(b"\xe9", cipher) if esp_segments(cipher, m.start())],
             "arm_vector_candidates": vector_candidates(cipher, 0),
             "aligned_16byte_duplicate_occurrences": sum(n-1 for n in blocks.values()),
             "printable_runs_ge8": len(text_hits), "longest_printable_samples": [
                 [m.start(), m[0].decode("ascii")] for m in text_hits[:3]]}
    row = {"metadata": header, "sha256": sha(data), "size": len(data), "records": len(tags),
           "nul_offset": json_len, "iv": iv.hex(), "format_version": version,
           "model": model if version == 2 else None, "hash_oid_der": oid.hex(),
           "public_modulus_sha256_le": sha(mod_bytes), "rsa_e": 65537, "certificates_verified": 2,
           "runs": runs, "stored_scan": scans}
    windows = [(i, round(entropy(cipher[i:i+4096]), 6)) for i in range(0, len(cipher)-4095, 2048)]
    return row, images, stored, windows


def write_once(path, data):
    path.parent.mkdir(parents=True, exist_ok=True)
    if path.exists():
        require(path.read_bytes() == data, f"existing output differs: {path}")
    else:
        with path.open("xb") as f:
            f.write(data)


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--engine", type=Path, required=True)
    p.add_argument("--archives", type=Path)
    p.add_argument("--makefile", type=Path, required=True, help="Historical public Cozmo development build recipe")
    p.add_argument("--out", type=Path, required=True, help="Untracked directory for validated images")
    p.add_argument("--results", type=Path, required=True)
    p.add_argument("--zip", type=Path, help="Optional portable archive of validated application images")
    args = p.parse_args()
    key = int(re.search(r"^AES_KEY=(\w+)", args.makefile.read_text(), re.M)[1], 16).to_bytes(16, "little")
    paths = sorted(args.engine.glob("*/cozmo.safe"))
    if args.archives:
        paths += sorted(args.archives.glob("archived-*.safe"))
    require(paths, "no input packages")
    packages, corpus, windows = {}, {}, []
    for path in paths:
        data = path.read_bytes()
        digest = sha(data)
        src = path.parent.name+"/"+path.name if path.name == "cozmo.safe" else path.name
        if digest in packages:
            packages[digest]["inputs"].append(src)
            continue
        row, images, stored, sliding = analyze(data, key)
        version = row["metadata"]["version"]
        require(version not in corpus, "version number collision")
        row["inputs"] = [src]
        packages[digest] = row
        corpus[version] = data, images, stored, row["metadata"]
        windows.extend((version, i, e) for i, e in sliding)
        for name, img in images.items():
            write_once(args.out / str(version) / (name+".bin"), img)
    pairs = []
    for a, b in combinations(sorted(corpus), 2):
        x, y = corpus[a], corpus[b]
        match = {"versions": [a,b], "package_common_prefix": length_prefix(x[0],y[0]),
                 "package_common_suffix": length_prefix(x[0][::-1],y[0][::-1]), "controllers": {}}
        for name in x[1]:
            t, u = x[2][name], y[2][name]
            same_pages = set(t[i:i+PAGE] for i in range(0,len(t),PAGE)).intersection(
                u[i:i+PAGE] for i in range(0,len(u),PAGE))
            match["controllers"][name] = {"equal_input_signature": x[3][name+"Sig"] == y[3][name+"Sig"],
                                         "equal_image": x[1][name] == y[1][name],
                                         "equal_stored": t == u, "shared_distinct_stored_pages": len(same_pages),
                                         "image_common_prefix": length_prefix(x[1][name], y[1][name]),
                                         "image_common_suffix": length_prefix(x[1][name][::-1], y[1][name][::-1])}
        pairs.append(match)
    args.results.mkdir(parents=True, exist_ok=True)
    (args.results/"packages.json").write_text(json.dumps(sorted(packages.values(), key=lambda r:r["metadata"]["version"]), indent=2)+"\n")
    (args.results/"pairs.json").write_text(json.dumps(pairs, indent=2)+"\n")
    with (args.results/"entropy.csv").open("w", newline="") as f:
        writer = csv.writer(f)
        writer.writerow(["version","encrypted_data_offset","shannon_bits_per_byte_4096"])
        writer.writerows(sorted(windows))
    if args.zip:
        buffer = io.BytesIO()
        checksums = []
        with zipfile.ZipFile(buffer, "w") as z:
            for version in sorted(corpus):
                for name, img in sorted(corpus[version][1].items()):
                    filename = f"{version}/{name}.bin"
                    z.writestr(zipfile.ZipInfo(filename), img, compress_type=zipfile.ZIP_DEFLATED)
                    checksums.append(f"{sha(img)}  {filename}")
            z.writestr(zipfile.ZipInfo("SHA256SUMS"), "\n".join(checksums)+"\n")
        write_once(args.zip, buffer.getvalue())
    print(f"{len(paths)} inputs, {len(packages)} unique packages, {3*len(packages)} validated image files")


if __name__ == "__main__":
    main()
