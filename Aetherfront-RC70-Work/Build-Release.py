"""RC70: add the operator-only server name release plug-in to exact RC69."""
import argparse
from pathlib import Path
import runpy

h = runpy.run_path(str(Path(__file__).resolve().parents[1] / "Aetherfront-RC50-Work/Build-Release.py"))
digest, pack, unpack, read, write = (h[n] for n in ("digest", "pack", "unpack", "read_json", "write_json"))
old, new = "kesas-rc69", "kesas-rc70"
prefix = "GameData/LunaMultiplayer/"
p = argparse.ArgumentParser(description=__doc__)
for name in ("baseline", "client", "plugin", "output"):
    p.add_argument("--" + name, required=True, type=Path)
a = p.parse_args()
raw = a.baseline.read_bytes()
assert digest(raw) == "90c71750ff5c6b3199b85d61a0eb3554ac1ed17ceb5234a7647b557078bd17b9"
native = unpack(raw)
release = read(native.pop("RELEASE.json"))
assert release["version"] == old and set(native) == {r["path"] for r in release["files"]}
assert all(digest(native[r["path"]]) == r["sha256"] for r in release["files"])
assert "AccountReset.json" not in native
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
assert digest(client[client_path]) == "3ff6a36daa14b1297402460e786f4c0846c7a433fcb28349c73b548b25e97f90"
client[client_path] = a.client.read_bytes()
assert client[client_path] != initial[client_path]
client[settings_path], client[catalog_path] = write(settings), write(catalog)
client[manifest_path] = write({"version": new, "files": [
    {"path": k, "bytes": len(v), "sha256": digest(v)} for k, v in sorted(client.items()) if k != manifest_path]})
assert set(client) == set(initial)
assert {k for k in client if client[k] != initial[k]} == {settings_path, catalog_path, manifest_path, client_path}
native["ClientTemplate.zip"] = pack(client)
native["APFPack-template.json"], native["MediaReferences.json"] = write(config), write(media)
plugin_path = "ServerPayload/Plugins/ApfNameRelease/ApfNameRelease.dll"
assert plugin_path not in native
native[plugin_path] = a.plugin.read_bytes()
native["RELEASE.json"] = write({"version": new, "files": [
    {"path": k, "sha256": digest(v)} for k, v in sorted(native.items())]})
assembled = pack(native)
with a.output.open("xb") as output:
    output.write(assembled)
print(write({"version": new, "bytes": len(assembled), "sha256": digest(assembled), "pluginSha256": digest(native[plugin_path])}).decode(), end="")
