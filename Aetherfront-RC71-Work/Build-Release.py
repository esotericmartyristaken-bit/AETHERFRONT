"""RC71: exact RC70 server, with an updater-only client policy change."""
import argparse
from pathlib import Path
import runpy

h = runpy.run_path(str(Path(__file__).resolve().parents[1] / "Aetherfront-RC50-Work/Build-Release.py"))
digest, pack, unpack, read, write = (h[n] for n in ("digest", "pack", "unpack", "read_json", "write_json"))
old, new = "kesas-rc70", "kesas-rc71"
prefix = "GameData/LunaMultiplayer/"
p = argparse.ArgumentParser(description=__doc__)
for name in ("baseline", "client", "engine", "output"):
    p.add_argument("--" + name, required=True, type=Path)
a = p.parse_args()
raw = a.baseline.read_bytes()
assert digest(raw) == "0abd860d61206e3c080768281c71075e247e0fbc36d05836924a93b37e6c04be"
native = unpack(raw)
release = read(native.pop("RELEASE.json"))
assert release["version"] == old and set(native) == {r["path"] for r in release["files"]}
assert all(digest(native[r["path"]]) == r["sha256"] for r in release["files"])
assert "AccountReset.json" not in native and "ServerPayload/Plugins/ApfNameRelease/ApfNameRelease.dll" in native

client = unpack(native["ClientTemplate.zip"])
initial = dict(client)
settings_path = prefix + "Data/APFClient.json"
catalog_path = prefix + "Launcher/install-catalog.json"
manifest_path = "KESAS/PATCH-MANIFEST.json"
assert read(client[manifest_path])["version"] == old
settings, catalog, config, media = (read(data) for data in (
    client[settings_path], client[catalog_path], native["APFPack-template.json"], native["MediaReferences.json"]))
assert settings["clientVersion"] == catalog["version"] == media["applicationVersion"] == old
settings["clientVersion"] = catalog["version"] = media["applicationVersion"] = new
for profile in (config, catalog["full"], catalog["potato"]):
    assert profile["packVersion"] == profile["requiredClientVersion"] == old
    profile["packVersion"] = profile["requiredClientVersion"] = new
client_path = prefix + "Plugins/LmpClient.dll"
engine_path = prefix + "Plugins/KesasInstall.dll"
assert digest(client[client_path]) == "ef3bc845f27579b331772d816c0977eb357edfe011b318bc499ddb7785d7b9e3"
assert digest(client[engine_path]) == "c539bf70544db6038bd668cbe27028b80079599c64671c671a96fa8c5a159794"
client[client_path], client[engine_path] = a.client.read_bytes(), a.engine.read_bytes()
client[settings_path], client[catalog_path] = write(settings), write(catalog)
client[manifest_path] = write({"version": new, "files": [
    {"path": k, "bytes": len(v), "sha256": digest(v)} for k, v in sorted(client.items()) if k != manifest_path]})
assert set(client) == set(initial)
assert {k for k in client if client[k] != initial[k]} == {settings_path, catalog_path, manifest_path, client_path, engine_path}
native["ClientTemplate.zip"] = pack(client)
native["APFPack-template.json"], native["MediaReferences.json"] = write(config), write(media)
native["RELEASE.json"] = write({"version": new, "files": [
    {"path": k, "sha256": digest(v)} for k, v in sorted(native.items())]})
assembled = pack(native)
with a.output.open("xb") as output:
    output.write(assembled)
print(write({"version": new, "bytes": len(assembled), "sha256": digest(assembled), "engineSha256": digest(client[engine_path])}).decode(), end="")
