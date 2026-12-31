"""Prints the license notices of every library inside the released programs.

Usage: python third_party_licenses.py <target>, in the repository. Needs only cargo and the downloaded sources.
"""
import json
import subprocess
import sys
from pathlib import Path

PROGRAMS = ["clockmaxxer-benchmark", "clockmaxxer-gui"]
NOTICES = ("LICENSE", "LICENCE", "COPYING", "COPYRIGHT", "NOTICE", "UNLICENSE", "FTL.TXT")
MIT = """Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated \
documentation files (the "Software"), to deal in the Software without restriction, including without limitation the \
rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit \
persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the \
Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE \
WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR \
COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR \
OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE."""


def cargo(*args):
    return subprocess.run(["cargo", *args], check=True, stdout=subprocess.PIPE, encoding="utf-8").stdout


def linked(target):
    """Name and version of what ends up in the programs, without build tools and test helpers."""
    found = set()
    for program in PROGRAMS:
        tree = cargo("tree", "--locked", "-p", program, "-e", "normal", "--target", target, "--prefix", "none", "-f", "{p}")
        found |= {(line.split()[0], line.split()[1].removeprefix("v")) for line in tree.splitlines() if line}
    return found


def notices(package):
    """The license texts a package comes with, or the standard text if it has none."""
    folder = Path(package["manifest_path"]).parent
    files = sorted(f for f in folder.rglob("*") if f.is_file() and f.name.upper().startswith(NOTICES))
    if files:
        return [f.read_text(encoding="utf-8", errors="replace").strip() for f in files]
    if "MIT" in (package["license"] or ""):
        authors = ", ".join(package["authors"]) or f"the {package['name']} authors"
        return [f"MIT License\n\nCopyright (c) {authors}\n\n{MIT}"]
    if "Apache-2.0" in (package["license"] or ""):
        return ["Licensed under the Apache License, Version 2.0. Its full text is in this file, with other libraries."]
    sys.exit(f"{package['name']} {package['version']} has no license text: {package['license']}")


def main():
    sys.stdout.reconfigure(encoding="utf-8", newline="\n")
    target = sys.argv[1]
    wanted = linked(target)
    metadata = json.loads(cargo("metadata", "--locked", "--format-version", "1", "--filter-platform", target))
    packages = [p for p in metadata["packages"] if (p["name"], p["version"]) in wanted and p["name"] not in PROGRAMS]
    packages.sort(key=lambda p: (p["name"], p["version"]))

    # Many packages share the same text, so each one is printed once, below all packages that use it.
    users = {}
    for package in packages:
        for text in notices(package):
            users.setdefault(" ".join(text.split()), (text, []))[1].append(package)

    print("Clockmaxxer includes these libraries. The source code of each one is available at the address next to it.\n")
    for p in packages:
        print(f"{p['name']} {p['version']} ({p['license']}): https://crates.io/crates/{p['name']}/{p['version']}")
    for text, used_by in users.values():
        names = dict.fromkeys(f"{p['name']} {p['version']}" for p in used_by)
        print(f"\n{'=' * 80}\n{', '.join(names)}\n{'=' * 80}\n\n{text}")


main()
