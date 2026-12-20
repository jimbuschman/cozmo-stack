# Evidence and reproduction

## Stock radio mode experiment

The recovered 2457 ESP image is pinned by SHA-256 in the runner. The historical Cozmo CLAD defines the radio-mode flags and the historical handler calls the PHY setter before applying station settings. In the 2457 binary the dispatch entry is `0x402058c8`, the flags handler is `0x402085f4` and the SDK PHY setter is `0x4020e374`. Its save call at `0x4020e3c3` targets `0x4020cc24`. The call at `0x4020e40a` enters `wifi_station_connect` at `0x4020d5ec`. The harness reads the current station SSID and password at the save and radio join (`0x40227744`) service boundaries. Each case starts from an independent ready, idle SDK fixture with PHY G. The harness dispatches synthetic AppConnect messages locally. RF, persistent storage, DHCP and hotspot services are modeled. [Flag definitions at 8a9fdc6](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/robot/clad/src/clad/robotInterface/appConnectMessage.clad) · [Historical configuration handler](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/robot/espressif/app/hal/wifi_configuration.cpp) · [Executed trials](results/stock-phy-join.json)

From the repository root in Linux or WSL, with the LX106-capable QEMU binary on PATH, run

```sh
r=re-analysis/research/firmware-recovery
python3 -B "$r/tools/test_stock_phy_join.py" "$(command -v qemu-system-xtensa)" \
  .scratch/cozmo-recovered-firmware/2457/wifi.bin "$r/results/stock-phy-join.json"
```

## Body sync indicator

The test pins the recovered 2457 body SHA-256, uses its load base `0x18000`, and runs the Thumb routine in Unicorn 2.1.4. At `0x1beaa` a literal load selects the three-light preset. At `0x1beae` a call enters the layer-aware setter. At `0x1bcd8` it copies 30 bytes to the layer's light states. The harness observes and returns from the output-update call to `0x1958c`. Reproduce from the repository root with the following command. [Experiment](tools/test_body_sync_lights.py) · [Results](results/body-sync-lights.json)

```sh
uv run --no-project --with unicorn==2.1.4 python re-analysis/research/firmware-recovery/tools/test_body_sync_lights.py .scratch/cozmo-recovered-firmware/2457/body.bin re-analysis/research/firmware-recovery/results/body-sync-lights.json
```

## Desktop customization build

The baseline is Cozmo commit `8a9fdc660b517d96d77cd870c266086deda4975f`. Its toolchain archive is Git blob `25242f0a21cd41a2a2ca8a330cdc663fa076127a`. Both builds used its Linux x86-64 compiler, HAL and the SDK archives checked into the same tree. Only the local paths to the compiler changed in the build utilities. The baseline used the DEVELOPMENT build type, newly generated RSA inputs and a public laboratory AES fixture. The variant also changed one diagnostic literal. Historical source and these test inputs differ from the stock 2457 build. [Compiler archive](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/vagtools/xtensa-lx106-elf-linux.tar.bz2) · [Build recipe](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/robot/Makefile) · [Packaging source](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/robot/tools/sign.py)

The executed build used WSL Linux x86-64, GNU make, host g++, OpenSSL 3, PyPy 2.7.18 (7.3.20), CPython 3.8.20 and PLY 3.4. The build environment used PyCryptodome 3.23.0 for the public header exporter. A separate CPython 3.8.20 environment ran the historical packager with PyCrypto 2.6.1 and pyelftools 0.31. PyCrypto's Python 3 conversion requires the legacy setuptools build. Its Unix CPU timer used a process-time compatibility alias. The package comment records the base commit and the explicit LAB_DIAGNOSTIC label. Each fresh run generates its own keys, IV, salts and timestamp, so artifact hashes can vary between runs. [Build script](tools/build_wifi_lab.sh) · [Independent verification script](tools/verify_wifi_lab.py)

From the project root on Linux, with an existing historical mirror, PyPy 2 executable, and `uv` available, use a new directory for each build. The verifier also accepts the saved artifacts in `.scratch/cozmo-recovered-firmware/wifi-lab`.

