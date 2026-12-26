#!/usr/bin/env python3
"""Put the PlayLog tables of several PCs next to each other: compare.py <PlayLog folder or .csv> ..."""
import csv, statistics as st, sys
from pathlib import Path

def numbers(rows, key): return [float(r[key]) for r in rows if r.get(key) not in (None, "")]

def describe(path):
    with open(path, newline="") as f: rows = list(csv.DictReader(f))
    client = bool(rows) and "fps" in rows[0]
    # A paused game and the seconds after joining say little.
    rows = [r for r in rows[2:] if r.get("paused", "0") == "0" and None not in r.values()]
    if not rows: return None
    speed = numbers(rows, "fps" if client else "ticks_per_second")
    minutes = len(rows) / 6
    out = [("file", path.stem), ("minutes", f"{minutes:.1f}"), ("fps, usual" if client else "ticks per second, usual", f"{st.median(speed):.1f}"),
           ("slowest hundredth, usual", f"{st.median(numbers(rows, 'low_1_percent')):.1f}"), ("over 50 ms, per minute", f"{sum(numbers(rows, 'over_50_ms')) / minutes:.1f}"),
           ("over 100 ms, per minute", f"{sum(numbers(rows, 'over_100_ms')) / minutes:.2f}"), ("longest, ms", f"{max(numbers(rows, 'worst_ms')):.0f}"),
           ("process, most MB", f"{max(numbers(rows, 'process_mb')):.0f}"), ("cleaning up memory, ms per minute", f"{sum(numbers(rows, 'gc_pause_ms')) / minutes:.0f}")]
    if not client: out.append(("worst ping, ms", f"{max(numbers(rows, 'worst_ping_ms')):.0f}"))
    return client, out

def main():
    if len(sys.argv) < 2: sys.exit(__doc__)
    files = [f for a in map(Path, sys.argv[1:]) for f in (sorted(a.glob("**/*.csv")) if a.is_dir() else [a])]
    done = [d for d in map(describe, files) if d]
    for client in (True, False):
        columns = [out for c, out in done if c == client]
        if not columns: continue
        print("\n" + ("GAME" if client else "SERVER"))
        for i, (label, _) in enumerate(columns[0]):
            print(f"{label:36}" + "".join(f"{c[i][1]:>38}" for c in columns))

main()
