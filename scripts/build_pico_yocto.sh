#!/usr/bin/env bash
set -eo pipefail

if [[ $# -lt 1 || $# -gt 2 || "${2:-build}" != build && "${2:-build}" != check ]]; then
    echo "Usage: bash scripts/build_pico_yocto.sh NATIVE_BSP_DIRECTORY [build|check]" >&2
    exit 2
fi
if [[ $(uname -s) != Linux || $(id -u) == 0 ]]; then
    echo "Build from an unprivileged native Linux account." >&2
    exit 2
fi
repo_root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd -P)
mkdir -p -- "$1"
bsp=$(cd "$1" && pwd -P)
case "$bsp/" in
    *" "*|/mnt/[a-z]/*) echo "Choose a native Linux build directory without spaces." >&2; exit 2 ;;
esac

readarray -t manifest < <(python3 - "$repo_root/config/pico-bsp.lock.json" <<'PY'
import json
import sys
with open(sys.argv[1], encoding="utf-8") as stream:
    entry = json.load(stream)["manifest"]
for field in ("url", "revision", "name", "sha256"):
    print(entry[field])
PY
)
cd "$bsp"
repo init -u "${manifest[0]}" -b "${manifest[1]}" -m "${manifest[2]}" --no-clone-bundle --no-partial-clone
test "$(git -C .repo/manifests rev-parse HEAD)" = "${manifest[1]}"
printf '%s  .repo/manifests/%s\n' "${manifest[3]}" "${manifest[2]}" | sha256sum -c
repo sync -c -j8 --fail-fast
repo manifest -r -o resolved.xml

cd "$repo_root"
inputs=$(find device/pico-agent yocto/meta-tor-minimal -type f -print0 | sort -z | xargs -0 sha256sum | sha256sum)
lock=$(sha256sum config/pico-bsp.lock.json scripts/build_pico_yocto.sh)
fingerprint=$(printf '%s\n%s\n' "$inputs" "$lock" | sha256sum)
build_dir="$bsp/build-pico-${fingerprint:0:20}"
project="$build_dir/project"
mkdir -p "$project"
cp -a device yocto "$project/"

source "$bsp/sources/openembedded-core/oe-init-build-env" "$build_dir"
cat >conf/local.conf <<'LOCAL'
MACHINE = "pico-imx6ul"
DISTRO = "poky"
INIT_MANAGER = "systemd"
IMX_DEFAULT_BSP = "nxp"
BASEBOARD = "pi"
BASE_BOARD = "${BASEBOARD}"
DISPLAY_INFO = ""
ALT_FDTNAME = "imx6ul-pico-pi-qca"
KERNEL_DEVICETREE = "nxp/imx/imx6ul-pico-pi-qca.dtb"
PREFERRED_PROVIDER_virtual/kernel = "linux-tn-imx"
PREFERRED_PROVIDER_virtual/bootloader = "u-boot-tn-imx"
DISTRO_FEATURES:remove = "alsa bluetooth wifi wayland x11 opengl pulseaudio ptest"
MACHINE_FEATURES:remove = "wifi bluetooth nxpwifi-all-sdio"
# Keep the MX6 SDMA firmware from linux-firmware and omit e-paper support.
MACHINE_FIRMWARE:remove = "firmware-imx-epdc firmware-imx-sdma-imx6q"
MACHINE_ESSENTIAL_EXTRA_RRECOMMENDS:append = " linux-firmware-imx-sdma-imx6q"
DISTRO_FEATURES:append = " systemd-resolved"
PACKAGECONFIG:append:pn-systemd = " timesyncd resolved nss-resolve"
BBMASK += "meta-tn-imx-bsp/(recipes-containers/(docker-disk|docker-compose)/|recipes-tn/images/) meta-imx-bsp/recipes-multimedia/wireplumber/ meta-imx-sdk/dynamic-layers/openembedded-layer/recipes-multimedia/dvb-apps/"
# The NXP append substitutes other firmware and deletes the upstream SDMA package.
BBMASK += "meta-imx-bsp/recipes-kernel/linux-firmware/linux-firmware_.*[.]bbappend"
BB_NUMBER_THREADS = "8"
PARALLEL_MAKE = "-j 8"
BB_GENERATE_MIRROR_TARBALLS = "1"
LOCAL
printf 'DL_DIR = "%s/downloads"\nSSTATE_DIR = "%s/sstate-cache"\n' "$bsp" "$bsp" >>conf/local.conf
printf 'BB_HASHSERVE_DB_DIR = "${SSTATE_DIR}"\n' >>conf/local.conf
cat >conf/bblayers.conf <<LAYERS
BBPATH = "\${TOPDIR}"
BBFILES ?= ""
BBLAYERS ?= " \\
 $bsp/sources/openembedded-core/meta \\
 $bsp/sources/meta-yocto/meta-poky \\
 $bsp/sources/meta-freescale \\
 $bsp/sources/meta-freescale-3rdparty \\
 $bsp/sources/meta-freescale-distro \\
 $bsp/sources/meta-imx/meta-imx-bsp \\
 $bsp/sources/meta-imx/meta-imx-sdk \\
 $bsp/sources/meta-arm/meta-arm \\
 $bsp/sources/meta-arm/meta-arm-toolchain \\
 $bsp/sources/meta-openembedded/meta-oe \\
 $bsp/sources/meta-openembedded/meta-perl \\
 $bsp/sources/meta-openembedded/meta-python \\
 $bsp/sources/meta-openembedded/meta-networking \\
 $bsp/sources/meta-tn-imx-bsp \\
 $project/yocto/meta-tor-minimal \\
 "
LAYERS
cp "$bsp/resolved.xml" conf/resolved.xml
targets=(tor-image-baseline tor-image-minimal)
if [[ "${2:-build}" == check ]]; then
    bitbake -n "${targets[@]}"
else
    bitbake "${targets[@]}"
fi
