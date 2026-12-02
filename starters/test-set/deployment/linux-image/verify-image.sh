#!/bin/sh
set -eu
artifact=$1
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
qemu-img convert -f qcow2 -O qcow2 "$artifact" "$work/boot.qcow2"
virt-customize --no-network -a "$work/boot.qcow2" --mkdir /var/lib/hardwaretest-image \
  --touch /var/lib/hardwaretest-image/verify-first-boot
timeout "${HT_STATION_BOOT_TIMEOUT:-300}" qemu-system-x86_64 -m 4096 -smp 2 -display none -nic none -no-reboot \
  -serial "file:$work/serial.log" -drive "file=$work/boot.qcow2,format=qcow2,if=virtio"
tr -d '\r' < "$work/serial.log" | grep -qxF HARDWARETEST_IMAGE_SMOKE_PASSED
