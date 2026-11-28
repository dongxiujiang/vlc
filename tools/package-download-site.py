"""Package the two existing local releases for the download server (Python 3.9+)."""
import argparse
import hashlib
import os
from pathlib import Path
import tarfile
import tempfile
import zipfile


ROOT = Path(__file__).resolve().parents[1]
SITE_FILES = ("compose.yaml", "container.conf", "host-nginx.conf.example",
              "README.md", "site/index.html", "site/style.css", "site/vaultmedia.png")


def sha256(path):
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def package(output):
    android = ROOT / "artifacts/android/VaultMedia.apk"
    windows = ROOT / "artifacts/windows"
    for path in (android, windows / "VaultMedia.exe", windows / "libvlc/win-x64/libvlc.dll"):
        if not path.is_file():
            raise FileNotFoundError(path)
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=output.parent) as temp:
        work = Path(temp)
        archive = work / "VaultMedia-Windows-x64.zip"
        with zipfile.ZipFile(archive, "w", zipfile.ZIP_DEFLATED) as bundle:
            for path in sorted(windows.rglob("*")):
                if path.is_file():
                    bundle.write(path, path.relative_to(windows).as_posix())
            for path in (ROOT / "THIRD_PARTY_NOTICES.md", *sorted((ROOT / "licenses").glob("*.txt"))):
                bundle.write(path, path.relative_to(ROOT).as_posix())
        sums = work / "SHA256SUMS.txt"
        sums.write_bytes("".join(f"{sha256(path)}  {path.name}\n" for path in (android, archive)).encode("ascii"))
        packed = work / "site.tar.gz"
        with tarfile.open(packed, "w:gz", compresslevel=1, format=tarfile.GNU_FORMAT) as site:
            for src, dest in [
                *((ROOT / "deploy" / name, name) for name in SITE_FILES),
                *((path, "downloads/" + path.name) for path in (android, archive, sums)),
            ]:
                # Match Linux static-file permissions even when packaged on Windows.
                info = site.gettarinfo(str(src), "vaultmedia-downloads/" + dest)
                info.mode = 0o644
                with src.open("rb") as stream:
                    site.addfile(info, stream)
        os.replace(packed, output)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path, help="destination .tar.gz outside the source tree")
    target = parser.parse_args().output.resolve()
    if ROOT in target.parents or target == ROOT or not target.name.endswith(".tar.gz"):
        parser.error("choose a .tar.gz file outside the project")
    package(target)
    print(target)