```bash
uv venv --python 3.8 /tmp/cozmo-build-env
uv pip install --python /tmp/cozmo-build-env/bin/python ply==3.4 pycryptodome==3.23.0 cryptography==47.0.0
uv venv --python 3.8 /tmp/cozmo-pack-env
uv pip install --python /tmp/cozmo-pack-env/bin/python setuptools==57.5.0 wheel==0.37.1 pyelftools==0.31
uv pip install --python /tmp/cozmo-pack-env/bin/python --no-cache --no-build-isolation pycrypto==2.6.1
r=re-analysis/research/firmware-recovery
bash "$r/tools/build_wifi_lab.sh" "$MIRROR" "$BUILD_DIR" "$PYPY2" \
    /tmp/cozmo-build-env/bin/python /tmp/cozmo-pack-env/bin/python
/tmp/cozmo-build-env/bin/python "$r/tools/verify_wifi_lab.py" "$BUILD_DIR/out" \
    .scratch/cozmo-safe-extraction/archived-2457.safe \
    .scratch/cozmo-recovered-firmware/2457/wifi.bin "$BUILD_DIR/verification.json"
```

## Wi-Fi startup trace reproduction

### Home Wi-Fi lab candidate

Use the compiler and Python environments in the desktop customization build above. Select a new output directory and pass `home` as the final build argument. The build first produces an original-source control, applies the checked-in research diff only to the external source copy, and rebuilds with the same compiler and lab keys. Its package uses the build label LAB_HOME_WIFI. Newly generated keys can change file hashes between builds. [Build script](tools/build_wifi_lab.sh) · [Patch](tools/home_wifi.patch) · [Recorded result](results/home-wifi.json)

```bash
r=re-analysis/research/firmware-recovery
f=.scratch/cozmo-recovered-firmware
bash "$r/tools/build_wifi_lab.sh" "$MIRROR" "$BUILD_DIR" "$PYPY2" \
    /tmp/cozmo-build-env/bin/python /tmp/cozmo-pack-env/bin/python home
/tmp/cozmo-build-env/bin/python "$r/tools/test_home_wifi.py" "$(command -v qemu-system-xtensa)" \
    "$BUILD_DIR/xtensa-lx106-elf/bin/xtensa-lx106-elf-nm" "$BUILD_DIR/out" \
    .scratch/cozmo-safe-extraction/archived-2457.safe "$f/2457/wifi.bin" "$BUILD_DIR/home-wifi.json"
```

The QEMU runner resolves fresh builds through the ELF symbols after comparing their flash text with the image. The stock control is pinned by SHA-256. The message union uses the generated three-byte alignment prefix, tag and payload. This test enters the compiled message dispatcher directly. It uses synthetic credentials and a private QEMU socket. The SDK radio-join command is the observation point. [Harness](tools/test_home_wifi.py) · [Historical flag and credential definitions](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/robot/clad/src/clad/robotInterface/appConnectMessage.clad)

### LAN handshake reproduction

Use Linux, Python 3, the existing QEMU LX106 system emulator and the archived compiler's `nm`. Input images and symbol-bearing ELFs are pinned to the earlier lab build. The input frames came from rows 1–3 of the saved operator session. Row 5 contains the robot's corresponding ping submessage. The harness supplies RAM allocation, ROM helpers, time, radio interface state and network interface output. It runs the firmware's lwIP input, socket callbacks, reliable transport, subnet routing and IP output without contacting a network. A separate fixture calls the original client acceptance setter, which the shipped background task calls at the end of successful initialization. [Harness](tools/test_lan_handshake.py) · [Historical background initialization](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/robot/espressif/app/application/backgroundTask.cpp#L321-L395)

```bash
r=re-analysis/research/firmware-recovery
python3 "$r/tools/test_lan_handshake.py" "$(command -v qemu-system-xtensa)" \
    "$BUILD_DIR/xtensa-lx106-elf/bin/xtensa-lx106-elf-nm" \
    .scratch/cozmo-recovered-firmware/home-wifi-lab \
    re-analysis/acceptance/hardware/20261204-114627-LLM-SESSION/frames.jsonl /tmp/lan-handshake.json
cmp /tmp/lan-handshake.json "$r/results/lan-handshake.json"
```

