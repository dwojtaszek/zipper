"""Inspect a trusted local single-file release and compare like-for-like builds."""

import argparse
import json
import os
from pathlib import Path
import xml.etree.ElementTree as ET

from published_artifact import bundle_entry, digest


def license_info(cache, library):
    name, version = library.lower().split("/")
    if (
        not name
        or not version
        or any(s in (".", "..") or "\\" in s or ":" in s for s in (name, version))
    ):
        raise ValueError(f"invalid package ID {library}")
    folder = cache / name / version
    metadata = ET.parse(folder / (name + ".nuspec"))
    tag = metadata.find(".//{*}metadata/{*}license")
    if tag is None or not (tag.text or "").strip():
        raise ValueError(f"missing license for {library}")
    if tag.get("type") == "file":
        path = (folder / tag.text).resolve()
        if not path.is_relative_to(folder.resolve()) or not path.is_file():
            raise ValueError(f"missing license file for {library}")
        return {"file": tag.text, "sha256": digest(path)}
    if tag.get("type") != "expression":
        raise ValueError(f"unknown license declaration for {library}")
    return {"expression": tag.text}


def included_runtime(config):
    options = config["runtimeOptions"]
    packs = options.get("includedFrameworks")
    if not packs or options.get("framework") or options.get("frameworks"):
        raise ValueError("unexpected external .NET runtime requirement")
    return packs


def inventory(binary, cache):
    name = binary.name.removesuffix(".exe")
    config = json.loads(bundle_entry(binary, name + ".runtimeconfig.json"))
    deps = json.loads(bundle_entry(binary, name + ".deps.json"))
    target = deps["runtimeTarget"]["name"]
    direct = {
        dependency
        for library, info in deps["libraries"].items()
        if info["type"] == "project" and library.split("/")[0] == name
        for dependency in deps["targets"][target][library].get("dependencies", {})
    }
    packages = {}
    for library, info in deps["libraries"].items():
        if info["type"] == "package":
            assets = deps["targets"][target][library]
            packages[library] = {
                "direct": library.split("/")[0] in direct,
                "license": license_info(cache, library),
                "native": sorted(assets.get("native", {})),
                "managed": sorted(assets.get("runtime", {})),
            }
    extras = {
        str(path.relative_to(binary.parent)): path.stat().st_size
        for path in binary.parent.rglob("*")
        if path.is_file() and path != binary and path.suffix != ".pdb"
    }
    return {
        "target": target,
        "runtime": included_runtime(config),
        "executable": binary.name,
        "bytes": binary.stat().st_size,
        "sha256": digest(binary),
        "additional_files": extras,
        "packages": packages,
    }


def compare(base, candidate):
    for field in ("target", "runtime", "executable"):
        if base[field] != candidate[field]:
            raise ValueError(f"incompatible {field}")
    delta = candidate["bytes"] - base["bytes"]
    before, after = base["additional_files"], candidate["additional_files"]
    changes = {
        name: after.get(name, 0) - before.get(name, 0)
        for name in before.keys() | after.keys()
    }
    return {
        "executable_delta": delta,
        "additional_deltas": changes,
        "growth_review": delta > 0 or any(size > 0 for size in changes.values()),
    }


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("binary", type=Path)
    parser.add_argument("--baseline", type=Path)
    parser.add_argument(
        "--cache",
        type=Path,
        default=os.environ.get("NUGET_PACKAGES", Path.home() / ".nuget/packages"),
    )
    args = parser.parse_args()
    record = inventory(args.binary.resolve(strict=True), args.cache)
    if args.baseline:
        record["comparison"] = compare(
            json.loads(args.baseline.read_text(encoding="utf-8")), record
        )
    print(json.dumps(record, indent=2, sort_keys=True))
