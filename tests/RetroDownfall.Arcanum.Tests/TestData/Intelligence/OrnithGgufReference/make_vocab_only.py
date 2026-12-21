#!/usr/bin/env python3
"""Make the synthetic fixture's vocabulary-only GGUF from the installed source blob."""
import hashlib
from pathlib import Path
import sys

if len(sys.argv) != 3:
    raise SystemExit("usage: make_vocab_only.py MODEL_BLOB OUTPUT_GGUF")

with Path(sys.argv[1]).open("rb") as source:
    prefix = bytearray(source.read(10_942_968))
if len(prefix) != 10_942_968 or prefix[:4] != b"GGUF":
    raise SystemExit("Unexpected GGUF metadata prefix")
prefix[8:16] = bytes(8)
if hashlib.sha256(prefix).hexdigest() != "e03fef543dec024541479ba468948b0236bc37d650fb82554675790baafac0b4":
    raise SystemExit("GGUF metadata does not match the fixture's authenticated vocabulary")
with Path(sys.argv[2]).open("xb") as output:
    output.write(prefix)
