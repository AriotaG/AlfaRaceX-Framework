#!/usr/bin/env bash
# Fetch the STM32CubeF0 revision that AlfaRaceX firmware images are verified against.
#
# The vendor tree is pinned: an unpinned HEAD changed the USB device middleware
# signatures (USBD_LL_Transmit/PrepareReceive) and broke the C1/C2/BH builds of an
# unchanged commit. Moving the pin changes vendor code inside the firmware images
# and requires a new hardware validation; update the expected values together.
#
# Usage: tools/firmware/fetch_stm32cubef0.sh <destination-directory>
set -euo pipefail

CUBE_URL="https://github.com/STMicroelectronics/STM32CubeF0.git"
# HEAD of STM32CubeF0 on 2026-09-28, the state used by the last green CI of RC5/PR #14.
CUBE_COMMIT="bba36fd0d1829e30bce5ced3dfc763db703409d2"
# Submodules the firmware compiles; the values are the gitlinks recorded by CUBE_COMMIT.
USB_PATH="Middlewares/ST/STM32_USB_Device_Library"
USB_COMMIT="e5a58ee2260204bfed632c7c56da0fdb41514a51"
HAL_PATH="Drivers/STM32F0xx_HAL_Driver"
CMSIS_PATH="Drivers/CMSIS/Device/ST/STM32F0xx"

dest="${1:?usage: $0 <destination-directory>}"
if [ -e "$dest" ] && [ -n "$(ls -A "$dest" 2>/dev/null)" ]; then
  echo "error: destination '$dest' exists and is not empty" >&2
  exit 2
fi

git init -q "$dest"
git -C "$dest" remote add origin "$CUBE_URL"
git -C "$dest" fetch -q --depth 1 origin "$CUBE_COMMIT"
git -C "$dest" checkout -q --detach FETCH_HEAD
git -C "$dest" submodule update -q --init --recursive -- "$USB_PATH" "$HAL_PATH" "$CMSIS_PATH"

actual_commit="$(git -C "$dest" rev-parse HEAD)"
actual_usb="$(git -C "$dest/$USB_PATH" rev-parse HEAD)"
if [ "$actual_commit" != "$CUBE_COMMIT" ] || [ "$actual_usb" != "$USB_COMMIT" ]; then
  echo "error: STM32CubeF0 pin mismatch (tree $actual_commit, USB $actual_usb)" >&2
  exit 1
fi

echo "STM32CubeF0 $CUBE_COMMIT"
for path in "$USB_PATH" "$HAL_PATH" "$CMSIS_PATH"; do
  echo "  $path $(git -C "$dest/$path" rev-parse HEAD)"
done
