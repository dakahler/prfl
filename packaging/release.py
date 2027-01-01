#!/usr/bin/env python3
"""Builds prfl for people to install, and releases it on GitHub. See packaging/README.md for the setup.

  packaging/release.py build [mac|windows]   Makes the files in the artifacts folder. Uploads nothing.
  packaging/release.py publish [--draft]     Tests, builds and releases both. With --draft, only you can see the release.

Needs a Mac, because only a Mac can sign the Mac app. "build windows" works anywhere.
"""
import argparse
import os
import pathlib
import plistlib
import re
import shutil
import subprocess
import sys
import zipfile
from xml.sax.saxutils import escape

ROOT = pathlib.Path(__file__).resolve().parents[1]
MAC = ROOT / "packaging" / "mac"
ARTIFACTS = ROOT / "artifacts"
APP = ROOT / "src" / "Prfl.App"
MAC_RUNTIMES = {"arm64": "osx-arm64", "x64": "osx-x64"}
NOTARY_PROFILE = os.environ.get("NOTARY_PROFILE") or "prfl"


def fail(message):
    sys.exit(f"error: {message}")


def run(*command, hint="", quiet=False):
    """Runs a command and stops the script if it fails. If quiet, returns what it printed instead of showing it."""
    command = [str(part) for part in command]
    if not quiet:
        print("+", *command, flush=True)
    result = subprocess.run(command, cwd=ROOT, text=True, capture_output=quiet)
    if result.returncode:
        fail(f"{' '.join(command[:3])} failed (exit code {result.returncode}). {(result.stderr or '').strip()} {hint}".strip())
    return result.stdout.strip() if quiet else None


def signing_identity():
    if chosen := os.environ.get("MAC_SIGNING_IDENTITY"):
        return chosen
    found = dict(re.findall(r'([0-9A-F]{40}) "(Developer ID Application: [^"]+)"', run("security", "find-identity", "-v", "-p", "codesigning", quiet=True)))
    if not found:
        fail('the keychain has no "Developer ID Application" certificate. See packaging/README.md.')
    if len(found) > 1:
        fail("the keychain has several certificates. Set MAC_SIGNING_IDENTITY to one of these:\n" + "\n".join(f"  {h}  {name}" for h, name in found.items()))
    return next(iter(found))


def publish_app(runtime, output, *options):
    run("dotnet", "publish", APP, "-c", "Release", "-r", runtime, "--self-contained", "-o", output, "-p:DebugType=none", *options)
    for path in output.rglob("*"):
        if path.suffix == ".pdb":
            path.unlink()  # Debug information of libraries, which is large.
        # GitHub's computers all have the same home folder, and samply was built on one too.
        elif "GITHUB_ACTIONS" not in os.environ and path.is_file() and str(pathlib.Path.home()).encode() in path.read_bytes():
            fail(f"{path.name} contains the path of your home folder.")


def build_mac(version, work, notarize):
    identity = signing_identity()
    made = []
    for name, runtime in MAC_RUNTIMES.items():
        files, disk = work / runtime, work / f"{runtime}-disk"
        publish_app(runtime, files, "-p:PublishSingleFile=true", f"-p:SamplySigningIdentity={identity}")
        app = disk / "prfl.app"
        programs, resources = app / "Contents" / "MacOS", app / "Contents" / "Resources"
        shutil.copytree(files, programs)
        # Only programs may be in MacOS. macOS can't check the signature of anything else there.
        shutil.move(programs / "licenses", resources / "licenses")
        (resources / "licenses" / "samply").mkdir()
        for file in [f for f in (programs / "samply").iterdir() if f.name != "samply"]:
            shutil.move(file, resources / "licenses" / "samply" / file.name)
        shutil.copy(MAC / "icon.icns", resources)
        owner = next(line for line in (ROOT / "LICENSE").read_text().splitlines() if line.startswith("Copyright"))
        info = (MAC / "Info.plist").read_text().replace("{version}", version).replace("{copyright}", escape(owner))
        plistlib.loads(info.encode())
        (app / "Contents" / "Info.plist").write_text(info)

        # From the inside out, because signing the app also covers what is inside it.
        sign = ("codesign", "--force", "--timestamp", "--options", "runtime", "--sign", identity)
        run("xattr", "-cr", app)
        for library in sorted(programs.glob("*.dylib")):
            run(*sign, library)
        run(*sign, "--entitlements", APP / "samply.entitlements", programs / "samply" / "samply")
        run(*sign, "--entitlements", MAC / "app.entitlements", app)
        run("codesign", "--verify", "--deep", "--strict", app)

        (disk / "Applications").symlink_to("/Applications")
        image = ARTIFACTS / f"prfl-{version}-mac-{name}.dmg"
        run("hdiutil", "create", "-quiet", "-volname", "prfl", "-srcfolder", disk, "-format", "UDZO", image)
        run("codesign", "--force", "--timestamp", "--sign", identity, image)
        if notarize:
            run("xcrun", "notarytool", "submit", image, "--keychain-profile", NOTARY_PROFILE, "--wait")
            # Lets it open without an internet connection. Fails if Apple didn't accept the app.
            run("xcrun", "stapler", "staple", image)
        made.append(image)
    return made


