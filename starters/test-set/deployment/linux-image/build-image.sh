#!/bin/sh
set -eu
payload=$1
artifact=$2
: "${HT_STATION_BASE_IMAGE:?Set HT_STATION_BASE_IMAGE to the prepared, bootable Linux x64 qcow2 base}"
: "${HT_STATION_BASE_SHA256:?Pin the base image with HT_STATION_BASE_SHA256}"
actual=$(sha256sum < "$HT_STATION_BASE_IMAGE")
[ "${actual%% *}" = "$HT_STATION_BASE_SHA256" ] || { echo 'Base image digest mismatch.' >&2; exit 1; }
firstboot=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)/first-boot.sh
name=$(basename -- "$payload")
qemu-img info --output=json "$HT_STATION_BASE_IMAGE" | jq -e '.format == "qcow2" and (has("backing-filename") | not)' > /dev/null
qemu-img convert -f qcow2 -O qcow2 "$HT_STATION_BASE_IMAGE" "$artifact"
set --
if [ "$name" != payload ]; then set -- --move "/opt/hardwaretest-payload/$name:/opt/hardwaretest-payload/payload"; fi
virt-customize --no-network -a "$artifact" --mkdir /opt/hardwaretest-payload \
  --copy-in "$payload:/opt/hardwaretest-payload" "$@" --firstboot "$firstboot"
