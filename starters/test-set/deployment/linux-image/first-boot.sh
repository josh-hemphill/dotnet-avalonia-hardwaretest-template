#!/bin/sh
set -eu
payload=/opt/hardwaretest-payload/payload
station=/opt/hardwaretest-station
state=/var/lib/hardwaretest-image
mkdir -p "$state"
"$payload/app/tooling/deploy/HardwareTest.Deploy" install "$payload" "$station"
if [ -f "$state/verify-first-boot" ]; then
  if "$station/app/tooling/deploy/HardwareTest.Deploy" smoke "$station" "$state/evidence"; then
    printf '\nHARDWARETEST_IMAGE_SMOKE_PASSED\n' > /dev/ttyS0
  else
    printf '\nHARDWARETEST_IMAGE_SMOKE_FAILED\n' > /dev/ttyS0
  fi
  systemctl poweroff
fi
