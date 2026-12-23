"""Check an extension ZIP against the checkout and the target install layout."""
import argparse
import json
import os
from pathlib import Path
import stat
import subprocess
import zipfile

root = Path(__file__).resolve().parents[1]


def layout(pg_config):
    if not pg_config:
        return "lib", "share", "share/doc"
    # Distribution PGXS builds can split these across versioned subtrees.
    paths = [Path(subprocess.check_output([pg_config, flag], text=True).strip())
             for flag in ("--pkglibdir", "--sharedir", "--docdir")]
    common = os.path.commonpath(paths)
    return tuple(p.relative_to(common).as_posix() for p in paths)


def check(archive, windows, pg_config=None):
    lib, share, doc = layout(pg_config)
    native = {"bin/nethost.dll", "lib/pldotnet.dll"} if windows else {f"{lib}/pldotnet.so"}
    sources = {f"{doc}/pldotnet/{name}": root / name for name in ("LICENSE", "NOTICE", "check-install.sql")}
    for source in [root / "pldotnet.control", *root.glob("pldotnet--*.sql")]:
        sources[f"{share}/extension/{source.name}"] = source
    fixed = native | sources.keys()
    required = fixed.copy()
    engines = tuple(f"{lib}/pldotnet-managed/net{major}.0/" for major in (10, 11))
    for prefix in engines:
        required.update(prefix + f for f in (
            "PlDotNET.dll", "PlDotNET.Handlers.dll", "PlDotNET.Common.dll",
            "PlDotNET.runtimeconfig.json", "PlDotNET.deps.json",
            "Microsoft.CodeAnalysis.CSharp.dll", "Microsoft.CodeAnalysis.dll", "Npgsql.dll",
            "Microsoft.EntityFrameworkCore.dll", "Microsoft.EntityFrameworkCore.Relational.dll",
            "Npgsql.EntityFrameworkCore.PostgreSQL.dll"))
        for template in (root / "dotnet_src/Templates").glob("*.tcs"):
            sources[prefix + "Templates/" + template.name] = template
    required.update(sources)

    seen, present = set(), set()
    for entry in archive.infolist():
        path = entry.filename.removesuffix("/")
        parts = path.split("/")
        if (any(p in ("", ".", "..") or (windows and p.endswith((" ", "."))) for p in parts)
                or "\\" in path or ":" in path or stat.S_ISLNK(entry.external_attr >> 16)
                or path.casefold() in seen):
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
            present.add(path)
    missing = required - present
    if missing:
        raise ValueError("Missing or empty files " + ", ".join(sorted(missing)))

    for path, local in sources.items():
        if archive.read(path).replace(b"\r\n", b"\n") != local.read_bytes().replace(b"\r\n", b"\n"):
            raise ValueError(f"{path} differs from the source checkout")
    rid = "win-x64" if windows else "linux-x64"
    for prefix in engines:
        tfm = prefix.split("/")[-2]
        version = tfm.removeprefix("net")
        config = json.loads(archive.read(prefix + "PlDotNET.runtimeconfig.json"))["runtimeOptions"]
        if (config["tfm"] != tfm or config["rollForward"] != "LatestPatch"
                or config["framework"]["name"] != "Microsoft.NETCore.App"
                or not config["framework"]["version"].startswith(version + ".")):
            raise ValueError(f"Wrong runtime configuration in {prefix}")
        deps = json.loads(archive.read(prefix + "PlDotNET.deps.json"))
        target = f".NETCoreApp,Version=v{version}/{rid}"
        if deps["runtimeTarget"]["name"] != target or target not in deps["targets"]:
            raise ValueError(f"Expected dependency target {target} in {prefix}")
        for dependency in deps["targets"][target].values():
            for asset in dependency.get("runtime", {}):
                path = prefix + asset.split("/")[-1]
                if path not in present:
                    raise ValueError(f"Missing or empty runtime dependency {path}")
    damaged = archive.testzip()
    if damaged:
        raise ValueError(f"ZIP integrity check failed for {damaged}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("package", type=Path)
    parser.add_argument("platform", choices=["windows", "linux"])
    parser.add_argument("--pg-config", type=Path, help="Linux PGXS layout relative to the common install prefix")
    args = parser.parse_args()
    if args.pg_config and args.platform != "linux":
        parser.error("--pg-config applies to Linux PGXS builds only")
    with zipfile.ZipFile(args.package) as archive:
        check(archive, args.platform == "windows", args.pg_config)
    print(f"PASS {args.package.name} layout, sources, notices, runtime dependencies and ZIP integrity")
