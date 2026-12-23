#!/usr/bin/env python3
"""Read-only inspection of a 128 KiB module backup (.bin) on the owner's PC.

Prints the full-image SHA-256 (for golden-references.json), the vector table,
whether the updater would accept the file as a restore source, and the
application-region hashes used for role identification.

It never writes, uploads or modifies anything. Keep dumps outside the repository.
Usage: python3 tools/firmware/inspect_backup.py C1.bin [C2.bin BH.bin ...]
"""
import hashlib
import struct
import sys

FLASH_START = 0x08000000
FLASH_SIZE = 128 * 1024
RAM_START, RAM_END = 0x20000000, 0x20004000  # linker scripts: RAM 16K
APP_LENGTH = {"C1": 0x18000, "C2": 0xF000, "BH": 0xF000}  # same limits as the updater
PAGES = {"log 0x0801E000": 0x1E000, "visibility 0x0801E800": 0x1E800,
         "stats 0x0801F000": 0x1F000, "settings 0x0801F800": 0x1F800}


def inspect(path: str) -> int:
    with open(path, "rb") as f:
        data = f.read()
    print(f"== {path}")
    print(f"size            {len(data)} byte" + ("" if len(data) == FLASH_SIZE else "  !! expected 131072"))
    print(f"imageSha256     {hashlib.sha256(data).hexdigest()}")
    if len(data) < 8:
        return 1
    sp, reset = struct.unpack_from("<II", data, 0)
    sp_ok = RAM_START < sp <= RAM_END and sp % 4 == 0
    reset_ok = reset & 1 == 1 and FLASH_START + 8 <= reset < FLASH_START + FLASH_SIZE
    print(f"initial SP      0x{sp:08X}  {'ok' if sp_ok else 'OUT OF RAM'}")
    print(f"reset vector    0x{reset:08X}  {'ok' if reset_ok else 'NOT A THUMB ADDRESS IN FLASH'}")
    print(f"restore source  {'accepted' if sp_ok and reset_ok and len(data) == FLASH_SIZE else 'REFUSED'}")
    for role, length in APP_LENGTH.items():
        if len(data) >= length:
            print(f"app sha256 {role}   {hashlib.sha256(data[:length]).hexdigest()}  (0x08000000-0x{FLASH_START + length - 1:08X})")
    for name, off in PAGES.items():
        if len(data) >= off + 2048:
            page = data[off:off + 2048]
            state = "erased" if page == b"\xff" * 2048 else "programmed"
            print(f"page {name:<22} {state}")
    return 0 if sp_ok and reset_ok and len(data) == FLASH_SIZE else 1


if __name__ == "__main__":
    if len(sys.argv) < 2:
        print(__doc__)
        sys.exit(2)
    sys.exit(max(inspect(p) for p in sys.argv[1:]))
