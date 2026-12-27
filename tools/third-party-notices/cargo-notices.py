import json
import pathlib
import re
import subprocess
import sys

PERMITTED = {"MIT", "Apache-2.0", "BSD-2-Clause", "Unlicense", "Unicode-3.0", "Zlib", "MPL-2.0"}
LICENCE_FILE = re.compile(r"(licen[cs]e|copying|notice|copyright|unlicense)", re.IGNORECASE)


class Refused(Exception):
    pass


def permitted(expression):
    alternatives = re.split(r"\s+OR\s+|/", re.sub(r"[()]", " ", expression))
    return any(all(part.strip() in PERMITTED for part in re.split(r"\s+AND\s+", choice)) for choice in alternatives)


def shipped(metadata):
    nodes = {node["id"]: node for node in metadata["resolve"]["nodes"]}
    packages = {package["id"]: package for package in metadata["packages"]}
    root = metadata["resolve"]["root"]
    found, waiting = set(), [root]
    while waiting:
        package = waiting.pop()
        if package in found:
            continue
        found.add(package)
        waiting += [edge["pkg"] for edge in nodes[package]["deps"] if any(kind["kind"] is None for kind in edge["dep_kinds"])]
    return sorted((packages[package] for package in found - {root}), key=lambda package: (package["name"], package["version"]))


def texts(package):
    folder = pathlib.Path(package["manifest_path"]).parent
    files = []
    for entry in sorted(folder.iterdir()):
        if LICENCE_FILE.match(entry.name):
            files += sorted(entry.iterdir()) if entry.is_dir() else [entry]
    return [(file.name, file.read_text(encoding="utf-8").strip()) for file in files]


def notices(metadata):
    lines = ["# Third-party notices of zigbee-radio", "",
             "The program `zigbee-radio` contains these Rust packages, unmodified. The source code of each is at the address given.", ""]
    for package in shipped(metadata):
        name, version, licence = package["name"], package["version"], package["license"]
        if not licence or not permitted(licence):
            raise Refused(f"{name} {version} is under '{licence}', which is not permitted here")
        found = texts(package)
        if not found:
            raise Refused(f"{name} {version} carries no licence text")
        lines += [f"## {name} {version}", "", f"Licence: {licence}", "", f"Source: https://crates.io/crates/{name}/{version}", ""]
        for title, text in found:
            lines += [f"### {title}", "", "```text", text, "```", ""]
    return "\n".join(lines)


if __name__ == "__main__":
    manifest, target, output = sys.argv[1:]
    described = subprocess.run(
        ["cargo", "metadata", "--manifest-path", manifest, "--format-version", "1", "--locked", "--filter-platform", target],
        check=True, capture_output=True, text=True).stdout
    try:
        pathlib.Path(output).write_text(notices(json.loads(described)), encoding="utf-8")
    except Refused as refusal:
        sys.exit(str(refusal))
