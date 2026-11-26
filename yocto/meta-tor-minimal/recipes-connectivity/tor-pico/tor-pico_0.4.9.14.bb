SUMMARY = "Tor client and v3 Onion Service daemon for the PICO"
LICENSE = "BSD-3-Clause & CC-BY-SA-4.0"
LICENSE:${PN} = "BSD-3-Clause"
LICENSE:${PN}-geoip = "CC-BY-SA-4.0"
LIC_FILES_CHKSUM = "file://LICENSE;md5=1c49e60ec3ca90464faf1a4d6c19e384 file://${COMMON_LICENSE_DIR}/CC-BY-SA-4.0;md5=4084714af41157e38872e798eb3fe1b1"
SRC_URI = "https://dist.torproject.org/tor-${PV}.tar.gz \
           file://0001-allow-private-time64-futex-waits.patch \
           file://0002-arm-time64-stats.patch \
           file://0003-arm-native-socket-io.patch \
           file://torrc file://tor-pico.service"
SRC_URI[sha256sum] = "182449ac1c8ff43278da27b69b02040e11d03d0327db6d9126e4190ec6235e4a"
DEPENDS = "libevent openssl zlib libseccomp"
S = "${UNPACKDIR}/tor-${PV}"
inherit autotools pkgconfig systemd useradd

# BitBake passes the verified cross tools with target-specific flags in their values.
EXTRA_OECONF = "--disable-tool-name-check --disable-asciidoc --disable-manpage --disable-unittests --disable-module-relay --disable-module-dirauth --enable-seccomp"
USERADD_PACKAGES = "${PN}"
GROUPADD_PARAM:${PN} = "-g 905 tor"
USERADD_PARAM:${PN} = "--uid 905 --gid tor --system --home /state/tor --no-create-home --shell /sbin/nologin tor"
SYSTEMD_SERVICE:${PN} = "tor-pico.service"

do_install:append () {
    install -d ${D}${sysconfdir}/tor ${D}${systemd_system_unitdir} ${D}${libdir}/tmpfiles.d
    install -m 0644 ${UNPACKDIR}/torrc ${D}${sysconfdir}/tor/torrc
    install -m 0644 ${UNPACKDIR}/tor-pico.service ${D}${systemd_system_unitdir}/
    printf 'd /state/tor 0700 tor tor -\nd /state/pico-onion 0750 tor tor -\n' > ${D}${libdir}/tmpfiles.d/tor-pico.conf
}

FILES:${PN} += "${libdir}/tmpfiles.d/tor-pico.conf"
PACKAGES += "${PN}-geoip"
FILES:${PN}-geoip = "${datadir}/tor/geoip ${datadir}/tor/geoip6"
