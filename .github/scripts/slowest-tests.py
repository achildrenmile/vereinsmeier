#!/usr/bin/env python3
"""Prints the test classes with the most test time from a .trx file (class, tests, sum of durations, longest test)."""
import re
import sys
import xml.etree.ElementTree as ET
from collections import defaultdict

ns = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
rows = defaultdict(lambda: [0, 0.0, 0.0])
total = 0.0
for path in sys.argv[1:]:
    for r in ET.parse(path).getroot().iterfind(".//t:UnitTestResult", ns):
        h, m, s = r.get("duration", "0:0:0").split(":")
        sec = int(h) * 3600 + int(m) * 60 + float(s)
        cls = re.sub(r"\(.*$", "", r.get("testName", "?")).rsplit(".", 1)[0].rsplit(".", 1)[-1]
        row = rows[cls]
        row[0] += 1
        row[1] += sec
        row[2] = max(row[2], sec)
        total += sec
print(f"{sum(r[0] for r in rows.values())} tests, {total / 60:.1f} minutes of test time in {len(rows)} classes (wall time is shorter: classes run in parallel)")
for cls, (n, sec, longest) in sorted(rows.items(), key=lambda kv: -kv[1][1])[:20]:
    print(f"{sec / 60:6.1f} min  {n:4d} tests  longest {longest:6.1f} s  {cls}")
