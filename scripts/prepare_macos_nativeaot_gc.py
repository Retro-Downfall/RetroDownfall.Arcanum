#!/usr/bin/env python3
"""Repair authenticated .NET 11 Darwin archive-member identities in private build staging."""
import argparse
import hashlib
import os
from pathlib import Path
import sys
import tempfile

ARCHIVE_SIZE = 7_379_304
TIMESTAMP_LAST_DIGIT = 9
AUDITED_ARCHIVES = {
    "11.0.0": (
        "c570ce37acd42e93d9eca3ec724470abf9e27d96a4d7215f9f0afad3e22db14f",
        "6cecb3c68eb4f98c1cbee073cbf7346e0e7b8033b2100e2f61b5690af13813fa",
        b"1793326188  ",
        (2_951_688,),
    ),
    "11.0.1": (
        "4617760876fcf2a549529005a83d4aea95605f1ad30643c81cc0b90af52b80fe",
        "2cad49968251348e57d76283a66189d411c5a82c0f88f5165a4cc7e1db9a5654",
        b"1795085928  ",
        (2_946_176, 2_951_688),
    ),
}


def prepare(source, output, package_version):
    audited = AUDITED_ARCHIVES.get(package_version)
    if audited is None:
        raise ValueError("the portable GC archive version is not audited")
    input_sha256, output_sha256, duplicate_timestamp, timestamp_offsets = audited
    if source.resolve() == output.resolve():
        raise ValueError("input and private staging output must be different files")
    with source.open("rb") as stream:
        data = stream.read(ARCHIVE_SIZE + 1)
    if len(data) != ARCHIVE_SIZE or hashlib.sha256(data).hexdigest() != input_sha256:
        raise ValueError("GC archive bytes do not match the audited input SHA-256")

    # The second member of each affected name needs a distinct nonzero Darwin timestamp.
    # No archive index, member offset, object payload, code, symbol or DWARF byte changes.
    prepared = bytearray(data)
    for offset in timestamp_offsets:
        if data[offset:offset + len(duplicate_timestamp)] != duplicate_timestamp:
            raise ValueError("an audited duplicate member timestamp is absent")
        prepared[offset + TIMESTAMP_LAST_DIGIT] = ord("9")
    if hashlib.sha256(prepared).hexdigest() != output_sha256:
        raise ValueError("prepared archive does not match the audited output SHA-256")

    temporary = None
    try:
        with tempfile.NamedTemporaryFile(dir=output.parent, prefix="." + output.name + ".", delete=False) as stream:
            temporary = Path(stream.name)
            stream.write(prepared)
        os.replace(temporary, output)
        temporary = None
    finally:
        if temporary is not None:
            temporary.unlink(missing_ok=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--package-version", required=True)
    parser.add_argument("--input", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    try:
        prepare(args.input, args.output, args.package_version)
        return 0
    except (OSError, ValueError) as error:
        print("Native AOT GC staging refused: " + str(error), file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
