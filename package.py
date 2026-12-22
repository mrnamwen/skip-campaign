"""Build and verify one standalone LocalExile mod release."""
import argparse
from hashlib import sha256
import json
from pathlib import Path
import shutil
import subprocess
import sys
from tempfile import TemporaryDirectory
from zipfile import ZipFile, ZIP_DEFLATED

ROOT = Path(__file__).resolve().parent


def run(command):
    print("+", " ".join(str(part) for part in command))
    subprocess.run(command, check=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--server", type=Path, default=ROOT.parent / "LocalExile")
    parser.add_argument("--archives", type=Path, default=ROOT.parent / "Archives")
    parser.add_argument("--client-sdk-feed", type=Path,
                        help="folder holding the LocalExile.Client.Sdk .nupkg")
    parser.add_argument("--tag", help="reject a release tag that differs from mod.json")
    args = parser.parse_args()
    checker = args.archives.resolve() / "catalogue" / "discover.py"
    if not checker.is_file():
        parser.error("point --archives at a checkout of LocalExile/Archives")
    if not (args.server.resolve() / "src" / "GameServer.Modding" / "GameServer.Modding.csproj").is_file():
        parser.error("point --server at a LocalExile checkout")
    check = [sys.executable, str(checker), "check", "--local", str(ROOT)]
    subprocess.run(check, check=True)
    manifest = ROOT / "mod.json"
    data = json.loads(manifest.read_text(encoding="utf-8-sig"))
    mod_id, version = data["id"], data["version"]
    if args.tag is not None and args.tag != f"{mod_id}-v{version}":
        parser.error(f"expected tag {mod_id}-v{version}")

    server_projects = sorted((ROOT / "Server").glob("*.csproj"))
    if len(server_projects) != 1:
        parser.error("Server/ must hold exactly one .csproj")
    client = data.get("nativeClient") or {}
    client_assembly = client.get("assembly")
    client_projects = sorted((ROOT / "Client").glob("*.csproj")) if client_assembly else []
    if client_assembly and len(client_projects) != 1:
        parser.error("Client/ must hold exactly one .csproj for the declared client assembly")
    if client_assembly and args.client_sdk_feed is None:
        parser.error("this mod has a LECE client half: pass --client-sdk-feed")

    with TemporaryDirectory(dir=ROOT, prefix=".build-") as temp:
        temp = Path(temp)
        server_out = temp / "server"
        server_out.mkdir()
        run(["dotnet", "build", str(server_projects[0]), "-c", "Release", "-nologo", "-v:minimal",
             f"-p:LocalExileRoot={args.server.resolve()}", f"-p:ModReleaseOutput={server_out}/"])
        assembly = data.get("assembly") or f"{mod_id}.dll"
        server_dll = server_out / assembly
        if not server_dll.is_file():
            parser.error(f"expected compiled server assembly {server_dll} was not produced")

        client_out = None
        if client_assembly:
            feed = args.client_sdk_feed.resolve()
            if not feed.is_dir():
                parser.error("--client-sdk-feed must be a folder of LocalExile.Client.Sdk .nupkg files")
            client_out = temp / "client"
            client_out.mkdir()
            run(["dotnet", "build", str(client_projects[0]), "-c", "Release", "-nologo", "-v:minimal",
                 f"-p:ClientSdkFeed={feed}", f"-p:ModClientOutput={client_out}/"])
            if not (client_out / client_assembly).is_file():
                parser.error(f"expected client assembly {client_assembly} was not produced")

        stage = temp / "stage"
        stage.mkdir()
        for name in ("mod.json", "settings.json", "icon.png"):
            if (ROOT / name).is_file():
                shutil.copyfile(ROOT / name, stage / name)
        shutil.copyfile(server_dll, stage / assembly)
        if client_assembly:
            shutil.copyfile(client_out / client_assembly, stage / client_assembly)
        payload = client.get("payloadDir")
        if payload:
            shutil.copytree(ROOT / payload, stage / payload)
        elif client.get("overlays") or client.get("datPatches") or client.get("replaces"):
            parser.error("nativeClient declares client files: name their folder in payloadDir")

        output = ROOT / "out"
        output.mkdir(exist_ok=True)
        package = output / f"{mod_id}-{version}.zip"
        if package.exists():
            package.unlink()
        with ZipFile(package, "w", ZIP_DEFLATED) as archive:
            for path in sorted(stage.rglob("*")):
                if path.is_file():
                    archive.write(path, path.relative_to(stage).as_posix())
        subprocess.run([*check, "--zip", str(package)], check=True)
        notes = output / f"{mod_id}-{version}.md"
        notes.write_text(
            f"{data['name']} {version}: {data.get('description', '')}\n\n"
            f"Install it with Waypoint's Browse panel, or extract `{package.name}` into "
            f"`Mods/Binaries/{mod_id}/` of your LocalExile.\n\n"
            f"Compatible LocalExile versions: {', '.join(data.get('compatibleClientVersions', []))}.\n",
            encoding="utf-8")
        digest = sha256(package.read_bytes()).hexdigest()
        print(f"Verified {package} (SHA-256 {digest})")


if __name__ == "__main__":
    try:
        main()
    except subprocess.CalledProcessError as error:
        sys.exit(error.returncode)
