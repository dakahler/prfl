#!/usr/bin/env python3
"""Collects the licences of the libraries built into samply, for including with a bundled copy.

Usage: make-notices.py path/to/samply/Cargo.lock THIRD-PARTY-NOTICES.txt

Run this again after changing the samply version. It lists every library in Cargo.lock, including some that are only
used on other platforms or for building. Needs Python 3.11 or later. Downloads from crates.io, and checks each file
against Cargo.lock.
"""
import concurrent.futures
import hashlib
import io
import re
import sys
import tarfile
import tomllib
import urllib.request

LICENCE_FILE = re.compile(r"^(licen[sc]e|copying|copyright|notice|unlicense)", re.IGNORECASE)


def fetch(package):
    name, version = package["name"], package["version"]
    url = f"https://static.crates.io/crates/{name}/{name}-{version}.crate"
    request = urllib.request.Request(url, headers={"User-Agent": "licence-notices-script"})
    data = urllib.request.urlopen(request, timeout=60).read()
    if hashlib.sha256(data).hexdigest() != package["checksum"]:
        raise SystemExit(f"{name} {version} doesn't match its checksum")
    texts, manifest = [], {}
    with tarfile.open(fileobj=io.BytesIO(data), mode="r:gz") as archive:
        for member in archive:
            path = member.name.split("/")[1:]
            if not member.isfile() or not path:
                continue
            if path == ["Cargo.toml"]:
                manifest = tomllib.loads(archive.extractfile(member).read().decode("utf-8"))["package"]
            elif LICENCE_FILE.match(path[-1]) and not path[-1].endswith((".rs", ".toml", ".json")):
                text = archive.extractfile(member).read().decode("utf-8", "replace")
                texts.append("\n".join(line.rstrip() for line in text.splitlines()).strip("\n"))
    return {
        "title": f"{name} {version}",
        "licence": manifest.get("license") or "see the licence text",
        "authors": ", ".join(manifest.get("authors") or []),
        "url": manifest.get("repository") or f"https://crates.io/crates/{name}",
        "texts": texts,
    }


def main(lock_path, output_path):
    with open(lock_path, "rb") as file:
        packages = [p for p in tomllib.load(file)["package"] if "source" in p]
    with concurrent.futures.ThreadPoolExecutor(8) as pool:
        libraries = list(pool.map(fetch, packages))

    users = {}
    for library in libraries:
        for text in library["texts"]:
            users.setdefault(text, []).append(library["title"])

    rule = "=" * 80
    with open(output_path, "w", encoding="utf-8", newline="\n") as out:
        out.write("samply includes the libraries below, and the Rust standard library (MIT OR Apache-2.0,\n"
                  "https://github.com/rust-lang/rust). Their licence texts follow the list. Libraries marked with *\n"
                  "don't come with a licence text. See LICENSE-APACHE for the text of Apache-2.0.\n\n")
        for library in libraries:
            authors = f", by {library['authors']}" if library["authors"] else ""
            mark = "" if library["texts"] else " *"
            out.write(f"{library['title']}{mark}: {library['licence']}{authors}\n    {library['url']}\n")
        for text, titles in users.items():
            out.write(f"\n{rule}\n{', '.join(dict.fromkeys(titles))}\n{rule}\n\n{text}\n")
    missing = [f"{l['title']} ({l['licence']})" for l in libraries if not l["texts"]]
    print(f"{len(libraries)} libraries, {len(users)} different texts. Without a text: {', '.join(missing) or 'none'}")
    print("Licences:", ", ".join(sorted({l["licence"] for l in libraries})))


if __name__ == "__main__":
    main(*sys.argv[1:])
