SUMMARY = "Instrumented Tor system for PICO-IMX6UL"
require tor-image-common.inc

IMAGE_INSTALL:append = " ethtool iputils tor-pico-geoip"
