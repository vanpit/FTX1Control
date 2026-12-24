"""Run replay A/B on one fixture family per invocation. Requires Python 3.9+ and NumPy."""
import argparse
import os
from pathlib import Path
import subprocess
from collections import defaultdict
import numpy as np


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("dll", type=Path)
    parser.add_argument("directory", type=Path)
    parser.add_argument("family", choices=["reference", "stress", "radio", "air"])
    parser.add_argument("--logs", type=Path, required=True)
    args = parser.parse_args()
    args.logs.mkdir(exist_ok=True, parents=True)
    air = args.family == "air"
    files = sorted(args.directory.glob("*-7100000-500000-1.cs16" if air else args.family + "-*.cs16"))
    if not files:
        parser.error("No matching IQ fixtures")
    groups = defaultdict(list)
    for path in files:
        params = ["lsb", "7100000", "500000"] if air else [
            path.stem.split("-")[-1], "14200000", "500000",
            "14305036.35" if args.family == "radio" else "14200036.35"]
        log = args.logs / (path.stem + ".log")
        with log.open("w") as stream:
            subprocess.run(["dotnet", args.dll, "--hce-iq", path, *params],
                           env=dict(os.environ, HCE_RF_AB="1", HCE_TRACE="1"),
                           check=True, stdout=stream)
        with log.open() as stream:
            for line in stream:
                if line.startswith("ab,"):
                    _, variant, *values = line.strip().split(",")
                    groups[variant].append(values)
    if not groups or any(len(rows) != len(files) for rows in groups.values()):
        raise RuntimeError("Missing A/B results")
    failed = False
    for name, rows in groups.items():
        total, locked, hold, episodes, tracks, seen, windows, fits, near, wins = np.array(
            [row[:10] for row in rows], dtype=int).sum(axis=0)
        latency, errors = ([float(x) for row in rows for x in row[i].split(";") if x]
                           for i in [-2, -1])
        quantiles = np.round(np.percentile(errors, [50, 90, 95, 100]), 2) if errors else "-"
        print(name, f"episodes={episodes} tracks={tracks}/{seen} locked={locked} hold={hold}",
              f"coverage={(locked+hold)/max(1,total):.2%} holdShare={hold/max(1,locked+hold):.2%}",
              f"firstMedian={np.median(latency) if latency else '-'} errors={quantiles}",
              f"windows={windows} grids={fits} near={near} wins={wins}")
        if name == "stationary" and errors and max(errors) > 20:
            failed = True
    if failed:
        raise SystemExit("Stationary RF exceeded the 20 Hz reference limit")


if __name__ == "__main__":
    main()
