"""A5: the published set as one release zip + a lock file, so a fresh clone (or the Mac) gets the assets without the
machine that built them (doc/design/ASSET/README.md §7).

- `release`: the files ONE catalogue version names (its sha256 table) + that `catalogue-<N>.json` + a `catalogue.json`
  pointer to it, zipped as `build/release/mmorpg-assets-c<N>.zip`; writes `assets.lock.json` (git-tracked) with the zip's
  name, bytes and sha256 and the catalogue it carries. The URL is filled when the zip is uploaded (a GitHub Release on
  the user's go; S3 later), never guessed.
- `fetch`: downloads the lock's URL (or takes a local zip), checks the zip's sha256, then every file against the
  catalogue's own sha256 table, and unpacks into the published folder. Files already there with the right bytes are
  kept; a file there with OTHER bytes is refused (published names are immutable).
Standard library only (Windows, Linux, macOS).
"""
import hashlib
import io
import json
import os
import urllib.request
import zipfile

LOCK_SCHEMA = 1


def sha256(data):
    return hashlib.sha256(data).hexdigest()


def _catalogue_file(out, version):
    if version is None:
        with open(os.path.join(out, "catalogue.json"), encoding="utf-8") as f:
            return json.load(f)["catalogue"]
    return f"catalogue-{version}.json"


def make_release(out, dest_dir, lock_path, version=None, url=None):
    """Zips catalogue `version` (default: the pointer's) and its files; writes the lock. Returns the lock dict."""
    cat_name = _catalogue_file(out, version)
    with open(os.path.join(out, cat_name), "rb") as f:
        cat_bytes = f.read()
    cat = json.loads(cat_bytes)
    names = sorted(cat["sha256"])
    os.makedirs(dest_dir, exist_ok=True)
    zip_name = f"mmorpg-assets-c{cat['version']}.zip"
    zip_path = os.path.join(dest_dir, zip_name)
    pointer = json.dumps({"schema": cat["schema"], "version": cat["version"], "catalogue": cat_name}).encode()
    with zipfile.ZipFile(zip_path, "w", zipfile.ZIP_DEFLATED, compresslevel=6) as z:
        for name in names:
            with open(os.path.join(out, name), "rb") as f:
                data = f.read()
            if sha256(data) != cat["sha256"][name]:
                raise RuntimeError(f"{name}: bytes differ from catalogue {cat['version']}'s sha256")
            z.writestr(zipfile.ZipInfo(name, (2026, 1, 1, 0, 0, 0)), data)  # fixed timestamps: reproducible zip
        z.writestr(zipfile.ZipInfo(cat_name, (2026, 1, 1, 0, 0, 0)), cat_bytes)
        z.writestr(zipfile.ZipInfo("catalogue.json", (2026, 1, 1, 0, 0, 0)), pointer)
    with open(zip_path, "rb") as f:
        zdata = f.read()
    lock = {"schema": LOCK_SCHEMA, "catalogue_version": cat["version"], "format_revision": cat["format_revision"],
            "catalogue": cat_name, "files": len(names) + 2, "zip": zip_name, "bytes": len(zdata),
            "sha256": sha256(zdata), "url": url}
    with open(lock_path, "w", encoding="utf-8", newline="\n") as f:
        json.dump(lock, f, indent=1)
        f.write("\n")
    return lock


def fetch(out, lock_path, zip_path=None, opener=urllib.request.urlopen):
    """Downloads (or reads `zip_path`), verifies, unpacks. Returns (written, kept)."""
    with open(lock_path, encoding="utf-8") as f:
        lock = json.load(f)
    if lock.get("schema") != LOCK_SCHEMA:
        raise RuntimeError(f"{lock_path}: lock schema {lock.get('schema')} is not {LOCK_SCHEMA}")
    if zip_path:
        with open(zip_path, "rb") as f:
            data = f.read()
    else:
        if not lock.get("url"):
            raise RuntimeError(f"{lock_path}: no url yet (the release is not uploaded): pass --zip <file>")
        with opener(lock["url"]) as r:
            data = r.read()
    if sha256(data) != lock["sha256"]:
        raise RuntimeError(f"{lock['zip']}: sha256 mismatch against {lock_path}")
    os.makedirs(out, exist_ok=True)
    written = kept = 0
    with zipfile.ZipFile(io.BytesIO(data)) as z:
        cat = json.loads(z.read(lock["catalogue"]))
        expected = dict(cat["sha256"])
        for info in z.infolist():
            name = info.filename
            if "/" in name or "\\" in name or name.startswith("."):
                raise RuntimeError(f"{name}: not a flat published name")
            body = z.read(info)
            if name in expected and sha256(body) != expected[name]:
                raise RuntimeError(f"{name}: bytes differ from the catalogue's sha256")
            if name not in expected and name not in (lock["catalogue"], "catalogue.json"):
                raise RuntimeError(f"{name}: not named by catalogue {cat['version']}")
            path = os.path.join(out, name)
            if os.path.exists(path):
                with open(path, "rb") as f:
                    have = f.read()
                if have == body:
                    kept += 1
                    continue
                if name != "catalogue.json":  # the pointer is the one mutable name
                    raise RuntimeError(f"{name}: already present with other bytes (published names are immutable)")
            with open(path, "wb") as f:
                f.write(body)
            written += 1
    return written, kept