### Production stack and animation report

The host used Windows .NET 9 and the local stack at Git HEAD `0003f58ca539c2143f67f0e61ea500a41ee8a36d`. The results pin the compiled host and robot DLLs. The harness calls public `CozmoRobot.ConnectAsync` and `WaitUntilReadyAsync` using extracted resources and a temporary state directory. Its UDP peer binds only to `127.0.0.1:5551`. A stdio relay delivers those datagrams to the emulated ESP and returns the actual guest replies. Each test has a new process, guest, peer and state directory. The transport clocks run during the experiment, so timestamps, ephemeral ports and packet counts can vary. The assertions use message contents, destinations and gate outcomes. [C# runner](tools/stack-session/Program.cs) · [Guest driver](tools/test_stack_session.py) · [Production readiness predicate](../../../cozmo-stack/src/Cozmo.Robot/CozmoRobot.cs)

The corrected ESP is a lab build from `8a9fdc660b517d96d77cd870c266086deda4975f`. `RadioConnectionStateMachineUpdate` at `0x4020406c` supplies the ESP's identity. `GetVersionInfo` returned `0x4027e800`. The fixture placed the verified package header there and supplied the serial and revision from capture line 4. The host verified the received metadata hash. The lab candidate reported version 1 under its explicit lab label. `ProcessMessage` at `0x4020587c` handled manufacturing, sync and animation-init commands. The former two reached `i2spiQueueMessage` at `0x40210b1c`. `RTIP::Update` at `0x40205a14` read the selected captured reports through `i2spiGetCladMessage` at `0x40210c00`. Animation init reached the historical dispatcher path and the harness scheduled `AnimationController::Update` at `0x40208d14`. The observed animation report came from guest code. The fixture observes other host commands at dispatch entry and does not run their handlers. The application startup and guest boot, radio and bus scheduling are separate experiments. [Background task](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/robot/espressif/app/application/backgroundTask.cpp#L45-L100) · [Command dispatcher](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/robot/espressif/app/application/messages.cpp#L190-L214) · [RTIP forwarding](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/robot/espressif/app/application/rtip.cpp#L60-L114) · [Captured session](../../acceptance/hardware/20261204-114627-LLM-SESSION/frames.jsonl)

The stock 2457 sender at `0x40208af4` calls `0x402075b0` at `0x40208b20`. The getter reads the word at `0x3fff11f0`. Instructions at `0x40208b23` and `0x40208b26` store a byte at offset 14 and select a 15-byte body. The stock probe varies the word in guest RAM and observes the original call to `0x40208294`. The historical sender omitted that field. The C# short-read rule explains the earlier zero. The corrected guest used the source transport counter, with `0x123` seeded as a test input for the native-animation sessions. [Stock probe](tools/test_animation_counter.py) · [Counter outputs](results/animation-2457-counter.json) · [Original sender](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/robot/supervisor/src/animationController.cpp#L274-L290) · [CLAD and sender correction](tools/animation_2457.patch) · [C# reader](../../../cozmo-stack/src/Cozmo.Protocol/Clad/Clad.cs)

From the checkout root build the host with Windows .NET. The following commands use WSL with Windows interop. Set `QEMU` to the LX106-capable system emulator and `NM` to the archived compiler's nm executable. A fresh lab build uses the preceding build instructions with the final argument `home2457`. Use its output directory for `new` and supply its corresponding verification JSON to the session runner. Fresh keys and timestamps change the package and binary hashes.

```bash
r=re-analysis/research/firmware-recovery
f=.scratch/cozmo-recovered-firmware
new="$f/home-wifi-anim2457"
dotnet.exe build "$r/tools/stack-session/StackSession.csproj" --artifacts-path .scratch/fw-stack-session --nologo
host=.scratch/fw-stack-session/bin/StackSession/debug/StackSession.dll
cap=re-analysis/acceptance/hardware/20261204-114627-LLM-SESSION/frames.jsonl
resources=re-analysis/obb/assets/cozmo_resources
stock=.scratch/cozmo-safe-extraction/archived-2457.safe
"$BUILD_PYTHON" -B "$r/tools/test_home_wifi.py" "$QEMU" "$NM" "$new" "$stock" "$f/2457/wifi.bin" /tmp/home-anim.json --label LAB_HOME_ANIM2457
python3 -B "$r/tools/test_animation_counter.py" "$QEMU" "$f/2457/wifi.bin" /tmp/stock-counter.json
python3 -B "$r/tools/test_stack_session.py" "$QEMU" "$NM" "$f/home-wifi-lab" "$cap" "$host" "$resources" /tmp/replay-session.json
python3 -B "$r/tools/test_stack_session.py" "$QEMU" "$NM" "$f/home-wifi-lab" "$cap" "$host" "$resources" /tmp/old-animation.json --native-animation --only full
python3 -B "$r/tools/test_stack_session.py" "$QEMU" "$NM" "$new" "$cap" "$host" "$resources" /tmp/new-animation.json --native-animation --build-evidence /tmp/home-anim.json
```

Anki’s help center describes local entry into factory firmware on both backpack variants while disconnected from the app, followed by an official-app update. The article advises users to perform the reset when directed by support. The research reviewed the procedure without initiating a reset. [Anki support, factory firmware section](https://support.anki.bot/article/240-how-to-erase-or-restore-cozmo)

### Stock startup controls

The Wi-Fi experiment used the two saved images with pinned SHA-256 hashes and the archived build's symbol-bearing ELF. Build 2457 addresses were checked by matching instruction sequences, relative branch destinations, call targets and firmware literal loads. The recorded addresses are virtual addresses. IROM byte offsets are the recorded address minus `0x40203000`. The runner loads IROM and the original three ESP load segments into QEMU's `sim` machine and single-steps the selected firmware blocks over a private Unix debugger socket. The result contains each visited PC and every simulated service entry. Hooks record register A2 on entry, including calls for which that register is not an argument. [Pinned hashes, addresses and trace](results/wifi-startup.json) · [ELF and map](../../../.scratch/cozmo-recovered-firmware/wifi-lab/) · [Espressif interface definitions](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/robot/espressif/include/user_interface.h)

On Linux with Python 3 and `qemu-system-xtensa` built with the LX106 core, run from the project root. The tested binary was Debian QEMU 10.0.13, from `qemu-system-misc_10.0.13+ds-0+deb13u1_amd64.deb` (package SHA-256 `90fb5b804219f1716b94266a805efcfff41d090d640fd5d8ac0d64480cb67a21`). The experiment runs fixed, offline test cases and writes one JSON file. Compiler output from another lab build can differ because of the fresh keys. Use the recorded control binary for this address map. [QEMU LX106 core](https://github.com/qemu/qemu/tree/v10.0.0/target/xtensa/core-lx106) · [Test harness](tools/wifi_startup.py)

```bash
r=re-analysis/research/firmware-recovery
f=.scratch/cozmo-recovered-firmware
python3 "$r/tools/wifi_startup.py" "$(command -v qemu-system-xtensa)" \
    "$f/wifi-lab/control.bin" "$f/2457/wifi.bin" /tmp/wifi-startup.json
cmp /tmp/wifi-startup.json "$r/results/wifi-startup.json"
```

## Local inputs

The project checkout at the start of research was 0003f58ca539c2143f67f0e61ea500a41ee8a36d. The supplied research assignment authorizes this independent firmware study. The project state and scope place firmware updates outside the control stack. The historical M1 inventory establishes that the native loader looks for a NUL in the first 0x800 bytes at 0x677cf6. The actual sender is independently disassembled in this directory. [Project state](../../../PROJECT_STATE.md) · [Scope](../../SCOPE.md) · [M1 transport inventory](../../inventory/M1-transport.md) · [OBB inventory, §3](../../OBB_INVENTORY.md) · [Capability gap, §3.26](../../CAPABILITY_GAP.md)

| Input | Provenance |
|---|---|
| Seven app packages | main.1204.com.anki.cozmo.obb, unpacked under re-analysis/obb/assets/cozmo_resources/config/engine. Per-file SHA-256, relative input paths and embedded Git revisions are recorded in [packages.json](results/packages.json). |
| Three additional packages | Existing .scratch/cozmo-safe-extraction/archived-{2380,2444,2457}.safe. The earlier local archive reader selects named OBB members from the XAPK collection. This study reverified the bytes, metadata, certificates and applications. It did not reacquire the original outer XAPKs, so the outer archive of origin for each local copy is unconfirmed. [Earlier archive reader](../../../.scratch/read_cozmo_archive.py) · [Archive collection](https://archive.org/details/cozmo-xapk-collection) |
| Prior stored-page extraction | .scratch/cozmo-safe-extraction/manifest.json already identified the 2056-byte record and tag ordering. The research here adds the source-backed identities, decryption and independent application verification. [Earlier manifest](../../../.scratch/cozmo-safe-extraction/manifest.json) |
| Original Android engine | resources/lib/armeabi-v7a/libcozmoEngine.so, SHA-256 02263c07f6bb60f4d7f351a3667dca84fd3e6c0fc6f838e18b5de7cf4e2989e1. [ELF symbol and instruction extract](results/engine.json) |
| Community local reference | The PyCozmo flash-map notes describe slot lengths and their version pages. Its updater opens the complete file at offset zero. These corroborate the historical Anki source and shipped binary. [Flash map](../../reference/pycozmo-master-2026-09-18/docs/esp8266.md) · [Updater](../../reference/pycozmo-master-2026-09-18/tools/pycozmo_update.py) |

## Repository history

Each named repository was mirrored outside the project. After initial selective retrieval, an unfiltered fetch supplied the remaining objects. The final searches use all public mirrored refs and report zero missing reachable objects. The Git traversal gives a representative pathname per distinct object. A blob can occur under other paths. Submodule declarations and representative gitlinks were followed as historical evidence. The study does not assume access to every private Anki submodule, unadvertised ref, build-server artifact or external Git LFS object.

| Repository | Checked default tip | Machine-readable search |
|---|---|---|
| [kercre123/victor](https://github.com/kercre123/victor) | [669ec7499a7084640b57706a7937884a6568be50](https://github.com/kercre123/victor/commit/669ec7499a7084640b57706a7937884a6568be50) | [Refs, roots, submodules and search terms](results/history-victor.json) |
| [Victor-Rebuild/victor-doom-rebuild](https://github.com/Victor-Rebuild/victor-doom-rebuild) | [dfba5f6e96a121ec2cd440c7db0e78e8dd4c5d9f](https://github.com/Victor-Rebuild/victor-doom-rebuild/commit/dfba5f6e96a121ec2cd440c7db0e78e8dd4c5d9f) | [Snapshot results](results/history-victor-doom-rebuild.json) |
| [os-vector/wire-os-victor](https://github.com/os-vector/wire-os-victor) | [3cec4844d24c4719b5b3892e4979494bcd260424](https://github.com/os-vector/wire-os-victor/commit/3cec4844d24c4719b5b3892e4979494bcd260424) | [History results](results/history-wire-os-victor.json) |

- Commit a446a4c20c records lib/anki/cozmo-engine as gitlink f32fffaa29884154c182e530a124339685bbc609. The latter commit resolves within the larger mirror. The early unbrick tag points to ab10f8f9a6270158a8c2cadf667f303c778f8b27 and already contains Espressif, K02 and nRF fixture artifacts. [Historical gitlink](https://github.com/kercre123/victor/commit/a446a4c20c) · [Resolved engine commit](https://github.com/kercre123/victor/commit/f32fffaa29884154c182e530a124339685bbc609) · [Early fixture tree](https://github.com/kercre123/victor/tree/ab10f8f9a6270158a8c2cadf667f303c778f8b27/robot/fixture/releases)
- December 2017 merge c39736e944 names cozmo-one master 8a9fdc6. The earlier October revision 4ad7e078 removed v1 material on a different line of development. Cozmo source remains reachable through the merged history. The .gitmodules at 8a9fdc6 lists audio, DAS and SDK dependencies. [Merge](https://github.com/kercre123/victor/commit/c39736e944) · [Removal](https://github.com/kercre123/victor/commit/4ad7e0782e1cded0732e4813466d23da1d7a6a81) · [Submodule declarations](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/.gitmodules)
- Across the old Cozmo revision, original 2019 Vector tree and both rebuild tips, crypto/aes.cpp has blob b3c78807366a2542c83bbdc69b1079e121eb5e8f and crypto/crc32.cpp has blob b9ded474a130125fe8fcab70b9fe8be0e5dfd0a0. This is direct file identity. The use of these routines in a given update format is established separately at its caller. [Cozmo AES](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/crypto/aes.cpp) · [Doom rebuild AES](https://github.com/Victor-Rebuild/victor-doom-rebuild/blob/dfba5f6e96a121ec2cd440c7db0e78e8dd4c5d9f/crypto/aes.cpp) · [WireOS AES](https://github.com/os-vector/wire-os-victor/blob/3cec4844d24c4719b5b3892e4979494bcd260424/crypto/aes.cpp)
- A historical release tree contains coexisting cozmo.safe, cozmo.signed.safe, cozmo.unsafe and esp.user.bin. The historical artifact pass treats the actual trailers as evidence for each revision's format. The selected debug AXFs have blob IDs e7cec323c9d38541d3d3beaad3b9fb46daae4ab5 and 6d33089df7ce6be8be827e798a386727fb0896b9. [Historical tree](https://github.com/kercre123/victor/tree/c1a5b78cbeb60963c49885956f9448c207552b64/robot/releases) · [Per-blob results](results/historical-artifacts.json)

## Cozmo source

The primary commit for the compatible build and receiver is **8a9fdc660b517d96d77cd870c266086deda4975f**. The nine local package headers carry different build revisions. Compatibility here is established by experiments against each package.

| Question | Original source |
|---|---|
| Target and inputs of the app packer | [Robot firmware Makefile, lines 23–39 and 178–179](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/robot/Makefile) |
| CFB, record CRC, RSA digest windows, OID, tags, AXF SHA-1 and Wi-Fi note | [robot/tools/sign.py, lines 58–159, 181–223 and 243–303](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/robot/tools/sign.py) |
| Format version 1 | [Earlier signer before the hardware-revision change](https://github.com/kercre123/victor/blob/58e56e58dd46e59f55641d4faa13675729a97b6b/robot/tools/sign.py) · [Version transition](https://github.com/kercre123/victor/commit/d75ec738f390c9063118c65cf208182c904ae530) |
| Receiver and certificate check | [upgradeController.cpp, lines 507–585, 619–647, 678–773 and 882–887](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/robot/espressif/app/application/upgradeController.cpp) · [RSA verification](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/crypto/rsa_pss.cpp) |
| ARM lengths, checksum, entry and architecture | [ELF flattening](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/robot/tools/elfInfo.py) · [Boot header CRC](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/robot/tools/boot_header.py) · [RTIP target](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/robot/robot41.uvprojx#L16-L20) · [RTIP startup](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/robot/startup/startup_MK02F12810.s) · [Body target](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/robot/syscon/syscon.uvprojx#L16-L20) · [Body startup](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/robot/syscon/hal/startup_nrf51.s) |
| ESP image lengths, slot validation and linked IROM locations | [Header generator](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/robot/tools/wifiAppImageHeader.py) · [cboot.c](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/robot/espressif_bootloader/cboot.c) · [Flash sectors](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/robot/include/anki/cozmo/robot/flash_map.h) · [Application linker](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/robot/espressif/ld/espressif_application.ld#L8) · [Factory linker](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/robot/espressif/ld/espressif_factory.ld#L8) |
| Independent artifacts | [Factory release directory and test script](https://github.com/kercre123/victor/tree/8a9fdc660b517d96d77cd870c266086deda4975f/robot/fixture/releases) · [ESP ROM image specification](https://docs.espressif.com/projects/esptool/en/latest/esp8266/advanced-topics/firmware-image-format.html) |

## Protocol and readback

- Native Android artifact. LoadHeaderData starts at 0x00677c3c and SendWriteMessages at 0x00677f10. The instruction list preserves original bytes and virtual addresses. The historical sender source supplies the matching data flow and initialization. [Binary result](results/engine.json) · [Firmware updater, lines 129 and 488–516](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/engine/firmwareUpdater/firmwareUpdater.cpp)
- OTA Write/Ack, bounded version JSON and recovery-mode types are explicit in the original schema. The factory-update receiver reads its own storage at upgradeController.cpp:1086–1131. [OTA CLAD](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/robot/clad/src/clad/robotInterface/otaMessages.clad) · [Recovery receiver](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/robot/espressif/app/application/upgradeController.cpp#L1086)
- Ordinary and factory/fixture NV read dispatch, ordinary region limits, the body key lookup and the factory test dispatcher bound the claims in the report. [ESP NV reader, lines 416–454](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/robot/supervisor/src/nvStorage.cpp#L416) · [NV definitions](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/robot/clad/src/clad/types/nvStorageTypes.clad) · [Body handler, line 166](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/robot/syscon/hal/messages.cpp#L166) · [Factory test source](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/robot/espressif/app/factory/factoryTests.cpp)
- AppConnect includes string, flags and IP-query messages. The ESP dispatcher invokes the first two Wi-Fi configuration handlers. [AppConnect schema](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/robot/clad/src/clad/robotInterface/appConnectMessage.clad) · [Dispatcher](https://github.com/kercre123/victor/blob/8a9fdc660b517d96d77cd870c266086deda4975f/robot/espressif/app/application/messages.cpp#L146)

## Physical reference

The supplied guide's pages 6–10 describe the author's physical extraction, image selection and patch observation. Page 9 was also rendered for visual inspection. SHA-256 is a8cdd9b2bbcdc755b62acfd59852f23e163b39db4e1968fc1eedb3b3454b4b33 for the guide and f7f8eb02e067d5896711fff885356bc3052b9f2af074dbf8e15b6e53fbaac2a4 for the kit. Every ZIP member was hashed, including its identical copy of the guide. [Guide](../../../.codex-attachments/4a15cce1-f4df-4f1d-91fb-29b71a7e6d1e/22f3cbb3-cdb2-4c8a-a663-f438c8814d1a/cozmo-wifi-guide.pdf) · [Toolkit](../../../.codex-attachments/4a15cce1-f4df-4f1d-91fb-29b71a7e6d1e/cba5822a-f35f-4569-b339-ac8dd7a2f9a3/cozmo-wifi-kit.zip) · [Member manifest](results/host-checks.json)

## Vector formats

- The Anki-era Linux reader verifies the manifest and plaintext digest and dispatches full, delta and factory/recovery images. The later snowboy reader has different verification behavior. The conclusions about original Anki validation use the April 2019 revision. [Original update-engine.py](https://github.com/kercre123/victor/blob/e854a37bfdd7ee7b547e64161d534056592a9055/platform/update-engine/update-engine.py) · [Later reader for comparison](https://github.com/kercre123/victor/blob/669ec7499a7084640b57706a7937884a6568be50/platform/update-engine/update-engine.py)
- The related OS build repository, separate from wire-os-victor, supplies the generator. Lines 75–91 specify compression, encryption and manifest signature. Lines 123–142 give archive member order for its two output targets. [Pinned WireOS Makefile](https://github.com/os-vector/wire-os/blob/a6e4c3a88da42a08085b084791444f736164b62d/ota/Makefile) · [Independent transform result](results/vector-transform.json)
- The original STM32 signer and boot code share the fixed flash boundaries. The downloaded public fixture is indexed by Git object and SHA-256. [2019 signer](https://github.com/kercre123/victor/blob/e854a37bfdd7ee7b547e64161d534056592a9055/robot/syscon/tools/sign.py) · [Boot validation](https://github.com/kercre123/victor/blob/e854a37bfdd7ee7b547e64161d534056592a9055/robot/syscon/boot/main.cpp) · [DFU sender](https://github.com/kercre123/victor/blob/669ec7499a7084640b57706a7937884a6568be50/robot/hal/dfu/dfu.c) · [Fixture](https://github.com/kercre123/victor/blob/669ec7499a7084640b57706a7937884a6568be50/robot/fixture/stm/releases/syscon.dfu)

## Host analysis

[Capstone ESP8266 mode](https://github.com/capstone-engine/capstone/blob/next/cs.c) · [Ghidra Xtensa processor](https://github.com/NationalSecurityAgency/ghidra/tree/master/Ghidra/Processors/Xtensa) · [QEMU Xtensa boards](https://www.qemu.org/docs/master/system/target-xtensa.html) · [Renode board support](https://renode.readthedocs.io/en/latest/introduction/supported-boards.html) · [Renode nRF51822 test coverage](https://antmicro.com/platforms/renode/) · [Unicorn supported CPUs](https://www.unicorn-engine.org/)

## Reproducing the experiments

Run from the project root with Python 3 and the cryptography package. Set an external cache and an ignored output directory. The named Git mirrors are about 3.5 GiB by GitHub's size estimates. The historical content search expands compressed objects transiently. The original run used Git 2.49, Capstone wheel 6.0.0a11 and Zig 0.13.0. Git on Windows should use reftable for branch names that differ only in case.

```powershell
$fw = 're-analysis/research/firmware-recovery'
$cache = Join-Path $env:TEMP 'cozmo-firmware-research-20261205'
$engine = 're-analysis/obb/assets/cozmo_resources/config/engine'
$archives = '.scratch/cozmo-safe-extraction'
$images = '.scratch/cozmo-recovered-firmware'
$rev = '8a9fdc660b517d96d77cd870c266086deda4975f'
$vector = '669ec7499a7084640b57706a7937884a6568be50'
git clone --mirror --ref-format=reftable https://github.com/kercre123/victor "$cache/victor"
git clone --mirror --ref-format=reftable https://github.com/Victor-Rebuild/victor-doom-rebuild "$cache/victor-doom-rebuild"
git clone --mirror --ref-format=reftable https://github.com/os-vector/wire-os-victor "$cache/wire-os-victor"
python "$fw/tools/public_blobs.py" $cache
python "$fw/tools/recover.py" --engine $engine --archives $archives --makefile "$cache/sources/$rev/robot/Makefile" --out $images --results "$fw/results" --zip "$images/cozmo-applications.zip"
python "$fw/tools/search_history.py" $cache "$fw/results"
python "$fw/tools/historical_artifacts.py" "$cache/victor" $images "$fw/results"
python "$fw/tools/check_factory.py" "$cache/victor" "$fw/results/factory.json"
python -m pip install --target "$cache/host-tools" capstone==6.0.0a11 ziglang==0.13.0
$env:PYTHONPATH = "$cache/host-tools"
python "$fw/tools/host_checks.py" --cache $cache --engine $engine --archives $archives --images $images --attachments .codex-attachments --results "$fw/results" --zig "$cache/host-tools/ziglang/zig.exe"
python "$fw/tools/engine_sender.py" resources/lib/armeabi-v7a/libcozmoEngine.so "$fw/results/engine.json"
python "$fw/tools/vector_transform.py" 'C:/Program Files/Git/mingw64/bin/openssl.exe' "$cache/sources/$vector/robot/fixture/stm/releases/syscon.dfu" "$fw/results/vector-transform.json"
```

The extraction step also works with a previously materialized historical Makefile and the local packages alone. Omitting --archives gives the six OBB versions. The extractor refuses to overwrite a differing binary. Relative file offsets in the package manifest refer to the original SAFE file. Offsets inside a controller entry refer to that controller's unpadded application file. The entropy CSV uses the concatenated encrypted page data with trailers and special records removed.
