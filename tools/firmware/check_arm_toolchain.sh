#!/usr/bin/env bash
# Refuse to build release-relevant firmware images with an unexpected ARM GCC.
#
# The same commit produced different C1/C2/BH binaries after the hosted runner
# moved from Ubuntu 24.04 (GCC 13.2.1, package 15:13.2.rel1-2) to Ubuntu 26.04
# (GCC 14.2.1). Changing the compiler changes the firmware that was validated:
# update EXPECTED only together with a new bench validation.
set -euo pipefail

EXPECTED="13.2.1 20231009"
actual="$(arm-none-eabi-gcc -dumpfullversion) $(arm-none-eabi-gcc --version | head -n1 | grep -oE '[0-9]{8}' | head -n1)"
if [ "$actual" != "$EXPECTED" ]; then
  echo "error: arm-none-eabi-gcc '$actual', expected '$EXPECTED'" >&2
  exit 1
fi
echo "arm-none-eabi-gcc $actual"
