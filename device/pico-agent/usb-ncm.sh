#!/bin/sh
set -eu

# 1209:0001 is only for private testing and is not unique.
root=/sys/kernel/config/usb_gadget/tor-pico
address=fe80::70:6f:1/64

stop() {
    [ -d "$root" ] || return 0
    printf '\n' >"$root/UDC"
    if [ -L "$root/configs/c.1/ncm.usb0" ]; then
        rm "$root/configs/c.1/ncm.usb0"
    fi
    for entry in configs/c.1/strings/0x409 configs/c.1 functions/ncm.usb0 strings/0x409; do
        [ ! -d "$root/$entry" ] || rmdir "$root/$entry"
    done
    rmdir "$root"
}

case "${1:-}" in
    stop) stop; exit ;;
    start) ;;
    *) echo 'Usage: usb-ncm.sh start VID PID SERIAL DEVICE_MAC HOST_MAC | stop' >&2; exit 2 ;;
esac

[ "$#" -eq 6 ]
hex_id() { printf '%s\n' "$1" | grep -Eq '^[0-9A-Fa-f]{4}$' && [ "$1" != 0000 ] && [ "$1" != ffff ] && [ "$1" != FFFF ]; }
local_mac() { printf '%s\n' "$1" | grep -Eq '^[0-9A-Fa-f][26aAeE](:[0-9A-Fa-f]{2}){5}$'; }
hex_id "$2"
hex_id "$3"
printf '%s\n' "$4" | grep -Eq '^[A-Za-z0-9]{12,32}$'
local_mac "$5"
local_mac "$6"
[ "$(printf '%s' "$5" | tr A-F a-f)" != "$(printf '%s' "$6" | tr A-F a-f)" ]
if [ "$2:$3" = 1209:0001 ] && [ "${PICO_PRIVATE_USB_TEST:-0}" != 1 ]; then
    echo 'The private test VID/PID requires PICO_PRIVATE_USB_TEST=1.' >&2
    exit 2
fi
udc=ci_hdrc.0
[ -d "/sys/class/udc/$udc" ]
[ -d /sys/kernel/config/usb_gadget ]
mkdir "$root"
trap 'stop' EXIT
trap 'exit 1' HUP INT TERM
mkdir "$root/strings/0x409" "$root/configs/c.1"
mkdir "$root/configs/c.1/strings/0x409" "$root/functions/ncm.usb0"
printf '0x%s\n' "$2" >"$root/idVendor"
printf '0x%s\n' "$3" >"$root/idProduct"
printf '0xef\n' >"$root/bDeviceClass"
printf '0x02\n' >"$root/bDeviceSubClass"
printf '0x01\n' >"$root/bDeviceProtocol"
printf '500\n' >"$root/configs/c.1/MaxPower"
printf '%s\n' "$4" >"$root/strings/0x409/serialnumber"
printf 'Tor PICO\n' >"$root/strings/0x409/product"
printf 'CDC-NCM\n' >"$root/configs/c.1/strings/0x409/configuration"
printf 'torncm%%d\n' >"$root/functions/ncm.usb0/ifname"
printf '%s\n' "$5" >"$root/functions/ncm.usb0/dev_addr"
printf '%s\n' "$6" >"$root/functions/ncm.usb0/host_addr"
ln -s "$root/functions/ncm.usb0" "$root/configs/c.1/ncm.usb0"
printf '%s\n' "$udc" >"$root/UDC"
interface=$(cat "$root/functions/ncm.usb0/ifname")
case "$interface" in torncm[0-9]*) ;; *) exit 1 ;; esac
printf '0\n' >"/proc/sys/net/ipv6/conf/$interface/accept_ra"
printf '0\n' >"/proc/sys/net/ipv6/conf/$interface/autoconf"
ip link set "$interface" up
# This isolated USB point-to-point link reserves the device's fixed address.
ip -6 addr replace "$address" dev "$interface" nodad
trap - EXIT HUP INT TERM
printf '%s\n' "$interface"
