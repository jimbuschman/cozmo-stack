"""Materialize pinned public files in an external cache, checking their Git object IDs."""
import argparse
import hashlib
from pathlib import Path
import subprocess
from concurrent.futures import ThreadPoolExecutor
from urllib.parse import quote
from urllib.request import urlopen

COZMO = "8a9fdc660b517d96d77cd870c266086deda4975f"
VECTOR = "669ec7499a7084640b57706a7937884a6568be50"
COZMO_PATHS = """
.gitmodules robot/crypto/opensafe.c robot/crypto/crypto.c robot/crypto/crypto.h
robot/crypto/makesafe.c robot/crypto/crunch.c robot/Makefile robot/espressif_bootloader/cboot.c
robot/tools/sign.py robot/tools/wifiAppImageHeader.py robot/robot41.uvprojx robot/robot.sct
robot/syscon/syscon.uvprojx robot/espressif/app/application/upgradeController.cpp
robot/fixture/releases/esp.factory.bin robot/fixture/releases/esp.boot.bin
robot/fixture/releases/robot.bin robot/fixture/releases/syscon.bin
engine/firmwareUpdater/firmwareUpdater.cpp robot/clad/src/clad/robotInterface/otaMessages.clad
robot/espressif_bootloader/flash_map.h robot/include/anki/cozmo/robot/flash_map.h
robot/supervisor/src/nvStorage.cpp robot/clad/src/clad/types/nvStorage.clad
""".split()
VECTOR_PATHS = """
platform/update-engine/update-engine.py robot/syscon/tools/sign.py robot/hal/dfu/dfu.c
robot/fixture/stm/releases/syscon.dfu robot/fixture/stm/releases/syscon_raw.bin robot/tools/dfu_notes.txt
""".split()


def materialize(cache, revision, path):
    oid = subprocess.check_output(["git", "-C", str(cache / "victor"), "rev-parse",
                                   f"{revision}:{path}"], text=True).strip()
    dest = cache / "sources" / revision / path
    if dest.exists():
        data = dest.read_bytes()
    else:
        url = f"https://raw.githubusercontent.com/kercre123/victor/{revision}/{quote(path)}"
        with urlopen(url, timeout=60) as response:
            data = response.read()
    actual = hashlib.sha1(f"blob {len(data)}\0".encode() + data).hexdigest()
    if actual != oid:
        raise ValueError(f"Git object mismatch for {revision}:{path}")
    if not dest.exists():
        dest.parent.mkdir(exist_ok=True, parents=True)
        dest.write_bytes(data)
    return path


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("cache", type=Path)
    parser.add_argument("--revision", default=COZMO)
    parser.add_argument("--paths", nargs="+")
    args = parser.parse_args()
    targets = ([(args.revision, p) for p in args.paths] if args.paths else
               [(r, p) for r, paths in ((COZMO, COZMO_PATHS), (VECTOR, VECTOR_PATHS)) for p in paths])
    with ThreadPoolExecutor(6) as pool:
        for path in pool.map(lambda rp: materialize(args.cache, *rp), targets):
            print(path)
