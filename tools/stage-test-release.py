import argparse
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / ".github/scripts"))
from android_release import ABIS, installers as android_installers, package_name
from release_policy import Refusal, private_test_plan


def require_build(directory, plan):
    build = json.loads((directory / "build.json").read_text(encoding="utf-8"))
    if (build["release_tag"], build["version"], build["source_commit"], build["channel"]) != (
        plan.release_tag, plan.version, plan.source_commit, plan.channel
    ):
        raise Refusal(f"{directory}: build does not match the test branch head, tag and version")


def stage_asset(source, name, release):
    asset = source / name
    if asset.is_symlink() or not asset.is_file() or asset.stat().st_size == 0:
        raise Refusal(f"{asset}: missing or empty release artifact")
    target = release / name
    shutil.copyfile(asset, target)
    with target.open("rb") as stream:
        digest = hashlib.file_digest(stream, "sha256").hexdigest()
    return {"name": name, "size": target.stat().st_size, "sha256": digest}


def write_release(plan, builds, release):
    assets = []
    windows, linux, android = builds
    version = plan.version
    for arch in ("x64", "arm64"):
        for variant, suffix in (("fdd", "-fdd"), ("scd", "")):
            name = f"AmneziaGeo-{version}-win-{arch}{suffix}.exe"
            asset = stage_asset(windows, name, release)
            assets.append(dict(asset, platform="windows", arch=arch, variant=variant))
    for arch in ("amd64", "arm64"):
        for variant in ("amneziageo", "amneziageo-gui"):
            name = f"{variant}_{version}_{arch}.deb"
            asset = stage_asset(linux, name, release)
            assets.append(dict(asset, platform="linux", arch=arch, variant=variant))
    for arch in ABIS:
        stage_asset(android, package_name(version, arch), release)
    assets.extend(android_installers(release, version))
    return {
        "version": version,
        "channel": "test",
        "tag": plan.release_tag,
        "commit": plan.source_commit,
        "description": f"AmneziaGeo {version}",
        "setup": f"AmneziaGeo-{version}-win-x64-fdd.exe",
        "installers": assets,
    }


def main():
    parser = argparse.ArgumentParser(description="Stage a complete AmneziaGeo test client release for srvapp")
    parser.add_argument("tag")
    parser.add_argument("windows", type=Path)
    parser.add_argument("linux", type=Path)
    parser.add_argument("android", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    try:
        root = Path(__file__).resolve().parents[1]
        plan = private_test_plan(root, args.tag)
        builds = (args.windows, args.linux, args.android)
        if args.output.exists() or args.output.is_symlink():
            raise Refusal("Output directory already exists")
        for build in builds:
            require_build(build, plan)
        args.output.parent.mkdir(parents=True, exist_ok=True)
        with tempfile.TemporaryDirectory(prefix="ag-client-test-", dir=args.output.parent) as temporary:
            release = Path(temporary) / "release"
            release.mkdir(mode=0o700)
            manifest = write_release(plan, builds, release)
            (release / "update.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
            release.rename(args.output)
    except (OSError, ValueError, KeyError, zipfile.BadZipFile, subprocess.CalledProcessError) as error:
        parser.exit(1, str(error) + "\n")


if __name__ == "__main__":
    main()
