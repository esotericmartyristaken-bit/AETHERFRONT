"""Assemble the staged RC69 candidate without signing or publishing it."""
import argparse
import io
from pathlib import Path, PurePosixPath
import runpy
import stat
from urllib.parse import urlsplit, urlunsplit
import zipfile

helpers = runpy.run_path(str(Path(__file__).resolve().parents[1] / "Aetherfront-RC50-Work/Build-Release.py"))
digest, pack, unpack, read, write = (helpers[n] for n in ("digest", "pack", "unpack", "read_json", "write_json"))

BASE = "kesas-rc68"
VERSION = "kesas-rc69"
PREFIX = "GameData/LunaMultiplayer/"
PACKAGE = "kesas-mechjeb2-48ec76e9"
MECHJEB = "658c30132b00f4df972b1d39ecd3e046749ebb7544a619a15620becaf5aa1c86"
OLD_MECHJEB = "4e43b0581f0416a589e8fa2edc32094b38fed622910117d53e25ff5637de2b0a"
PINNED = {
    "baseline": "72d4fbfc9a75b502c09491d590db1c9234cfcdb476842706c206a3df06bcf1b4",
    "LmpClient.dll": "3ff6a36daa14b1297402460e786f4c0846c7a433fcb28349c73b548b25e97f90",
    "AetherfrontPersonalClient.dll": "32e9a5dd789ea609e8bcea8048459a6d4acfba183a0e4e3902c98c3677ac9192",
    "server": "d91afc2967fa209c47b655828fc61e344ba3ba1b6f3cc14745049ebf4af4d11d",
    "mechjeb": MECHJEB,
    "previous_mechjeb": OLD_MECHJEB,
}


def pinned(file, key):
    data = file.read_bytes()
    assert digest(data) == PINNED[key], f"Unexpected hash for {key}"
    return data


def inventory(files, with_size=False):
    return [{"path": name, "sha256": digest(data), **({"bytes": len(data)} if with_size else {})}
            for name, data in sorted(files.items())]


def read_media(data):
    with zipfile.ZipFile(io.BytesIO(data)) as z:
        assert z.testzip() is None
        paths = {}
        seen = set()
        for entry in z.infolist():
            p = PurePosixPath(entry.filename)
            assert p.parts and p.parts[0] == "MechJeb2"
            assert entry.filename.rstrip("/") == p.as_posix() and ".." not in p.parts
            assert "\\" not in entry.filename and ":" not in entry.filename
            assert not stat.S_ISLNK(entry.external_attr >> 16)
            assert p.as_posix().casefold() not in seen
            seen.add(p.as_posix().casefold())
            if not entry.is_dir():
                paths[p.as_posix()] = z.read(entry)
        assert sum(map(len, paths.values())) < 16 * 1024 * 1024
        return paths


