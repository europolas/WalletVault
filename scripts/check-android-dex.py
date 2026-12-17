#!/usr/bin/env python3
"""Verify WalletVault class linkage in the APK that will be distributed."""
import argparse
import re
import struct
from pathlib import Path
from zipfile import ZipFile


PACKAGE = b"Llt/walletvault/phone/"
REQUIRED = {
    PACKAGE + b"MainActivity;",
    PACKAGE + b"UsbMailbox;",
    PACKAGE + b"SafExchangeFolder;",
}


def linkage(dex):
    # Indexed DEX sections: string identifiers, type identifiers and class
    # definitions. Identifiers are local to each DEX. Resolve them before
    # combining the results across the APK.
    if len(dex) < 112 or not re.fullmatch(rb"dex\n0[0-9]{2}\0", dex[:8]):
        raise ValueError("Invalid DEX header")

    def section(header, width):
        size, offset = struct.unpack_from("<II", dex, header)
        if size and (offset < 112 or offset + size * width > len(dex)):
            raise ValueError("Invalid DEX section bounds")
        return (struct.unpack_from("<I", dex, offset + i * width)[0] for i in range(size))

    def descriptor(offset):
        # A DEX string starts with the ULEB128 length and ends with a NUL.
        for index in range(offset, min(offset + 5, len(dex))):
            if dex[index] < 128:
                start = index + 1
                return dex[start:dex.index(0, start)].lstrip(b"[")
        raise ValueError("Invalid DEX string length")

    strings = list(section(56, 4))
    types = [descriptor(strings[i]) for i in section(64, 4)]
    return set(types), {types[i] for i in section(96, 32)}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("apk", type=Path)
    args = parser.parse_args()
    references, definitions = set(), set()
    with ZipFile(args.apk) as archive:
        entries = [info for info in archive.infolist()
                   if re.fullmatch(r"classes(?:[2-9]|[1-9][0-9]+)?\.dex", info.filename)]
        if not entries or len(entries) != len({entry.filename for entry in entries}):
            raise SystemExit("APK contains missing or duplicate DEX files.")
        for entry in entries:
            if entry.file_size > 64 * 1024 * 1024:
                raise SystemExit(f"APK contains an oversized DEX entry: {entry.filename}")
            refs, defs = linkage(archive.read(entry))
            if definitions & defs:
                raise SystemExit("APK contains duplicate class definitions across DEX files.")
            references.update(refs)
            definitions.update(defs)
    missing = {ref for ref in references - definitions if ref.startswith(PACKAGE)}
    missing.update(REQUIRED - definitions)
    if missing:
        names = "\n".join(ref.decode("ascii", "backslashreplace") for ref in sorted(missing))
        raise SystemExit(f"APK is missing {len(missing)} WalletVault class definitions:\n{names}")
    own_classes = sum(ref.startswith(PACKAGE) for ref in definitions)
    print(f"DEX linkage OK: {len(entries)} DEX, {own_classes} WalletVault classes")


if __name__ == "__main__":
    main()
