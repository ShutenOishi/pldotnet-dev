"""Check the layout of a CI extension ZIP before extracting it into PG19."""
import argparse
import json
from pathlib import Path
import stat
import zipfile

root = Path(__file__).resolve().parents[1]


def check(archive, windows):
    native = {"bin/nethost.dll", "lib/pldotnet.dll"} if windows else {"lib/pldotnet.so"}
    headers = {"share/doc/pldotnet/LICENSE", "share/doc/pldotnet/NOTICE"}
    extension = {"share/extension/pldotnet.control"}
    extension.update("share/extension/" + p.name for p in root.glob("pldotnet--*.sql"))
    fixed = native | headers | extension
    required = fixed.copy()
    engines = ("lib/pldotnet-managed/net10.0/", "lib/pldotnet-managed/net11.0/")
    for prefix in engines:
        required.update(prefix + f for f in (
            "PlDotNET.dll", "PlDotNET.Handlers.dll", "PlDotNET.Common.dll",
            "PlDotNET.runtimeconfig.json", "PlDotNET.deps.json",
            "Microsoft.CodeAnalysis.CSharp.dll", "Npgsql.dll",
            "Microsoft.EntityFrameworkCore.dll", "Npgsql.EntityFrameworkCore.PostgreSQL.dll",
            "Templates/UserFunction.tcs", "Templates/UserHandler.tcs", "Templates/UserTHandler.tcs"))

    seen = set()
    for entry in archive.infolist():
        path = entry.filename.rstrip("/")
        parts = path.split("/")
        if (any(p in ("", ".", "..") for p in parts) or "\\" in path or ":" in path
                or stat.S_ISLNK(entry.external_attr >> 16) or path.casefold() in seen):
            raise ValueError(f"Invalid or duplicate archive path {path!r}")
        seen.add(path.casefold())
        if entry.is_dir():
            continue
        if path not in fixed and not path.startswith(engines):
            raise ValueError(f"Unexpected package file {path}")
        if ("assemblies" in path.casefold().split("/") or
                parts[-1].casefold() in ("efbench.dll", "csharptest.dll")):
            raise ValueError(f"Package includes a function or test assembly at {path}")
        if entry.file_size:
            required.discard(path)
    if required:
        raise ValueError("Missing or empty files " + ", ".join(sorted(required)))

    for path in headers | extension:
        local = root / path.split("/")[-1]
        if archive.read(path).replace(b"\r\n", b"\n") != local.read_bytes().replace(b"\r\n", b"\n"):
            raise ValueError(f"{path} differs from the source checkout")
    for prefix in engines:
        config = json.loads(archive.read(prefix + "PlDotNET.runtimeconfig.json"))["runtimeOptions"]
        if config["tfm"] != prefix.split("/")[-2] or config["rollForward"] != "LatestPatch":
            raise ValueError(f"Wrong runtime configuration in {prefix}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("package", type=Path)
    parser.add_argument("platform", choices=["windows", "linux"])
    args = parser.parse_args()
    with zipfile.ZipFile(args.package) as archive:
        check(archive, args.platform == "windows")
    print(f"PASS {args.package.name} layout, extension scripts, notices and both managed targets")
