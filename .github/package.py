"""Run from the project root. Publish only the exact ZIP produced by the validated job."""
import base64
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import time
from urllib.request import urlopen
import xml.etree.ElementTree as ET
import zipfile

name = "SentinelRewind"
repo = f"MarshalTitan/{name}"
props = ET.parse(name + ".csproj").getroot()
version = props.findtext("PropertyGroup/Version")
if not re.fullmatch(r"\d+\.\d+\.\d+\.\d+", version):
    raise ValueError("Invalid four-part version")
tag = "v" + version
installer = Path("bin/Release") / name / "latest.zip"
pins = json.loads(Path("sentinelcore-packages.json").read_text())


def fetch(url):
    for attempt in range(6):
        try:
            with urlopen(url, timeout=60) as response:
                return response.read()
        except OSError:
            if attempt == 5:
                raise
            time.sleep(5)


def packages(prepare):
    folder = Path(".packages")
    folder.mkdir(exist_ok=True)
    libraries = {}
    for p in pins["packages"]:
        path = folder / p["file"]
        if prepare:
            path.write_bytes(fetch(p["url"]))
        if hashlib.sha256(path.read_bytes()).hexdigest() != p["sha256"]:
            raise ValueError("Core package digest mismatch")
        with zipfile.ZipFile(path) as z:
            entry, = [i for i in z.namelist() if i.startswith("lib/") and i.endswith("/" + p["assembly"])]
            libraries[p["assembly"]] = z.read(entry)
    if set(libraries) != {"SentinelCore.dll", "SentinelCore.UI.dll"}:
        raise ValueError("Unexpected Core libraries")
    return libraries


def validate(libraries):
    with zipfile.ZipFile(installer) as z:
        files = set(libraries) | {name + ext for ext in (".json", ".dll", ".deps.json")} | {"assets/icon.png"}
        if sorted(files) != sorted(z.namelist()) or z.testzip() is not None:
            raise ValueError(z.namelist())
        for dll, expected in libraries.items():
            if z.read(dll) != expected:
                raise ValueError("Embedded " + dll + " differs from public package")
        if not z.read(name + ".dll").startswith(b"MZ") or z.read("assets/icon.png") != Path("assets/icon.png").read_bytes():
            raise ValueError("Invalid plugin or icon")
        info = json.loads(z.read(name + ".json"))
        if (info["AssemblyVersion"], info["DalamudApiLevel"], info["InternalName"]) != (version, 15, name):
            raise ValueError("Wrong release identity")
        print(name, version, hashlib.sha256(installer.read_bytes()).hexdigest())
        return info


def publish(info):
    if os.environ["GITHUB_REPOSITORY"] != repo or os.environ["GITHUB_REF"] != "refs/heads/main":
        raise ValueError("Distribution is restricted to the owning repository")
    path = Path(os.environ["RUNNER_TEMP"]) / (name + ".zip")
    path.write_bytes(installer.read_bytes())
    # No edit or clobber path. A version collision fails closed.
    subprocess.run(["gh", "release", "create", tag, str(path), "--repo", repo,
                    "--target", os.environ["GITHUB_SHA"], "--title", info["Name"] + " " + version,
                    "--notes", "Dependencies offers the Puni.sh repository only when MappingTheRealm is missing. Installed copies show settings and enable or update guidance. Paused recordings retain the last scan." if version == "0.5.0.1" else Path("docs/releases/"+version+".md").read_text(encoding="utf-8") if Path("docs/releases/"+version+".md").is_file() else info["Description"]], check=True)
    url = f"https://github.com/{repo}/releases/download/{tag}/{name}.zip"
    if fetch(url) != installer.read_bytes():
        raise ValueError("Public asset changed")
    manifest = Path("repo.json")
    if manifest.exists():
        return
    info.update(TestingAssemblyVersion=version, TestingDalamudApiLevel=15, SupportsProfiles=True,
                DownloadLinkInstall=url, DownloadLinkUpdate=url, DownloadLinkTesting=url,
                LastUpdate=int(time.time()))
    manifest.write_bytes((json.dumps([info], indent=2) + "\n").encode())
    data = dict(message=f"Bootstrap validated {name} {version} [skip ci]", branch="main",
                content=base64.b64encode(manifest.read_bytes()).decode())
    subprocess.run(["gh", "api", "--method", "PUT", f"repos/{repo}/contents/repo.json", "--input", "-"],
                   input=json.dumps(data).encode(), check=True)


if __name__ == "__main__":
    mode, = sys.argv[1:]
    libs = packages(mode in ("prepare", "publish"))
    if mode == "check":
        validate(libs)
        if "GITHUB_OUTPUT" in os.environ:
            with open(os.environ["GITHUB_OUTPUT"], "a") as output:
                print("version=" + version, file=output)
    elif mode == "publish":
        publish(validate(libs))
    elif mode != "prepare":
        raise ValueError(mode)
