"""Offline signature controls for the captured build. Does not construct an update."""
import argparse
import hashlib
import json
from pathlib import Path
import struct
import subprocess

from recover import PAGE, RECORD, require, verify_certificate


def public_header(package):
    page = package[RECORD:RECORD+PAGE]
    require(page[:4] == b"CZM0", "missing robot header")
    version, = struct.unpack_from("<I", page, 4)
    require(version in (1, 2), "unknown container version")
    pos = 81 if version == 2 else 80
    size, = struct.unpack_from("<H", page, pos)
    oid = page[pos+2:pos+2+size]
    pos += 2+size
    n, = struct.unpack_from("<H", page, pos)
    modulus = page[pos+2:pos+2+n]
    require(len(modulus) == n == 256, "unexpected modulus size")
    return oid, modulus


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("package", "wifi_image", "factory_image", "mirror", "output"):
        parser.add_argument(name, type=Path)
    args = parser.parse_args()
    package = args.package.read_bytes()
    metadata = json.loads(package[:PAGE].split(b"\0", 1)[0])
    require(metadata["version"] == 2457, "expected build 2457")
    oid, modulus = public_header(package)
    historical = "c1a5b78cbeb60963c49885956f9448c207552b64:robot/releases/cozmo.signed.safe"
    old = subprocess.check_output(["git","-C",str(args.mirror),"show",historical])
    old_oid, old_modulus = public_header(old)
    require(old_modulus == modulus, "historical public modulus mismatch")
    public_n = int.from_bytes(modulus, "little")
    for data, algo_oid in ((old, old_oid), (package, oid)):
        verify_certificate(data[2*RECORD:2*RECORD+PAGE], data[:2*RECORD], public_n, algo_oid)
        verify_certificate(data[-RECORD:-8], data[3*RECORD:-RECORD], public_n, algo_oid)
    # Change only the detached verifier input in memory. No modified package is emitted.
    sample = bytearray(package[3*RECORD:-RECORD])
    sample[len(sample)//2] ^= 1
    try:
        verify_certificate(package[-RECORD:-8], sample, public_n, oid)
    except ValueError as exc:
        require(str(exc) == "certificate digest", "unexpected failure mechanism")
    else:
        raise ValueError("negative control was accepted")
    refs = {}
    for file in (args.wifi_image, args.factory_image):
        image = file.read_bytes()
        require(modulus in image, "public anchor absent in " + file.name)
        refs[file.name] = {"sha256": hashlib.sha256(image).hexdigest(),
                           "modulus_copies": image.count(modulus)}
    result = {"package_sha256": hashlib.sha256(package).hexdigest(), "version":metadata["version"],
              "package_build_label":metadata.get("build"), "historical_artifact":historical,
              "historical_sha256":hashlib.sha256(old).hexdigest(),
              "rsa_public_modulus_sha256_le":hashlib.sha256(modulus).hexdigest(),
              "public_anchor_in_images":refs, "valid_certificate_windows_per_artifact":2,
              "stock_signature_over_changed_payload":"digest mismatch",
              "limits":"Detached host check. Installed bootloader identity, owner signing access, and recovery after loss of network access were not tested."}
    args.output.write_text(json.dumps(result,indent=2)+"\n")