def bump(profile):
    assert profile["packVersion"] == profile["requiredClientVersion"] == BASE
    profile["packVersion"] = profile["requiredClientVersion"] = VERSION


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("baseline", "client", "server", "mechjeb", "previous-mechjeb", "output"):
        parser.add_argument("--" + name, type=Path, required=True)
    a = parser.parse_args()
    assert not a.output.exists() and not a.output.with_suffix(".assembly.json").exists()
    native = unpack(pinned(a.baseline, "baseline"))
    release = read(native.pop("RELEASE.json"))
    assert release["version"] == BASE
    assert sorted(release["files"], key=lambda row: row["path"]) == inventory(native)
    assert "AccountReset.json" not in native
    old_native = dict(native)
    client = unpack(native["ClientTemplate.zip"])
    old_client = dict(client)
    patch_path = "KESAS/PATCH-MANIFEST.json"
    patch = read(client.pop(patch_path))
    assert patch["version"] == BASE
    assert sorted(patch["files"], key=lambda row: row["path"]) == inventory(client, True)
    for name in ("LmpClient.dll", "AetherfrontPersonalClient.dll"):
        client[PREFIX + "Plugins/" + name] = pinned(a.client / name, name)
    native["ServerPayload/Server.dll"] = pinned(a.server, "server")

    media = pinned(a.mechjeb, "mechjeb")
    assert len(media) == 2342176
    new_files = read_media(media)
    old_files = read_media(pinned(a.previous_mechjeb, "previous_mechjeb"))
    assert set(old_files) - set(new_files) == {
        "MechJeb2/Plugins/alglib.pdb", "MechJeb2/Plugins/MechJebLib.pdb",
        "MechJeb2/Plugins/MechJebLibBindings.pdb",
    }
    assert "MechJeb2/LICENSE.md" in new_files
    assert "MechJeb2/Plugins/MechJeb2.dll" in new_files
    # Keep the existing own-package identity so the updater sees one upgrade, not an unrelated install.
    filename = f"kesas-rc69-mechjeb2-{MECHJEB}.zip"
    media_path = "MediaPayload/" + filename
    native[media_path] = media

    settings_path = PREFIX + "Data/APFClient.json"
    catalog_path = PREFIX + "Launcher/install-catalog.json"
    settings, catalog = read(client[settings_path]), read(client[catalog_path])
    assert settings["clientVersion"] == catalog["version"] == BASE
    settings["clientVersion"] = catalog["version"] = VERSION
    for profile in (catalog["full"], catalog["potato"]):
        bump(profile)
        [row] = [row for row in profile["managedPackages"] if row["id"] == PACKAGE]
        assert (row["sha256"], row["destination"], row["stripPrefix"]) == (OLD_MECHJEB, "GameData", "MechJeb2")
        url = urlsplit(row["archiveUrl"])
        assert url.scheme == "https" and url.port == 18866 and not (url.username or url.password or url.query or url.fragment)
        row.update(sha256=MECHJEB, sizeBytes=len(media), version="sha-" + MECHJEB[:16],
                   archiveUrl=urlunsplit((url.scheme, url.netloc, "/" + filename, "", "")))
    [row] = [row for row in catalog["sizes"] if row["id"] == PACKAGE]
    row["expandedBytes"] = sum(map(len, new_files.values()))
    client[settings_path], client[catalog_path] = write(settings), write(catalog)
    client[patch_path] = write({"version": VERSION, "files": inventory(client, True)})
    native["ClientTemplate.zip"] = pack(client)
    config = read(native["APFPack-template.json"])
    assert not config["managedPackages"], "MechJeb is client-only"
    bump(config)
    native["APFPack-template.json"] = write(config)
    media_refs = read(native["MediaReferences.json"])
    assert media_refs["applicationVersion"] == BASE
    media_refs["applicationVersion"] = VERSION
    native["MediaReferences.json"] = write(media_refs)
    native["RELEASE.json"] = write({"version": VERSION, "files": inventory(native)})

    client_changed = {name for name in client if client[name] != old_client[name]}
    assert client_changed == {settings_path, catalog_path, patch_path} | {
        PREFIX + "Plugins/" + name for name in ("LmpClient.dll", "AetherfrontPersonalClient.dll")
    }
    native_changed = {name for name in native if native[name] != old_native.get(name)}
    assert native_changed == {"ClientTemplate.zip", "APFPack-template.json", "MediaReferences.json",
                              "ServerPayload/Server.dll", "RELEASE.json", media_path}
    data = pack(native)
    with a.output.open("xb") as file:
        file.write(data)
    proof = {"state": "staged-unsigned-not-approved", "version": VERSION, "bytes": len(data),
             "sha256": digest(data), "inputs": PINNED, "mechjeb": "2.15.4.0",
             "clientChanged": sorted(client_changed), "archiveChanged": sorted(native_changed)}
    with a.output.with_suffix(".assembly.json").open("xb") as file:
        file.write(write(proof))
    print(write(proof).decode(), end="")


if __name__ == "__main__":
    main()
