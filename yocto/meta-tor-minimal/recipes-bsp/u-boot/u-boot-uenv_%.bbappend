do_deploy:append:pico-imx6ul() {
    # This WIC layout puts the read-only SquashFS on eMMC partition 2.
    cat >> ${DEPLOYDIR}/uEnv.txt <<'EOF'
mmcroot=/dev/mmcblk0p2 rootfstype=squashfs rootwait ro
display_autodetect=off
EOF
}
