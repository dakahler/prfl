#!/usr/bin/env python3
"""Collects the licences of the .NET libraries that prfl includes.

Usage: make-notices.py     (after "dotnet restore")

Run this again after adding or updating a NuGet package. It reads the package list of the app, and takes the texts
from the packages. Some packages only name their licence. For those it downloads the text from the package's source
code on GitHub, at the version the package was built from. The licences of .NET and samply are added when publishing.
"""
import json
import pathlib
import re
import urllib.error
import urllib.request
import xml.etree.ElementTree as ElementTree

ROOT = pathlib.Path(__file__).resolve().parent.parent
ASSETS = ROOT / "src/Prfl.App/obj/project.assets.json"
OUTPUT = ROOT / "third-party/THIRD-PARTY-NOTICES.txt"
TEXT_FILE = re.compile(r"^(licen[sc]e|third-?party-?notices|notice)(\.(txt|md))?$", re.IGNORECASE)
REPOSITORY_FILES = ["licence.md", "LICENSE", "LICENSE.md", "LICENSE.txt", "license.md", "COPYING"]
REPOSITORY_NOTICES = ["NOTICE.md", "NOTICE", "THIRD-PARTY-NOTICES.txt", "ThirdPartyNotices.txt"]


def clean(data):
    text = data.decode("utf-8-sig", "replace")
    return "\n".join(line.rstrip() for line in text.splitlines()).strip("\n")


def download(url, cache={}):
    if url not in cache:
        try:
            request = urllib.request.Request(url, headers={"User-Agent": "licence-notices-script"})
            cache[url] = clean(urllib.request.urlopen(request, timeout=60).read())
        except urllib.error.HTTPError as error:
            if error.code != 404:
                raise
            cache[url] = None
    return cache[url]


def from_repository(repository):
    match = re.match(r"https://github\.com/([^/]+/[^/]+?)(\.git)?/?$", repository.get("url", ""))
    if not match or not repository.get("commit"):
        return []
    base = f"https://raw.githubusercontent.com/{match[1]}/{repository.get('commit')}/"
    licence = next(filter(None, (download(base + name) for name in REPOSITORY_FILES)), None)
    notice = next(filter(None, (download(base + name) for name in REPOSITORY_NOTICES)), None)
    return [text for text in (licence, notice) if text] if licence else []


def main():
    assets = json.loads(ASSETS.read_text(encoding="utf-8"))
    folders = [pathlib.Path(folder) for folder in assets["packageFolders"]]
    texts, lines = {}, []
    for title, library in sorted(assets["libraries"].items(), key=lambda item: item[0].lower()):
        if library["type"] != "package":
            continue
        folder = next(f / library["path"] for f in folders if (f / library["path"]).exists())
        metadata = ElementTree.parse(next(folder.glob("*.nuspec"))).getroot()[0]
        fields = {element.tag.split("}")[1]: element for element in metadata}
        name = title.replace("/", " ")
        found = [clean(path.read_bytes()) for path in sorted(folder.iterdir()) if TEXT_FILE.match(path.name)]
        found = found or from_repository(fields["repository"].attrib if "repository" in fields else {})
        if not found:
            raise SystemExit(f"Couldn't find the licence of {name}")
        for text in found:
            texts.setdefault(text, []).append(name)
        licence = fields["license"].text if "license" in fields and fields["license"].get("type") == "expression" else "see below"
        owner = fields["copyright"].text if "copyright" in fields else fields["authors"].text
        lines.append(f"{name}: {licence}. {owner.strip()}\n")

    rule = "=" * 80
    with open(OUTPUT, "w", encoding="utf-8", newline="\n") as out:
        out.write("prfl includes the libraries below. Their licences and notices follow the list.\n\n")
        out.writelines(lines)
        for text, names in texts.items():
            out.write(f"\n{rule}\n{', '.join(names)}\n{rule}\n\n{text}\n")
    print(f"{len(lines)} libraries, {len(texts)} different texts")


if __name__ == "__main__":
    main()
