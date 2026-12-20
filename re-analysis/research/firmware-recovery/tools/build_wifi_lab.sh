#!/usr/bin/env bash
# Linux x86-64. Arguments: historical Git mirror, new output directory, PyPy2
# executable, Python 3.8 with ply, Python 3.8 with legacy PyCrypto and pyelftools.
set -euo pipefail
umask 077
mirror=$(realpath "$1")
root=$(realpath -m "$2")
py2=$(realpath "$3")
# Preserve the virtual environments when paths contain symlinks.
build_python=$(realpath -s "$4")
sign_python=$(realpath -s "$5")
variant=${6:-diagnostic}
here=$(dirname "$(realpath "$0")")
case "$variant" in
    diagnostic) label=LAB_DIAGNOSTIC ;;
    home) label=LAB_HOME_WIFI ;;
    home2457) label=LAB_HOME_ANIM2457 ;;
    *) echo "Expected diagnostic, home or home2457" >&2; exit 2 ;;
esac
rev=8a9fdc660b517d96d77cd870c266086deda4975f
mkdir "$root"
cd "$root"
mkdir src bin out
git -C "$mirror" archive "$rev" -- robot/espressif robot/espressif_bootloader \
    robot/tools robot/include robot/hal robot/clad robot/supervisor robot/Makefile \
    robot/transport robot/syscon/hal robot/sim_hal tools/message-buffers crypto \
    clad robot2/hal vagtools/xtensa-lx106-elf-linux.tar.bz2 | tar xf - -C src
tar xjf src/vagtools/xtensa-lx106-elf-linux.tar.bz2
ln -s "$py2" bin/python
export PATH="$root/bin:$(dirname "$build_python"):$root/xtensa-lx106-elf/bin:$PATH"
# A symlink outside a venv can lose its pyvenv.cfg. Use an executable wrapper.
printf '#!/bin/sh\nexec "%s" "$@"\n' "$build_python" > bin/python3
chmod +x bin/python3
# sign.py records Git HEAD. Supply the authentic base commit in a local bare
# repository. The LAB_DIAGNOSTIC metadata identifies the local modification.
git init --quiet --bare base.git
actual=$(git -C "$mirror" cat-file commit "$rev" | git --git-dir=base.git hash-object -w -t commit --stdin)
test "$actual" = "$rev"
printf '%s\n' "$rev" > base.git/HEAD
export GIT_DIR="$root/base.git"
openssl genrsa -traditional -out lab.pem 2048
trap 'rm -f "$root/lab.pem" "$root/group.pem"' EXIT
openssl pkey -in lab.pem -pubout -out out/lab-public.pem
openssl genrsa -3 -traditional -out group.pem 2048
openssl pkey -in group.pem -pubout -out group-public.pem
# Public laboratory fixture. The historical image and package share this test value.
aes=000102030405060708090a0b0c0d0e0f
cd src/robot
sed -i 's|/opt/xtensa-lx106-elf/bin/||g' espressif/Makefile espressif/tools/gen_appbin.py
make generated/build_type.h generated/publickeys.h DIFFIE_KEY="$root/group-public.pem" \
    DEVELOPMENT_KEY="$root/out/lab-public.pem" AES_KEY="$aes"
make -C clad esp
make -C clad python
make AnkiLog
make -C espressif lib/libmain_w.a
build_image() {
    make -C espressif/app ROBOT_INC_DIR="$PWD/include" ROBOT_HAL_INC_DIR="$PWD/hal/include" \
        BOOT=new APP=1 SPI_SPEED=80 SPI_MODE=QIO SPI_SIZE_MAP=3 LD_FILE=../ld/espressif_application.ld
    python3 tools/wifiAppImageHeader.py espressif/bin/upgrade/user1.2048.new.3.bin "$root/out/$1.bin"
    cp espressif/app/.output/eagle/release/image/eagle.app.v6.out "$root/out/$1.elf"
    cp espressif/app/esp.map "$root/out/$1.map"
}
build_image control
if [[ "$variant" == home || "$variant" == home2457 ]]; then
    patch --fuzz=0 -p1 < "$here/home_wifi.patch"
    if [[ "$variant" == home2457 ]]; then
        patch --fuzz=0 -p1 < "$here/animation_2457.patch"
        make -C clad esp
        make -C clad python
        make -C espressif/app clean
    fi
else
    file=espressif/app/application/rtip.cpp
    test "$(grep -Fc 'Wifi rcvd msg bound below' "$file")" = 1
    sed -i 's/Wifi rcvd msg bound below/WiFi rcvd msg bound below/' "$file"
fi
build_image custom
printf '#define %s 1\n' "$label" > "$root/label.h"
# Legacy PyCrypto calls the pre-3.8 Unix CPU timer while collecting entropy.
mkdir "$root/compat"
echo 'import time; time.clock = time.process_time' > "$root/compat/sitecustomize.py"
PYTHONPATH="$root/compat" "$sign_python" tools/sign.py -w "$root/out/custom.bin" -s "$aes" "$root/lab.pem" \
    -t "$root/label.h" -c 1 "$root/out/custom-lab.safe"