def build_windows(version, work):
    files = work / "win-x64"
    publish_app("win-x64", files)
    archive = ARTIFACTS / f"prfl-{version}-windows-x64.zip"
    with zipfile.ZipFile(archive, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as target:
        for path in sorted(files.rglob("*")):
            target.write(path, pathlib.Path("prfl") / path.relative_to(files))
    return [archive]


def check_ready(tag):
    """Finds what would stop a release before spending minutes on building it. Returns the commit to release."""
    if run("git", "status", "--porcelain", quiet=True):
        fail("there are uncommitted changes. Commit them first, so that the release matches the code.")
    commit = run("git", "rev-parse", "HEAD", quiet=True)
    run("git", "fetch", "--quiet", "--tags", "origin", quiet=True)
    if not run("git", "branch", "--remotes", "--contains", commit, quiet=True):
        fail("this commit isn't on GitHub yet. Push it first.")
    if not shutil.which("gh"):
        fail("this needs GitHub's command line tool. Run: brew install gh && gh auth login")
    run("gh", "auth", "status", quiet=True, hint="Run: gh auth login")
    releases = run("gh", "release", "list", "--limit", "1000", "--json", "tagName,isDraft", "--jq", '.[] | "\\(.tagName) \\(.isDraft)"', quiet=True)
    if f"{tag} true" in releases.splitlines():
        fail(f"{tag} already exists as a draft. Publish it on GitHub, or delete it with: gh release delete {tag}")
    if f"{tag} false" in releases.splitlines() or run("git", "tag", "--list", tag, quiet=True):
        fail(f"{tag} already exists. Raise the number in VERSION.")
    signing_identity()
    run("xcrun", "notarytool", "history", "--keychain-profile", NOTARY_PROFILE, quiet=True, hint="See packaging/README.md for saving your login.")
    return commit


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    actions = parser.add_subparsers(dest="action", required=True)
    actions.add_parser("build").add_argument("platform", nargs="?", choices=("mac", "windows"))
    actions.add_parser("publish").add_argument("--draft", action="store_true")
    options = parser.parse_args()
    if sys.platform != "darwin" and (options.action, getattr(options, "platform", None)) != ("build", "windows"):
        fail("this needs a Mac, because only a Mac can sign the Mac app.")
    version = (ROOT / "VERSION").read_text().strip()
    if not re.fullmatch(r"\d+\.\d+\.\d+", version):
        fail(f"VERSION has to look like 1.2.3, but is {version!r}.")

    publishing = options.action == "publish"
    platform = None if publishing else options.platform
    tag = f"v{version}"
    if publishing:
        commit = check_ready(tag)
        run("dotnet", "run", "--project", ROOT / "tests" / "Prfl.Tests")

    # Start empty, so that nothing from an earlier build can end up in a release.
    shutil.rmtree(ARTIFACTS, ignore_errors=True)
    work = ARTIFACTS / "work"
    work.mkdir(parents=True)
    files = []
    if platform != "windows":
        files += build_mac(version, work, notarize=publishing)
    if platform != "mac":
        files += build_windows(version, work)
    shutil.rmtree(work)
    print("\nMade:", *(f"  {path.relative_to(ROOT)}" for path in files), sep="\n")

    if publishing:
        # A draft until everything is uploaded, so that nobody sees half a release.
        run("gh", "release", "create", tag, *files, "--draft", "--target", commit, "--title", f"prfl {version}", "--generate-notes",
            "--notes-file", ROOT / "packaging" / "release-notes.md")
        if options.draft:
            print(f"\n{tag} is a draft. Check it on GitHub, then choose Publish release there.")
        else:
            run("gh", "release", "edit", tag, "--draft=false")
            print(f"\nReleased {tag}.")
    elif platform != "windows":
        print("The Mac app isn't notarized, so macOS won't open it on other computers. Publishing does that.")


if __name__ == "__main__":
    main()
