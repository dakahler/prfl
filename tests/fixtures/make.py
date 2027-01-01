#!/usr/bin/env python3
"""Turns a recording into a fixture for the tests: ./make.py <recording.prfl> <name>

The repository is public, so this replaces the home folder in paths, and refuses if your user name is anywhere else.
The files are stored with Git LFS.
"""
import getpass
import gzip
import pathlib
import re
import sys

source, name = pathlib.Path(sys.argv[1]), sys.argv[2]
folder = pathlib.Path(__file__).resolve().parent
results = {}
for extension in (".prfl", ".syms.json"):
    data = source.with_suffix(extension).read_bytes()
    if data[:2] == b"\x1f\x8b":
        data = gzip.decompress(data)
    data = re.sub(rb'(/Users/|/home/|[A-Za-z]:\\\\Users\\\\)[^/"\\]+', rb"\1someone", data)
    if getpass.getuser().encode().lower() in data.lower():
        sys.exit(f"{extension} still has your user name in it.")
    results[folder / (name + extension)] = data
for path, data in results.items():
    path.write_bytes(data)
    print(f"{path.name}: {len(data) / 1024:.0f} KB")
