SUMMARY = "Authenticated USB Tor Manager endpoint for PICO"
LICENSE = "MIT"
LIC_FILES_CHKSUM = "file://${COMMON_LICENSE_DIR}/MIT;md5=0835ade698e0bcf8506ecda2f7b4f302"
FILESEXTRAPATHS:prepend := "${THISDIR}/../../../../device:"
SRC_URI = "file://pico-agent/ file://pico-agent.service file://pico-usb.service file://pico-usb-start file://10-pico-usb.network file://20-pico-ethernet.network"
S = "${UNPACKDIR}/pico-agent"
DEPENDS = "go-native"
RDEPENDS:${PN} = "tor-pico iproute2"
inherit systemd useradd
COMPATIBLE_MACHINE = "^pico-imx6ul$"
USERADD_PACKAGES = "${PN}"
GROUPADD_PARAM:${PN} = "--system pico-agent"
USERADD_PARAM:${PN} = "--system --gid pico-agent --home /state/pico-agent --no-create-home --shell /sbin/nologin pico-agent"
SYSTEMD_SERVICE:${PN} = "pico-agent.service pico-usb.service"

do_compile () {
    export GOOS=linux GOARCH=arm GOARM=7 CGO_ENABLED=0 GOTOOLCHAIN=local GOPROXY=off GOSUMDB=off
    export GOCACHE="${B}/go-cache"
    go build -trimpath -ldflags="-s -w -buildid=" -o "${B}/pico-agent" .
}

do_install () {
    install -d ${D}${bindir} ${D}${libexecdir} ${D}${systemd_system_unitdir} ${D}${libdir}/tmpfiles.d ${D}${sysconfdir}/systemd/network
    install -m 0755 ${B}/pico-agent ${D}${bindir}/
    install -m 0755 ${S}/usb-ncm.sh ${D}${libexecdir}/pico-usb-ncm
    install -m 0755 ${UNPACKDIR}/pico-usb-start ${D}${libexecdir}/
    install -m 0644 ${UNPACKDIR}/pico-agent.service ${UNPACKDIR}/pico-usb.service ${D}${systemd_system_unitdir}/
    install -m 0644 ${UNPACKDIR}/*.network ${D}${sysconfdir}/systemd/network/
    printf 'd /state/pico-agent 0700 pico-agent pico-agent -\n' > ${D}${libdir}/tmpfiles.d/pico-agent.conf
}

FILES:${PN} += "${libdir}/tmpfiles.d/pico-agent.conf"
