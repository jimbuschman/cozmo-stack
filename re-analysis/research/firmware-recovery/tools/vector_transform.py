"""Reproduce the Vector OS member transform on a public DFU used as test bytes."""
import argparse
import gzip
import hashlib
import json
from pathlib import Path
import subprocess
from cryptography.hazmat.primitives.ciphers import Cipher, algorithms, modes


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("openssl",type=Path)
    p.add_argument("fixture",type=Path)
    p.add_argument("output",type=Path)
    args = p.parse_args()
    original = args.fixture.read_bytes()
    compressed = gzip.compress(original, mtime=0)
    # Public synthetic password, unique to this non-installable memory-only test.
    pw = b"format-test"
    cmd = [str(args.openssl),"enc","-aes-256-ctr","-md","md5","-pass","pass:"+pw.decode()]
    encrypted = subprocess.run(cmd,input=compressed,capture_output=True,check=True).stdout
    if encrypted[:8] != b"Salted__":
        raise ValueError("unexpected OpenSSL salt envelope")
    material = b""
    digest = b""
    while len(material) < 48:
        digest = hashlib.md5(digest+pw+encrypted[8:16]).digest()
        material += digest
    dec = Cipher(algorithms.AES(material[:32]),modes.CTR(material[32:48])).decryptor()
    result = gzip.decompress(dec.update(encrypted[16:])+dec.finalize())
    if original != result:
        raise ValueError("round trip mismatch")
    args.output.write_text(json.dumps({
        "openssl":subprocess.check_output([str(args.openssl),"version"],text=True).strip(),
        "public_fixture":args.fixture.name,"original_bytes":len(original),"verified_sha256":hashlib.sha256(result).hexdigest(),
        "test":"gzip, salted OpenSSL AES-256-CTR -md md5, independent EVP_BytesToKey decrypt, gunzip, byte comparison",
        "scope":"member transform only, synthetic password, no installable OS package"
    },indent=2)+"\n")


if __name__=="__main__":
    main()
