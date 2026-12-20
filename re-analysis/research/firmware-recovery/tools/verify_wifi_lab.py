"""Check the desktop source-build experiment using two independently pinned public keys."""
import argparse
import hashlib
import json
import struct
import zlib
from pathlib import Path

from cryptography.hazmat.primitives import serialization
from check_ota_acceptance import public_header
from recover import CFB, Cipher, PAGE, RECORD, algorithms, inspect_wifi, require, sha, verify_certificate


def certificates(package, n, oid):
    windows = ((package[2*RECORD:2*RECORD+PAGE], package[:2*RECORD]),
               (package[-RECORD:-8], package[3*RECORD:-RECORD]))
    results = []
    for cert, message in windows:
        try:
            verify_certificate(cert, message, n, oid)
        except OverflowError:
            results.append({"passed": False, "reason": "decoded RSA block exceeds encoded message width"})
        except ValueError as err:
            results.append({"passed": False, "reason": str(err)})
        else:
            results.append({"passed": True})
    return results


def image_check(data):
    digest = hashlib.sha1(data).hexdigest()
    _, layout = inspect_wifi(data, digest)
    # Undo wifiAppImageHeader.py's 32-byte insertion before checking the SDK CRC.
    end = layout["inner"]["checksum_offset"] + 1
    header = bytearray(data[:16])
    struct.pack_into("<I", header, 12, layout["irom_length"] - 32)
    crc = zlib.crc32(header + data[48:end])
    expected = ((~crc) & 0xffffffff) if crc & 0x80000000 else crc+1
    require(struct.unpack_from("<I", data, end)[0] == expected, "SDK CRC")
    return {"sha256": sha(data), "input_sha1": digest, "bytes": len(data),
            "sdk_crc_offset": end, "sdk_crc": hex(expected), "layout": layout}


def run(folder, stock_file, stock_image, label="LAB_DIAGNOSTIC"):
    stock = stock_file.read_bytes()
    reference = stock_image.read_bytes()
    require(sha(stock) == "39e25dff9fc6afe5b527833cd10546b92458c26c5989a91ad3d9e6671d6f5e68", "stock package identity")
    require(sha(reference) == "96c411b5892ccefb055961d58f541db91084a2b9c9a3743779e00e898072f8ce", "stock receiver identity")
    oid, modulus = public_header(stock)
    require(reference.count(modulus) == 2, "receiver public modulus")
    stock_n = int.from_bytes(modulus, "little")
    lab_n = serialization.load_pem_public_key((folder/"lab-public.pem").read_bytes()).public_numbers().n
    require(lab_n != stock_n, "independent experiment key")
    control, custom = [(folder/f"{name}.bin").read_bytes() for name in ("control", "custom")]
    before, after = image_check(control), image_check(custom)
    if label == "LAB_DIAGNOSTIC":
        old = b"Wifi rcvd msg bound below %d\r\n"
        new = b"WiFi rcvd msg bound below %d\r\n"
        offset = control.index(old)
        require(control.count(old) == custom.count(new) == 1 and custom.index(new) == offset, "diagnostic location")
        require(len(control) == len(custom) and before["layout"]["inner"] == after["layout"]["inner"], "ESP layout")
        differences = [i for i, (a, b) in enumerate(zip(control, custom)) if a != b]
        crc = before["sdk_crc_offset"]
        require(set(differences) <= set(range(28,48)) | {offset+2} | set(range(crc,crc+4)), "unexplained change")
        require(offset+2 in differences, "missing diagnostic change")
        source = {"source":"robot/espressif/app/application/rtip.cpp:73", "marker_offset":offset,
                  "differing_byte_offsets":differences}
    elif label in ("LAB_HOME_WIFI","LAB_HOME_ANIM2457"):
        source = {"source":"robot/espressif/app/hal/wifi_configuration.cpp", "patch":"tools/home_wifi.patch"}
        if label == "LAB_HOME_ANIM2457":
            source["animation_patch"] = "tools/animation_2457.patch"
    else:
        raise ValueError("unknown laboratory build")
    package = (folder/"custom-lab.safe").read_bytes()
    require(len(package) % RECORD == 0, "record alignment")
    pages, tags = [], []
    for start in range(0, len(package), RECORD):
        page = package[start:start+PAGE]
        tag, checksum = struct.unpack_from("<II", package, start+PAGE)
        require(zlib.crc32(page) == checksum, "record CRC")
        pages.append(page)
        tags.append(tag)
    require(tags[:3] == [0xfffffffc,0xfffffffe,0xffffffff] and tags[-2:] == [0x4007b800,0xffffffff], "envelope tags")
    require(tags[3:-2] == list(range(0x40000000, 0x40000000+len(custom), PAGE)), "Wi-Fi-only page addresses")
    metadata = json.loads(pages[0].split(b"\0",1)[0])
    require(metadata["build"] == label and metadata["wifiSig"] == after["input_sha1"], "lab metadata")
    lab_oid, lab_header_n = public_header(package)
    require(lab_oid == oid and int.from_bytes(lab_header_n,"little") == lab_n, "lab public header")
    fixture_key = bytes(range(16))[::-1]
    decoder = Cipher(algorithms.AES(fixture_key), CFB(pages[1][8:24])).decryptor()
    decoded = decoder.update(b"".join(pages[3:-1])) + decoder.finalize()
    require(decoded == custom.ljust((len(pages)-5)*PAGE, b"\xff") + pages[0], "lab package round trip")
    checks = {}
    for name, data, key, expected in (("stock_under_stock",stock,stock_n,True),
                                      ("custom_under_lab",package,lab_n,True),
                                      ("custom_under_stock",package,stock_n,False)):
        checks[name] = certificates(data, key, oid)
        require(all(row["passed"] == expected for row in checks[name]), name)
    return {"base_revision":"8a9fdc660b517d96d77cd870c266086deda4975f",
            "compiler_archive_git_blob":"25242f0a21cd41a2a2ca8a330cdc663fa076127a",
            "compiler":"Xtensa LX106 GCC 4.8.2, crosstool-NG 1.20.0",
            **source,"control":before,"custom":after,
            "elf_sha256":{name:sha((folder/f"{name}.elf").read_bytes()) for name in ("control","custom")},
            "package_sha256":sha(package),"package_records":len(tags),"wifi_data_pages":len(tags)-5,
            "metadata":metadata,"stock_public_modulus_sha256_le":sha(modulus),
            "lab_public_modulus_sha256_le":sha(lab_header_n),"custom_modulus_copies":custom.count(lab_header_n),
            "certificate_windows_header_then_payload":checks,"robot_io":False}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for arg in ("folder", "stock_package", "stock_image", "output"):
        parser.add_argument(arg, type=Path)
    args = parser.parse_args()
    result = run(args.folder, args.stock_package, args.stock_image)
    args.output.write_text(json.dumps(result, indent=2)+"\n", encoding="utf-8")
