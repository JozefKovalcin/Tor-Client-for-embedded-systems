require recipes-core/images/core-image-minimal.bb

COMPATIBLE_MACHINE = "^pico-imx6ul$"
IMAGE_FEATURES = "read-only-rootfs"
IMAGE_INSTALL:append = " tor-pico pico-agent systemd-networkd iproute2"
IMAGE_FSTYPES = "wic squashfs-xz"
WKS_FILE = "tor-pico-emmc.wks.in"
WKS_FILE_DEPENDS:append = " squashfs-tools-native"
WIC_CREATE_EXTRA_ARGS:append = " --no-fstab-update"
ROOTFS_POSTPROCESS_COMMAND:append = " tor_pico_mounts; "

tor_pico_mounts () {
    install -d ${IMAGE_ROOTFS}/state
    printf 'LABEL=tor-state /state ext4 rw,nodev,nosuid,noexec 0 2\n' >> ${IMAGE_ROOTFS}${sysconfdir}/fstab
}
