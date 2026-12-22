"""Compare two benchmark artifacts from the same OS, PG and .NET version."""
import argparse
import json
from pathlib import Path


def compare(before, after):
    for key in ("os", "postgres", "runtime"):
        if before["environment"][key] != after["environment"][key]:
            raise ValueError(f"Cannot compare different {key} values")

    def revision(data):
        return (data["environment"]["sha"] or "local")[:7]

    yield f"### Benchmark comparison from `{revision(before)}` to `{revision(after)}`"
    yield ""
    yield "Changes use median elapsed time. Negative percentages mean less time. Check the SQL controls for runner drift."
    yield ""
    yield "| Workload | Variant | Before ms | After ms | Change | Before B/op | After B/op |"
    yield "|---|---|---:|---:|---:|---:|---:|"
    for name, variants in before["medians"].items():
        for kind, old in variants.items():
            new = after["medians"][name][kind]
            if old["operations"] != new["operations"]:
                raise ValueError(f"Different operation counts for {name} / {kind}")
            change = f"{new['ms'] / old['ms'] - 1:+.1%}" if old["ms"] else "-"
            sizes = ["-" if row["bytes_op"] is None else f"{row['bytes_op']:.4f}" for row in (old, new)]
            yield (f"| {name} | {kind} | {old['ms']:.3f} | {new['ms']:.3f} | "
                   f"{change} | {sizes[0]} | {sizes[1]} |")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("before", type=Path)
    parser.add_argument("after", type=Path)
    args = parser.parse_args()
    for line in compare(json.loads(args.before.read_bytes()), json.loads(args.after.read_bytes())):
        print(line)
