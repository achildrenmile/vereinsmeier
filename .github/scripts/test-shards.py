#!/usr/bin/env python3
"""Splits the test classes into shards so that CI can run them on several runners.

  test-shards.py filter <list.txt> <shards> <index>   prints the dotnet test filter of one shard (index from 0)
  test-shards.py count  <list.txt> <shards> <index>   prints how many tests that shard has to run
  test-shards.py verify <list.txt> <shards> <results.trx> <index>   fails if the shard ran another number of tests

<list.txt> is the output of `dotnet test --no-build --list-tests`. Every class lands in exactly one shard (checked here), so a
new class needs no entry anywhere. Classes are spread by their weight (minutes, test-weights.txt; unknown classes count as
DEFAULT), the heaviest first, always into the lightest shard. The weights only balance the shards: a wrong weight makes a
shard slower, never a test missing.
"""
import re
import sys
import xml.etree.ElementTree as ET
from collections import Counter
from pathlib import Path

DEFAULT = 0.4


def classes(list_file):
    counts = Counter()
    for line in Path(list_file).read_text(encoding="utf-8").splitlines():
        if not line.startswith("    "):
            continue
        name = re.sub(r"\(.*$", "", line.strip())
        counts[name.rsplit(".", 1)[0]] += 1
    return counts


def weights():
    result = {}
    for line in (Path(__file__).parent / "test-weights.txt").read_text(encoding="utf-8").splitlines():
        if line.strip() and not line.startswith("#"):
            minutes, name = line.split()
            result[name] = float(minutes)
    return result


def assign(counts, shards):
    w = weights()
    load = [0.0] * shards
    parts = [[] for _ in range(shards)]
    for cls in sorted(counts, key=lambda c: (-w.get(c.rsplit(".", 1)[-1], DEFAULT), c)):
        i = min(range(shards), key=lambda k: (load[k], k))
        parts[i].append(cls)
        load[i] += w.get(cls.rsplit(".", 1)[-1], DEFAULT)
    # Every class in exactly one shard.
    flat = [c for p in parts for c in p]
    assert sorted(flat) == sorted(counts) and len(flat) == len(set(flat)), "classes are not distributed exactly once"
    return parts


def main():
    cmd, list_file, shards = sys.argv[1], sys.argv[2], int(sys.argv[3])
    counts = classes(list_file)
    if not counts:
        sys.exit("no tests found in the list")
    parts = assign(counts, shards)
    if cmd == "filter":
        # The trailing dot keeps "ArchiveApiTests" from matching a class that merely starts with the same letters.
        print("|".join(f"FullyQualifiedName~{c}." for c in parts[int(sys.argv[4])]))
    elif cmd == "count":
        print(sum(counts[c] for c in parts[int(sys.argv[4])]))
    elif cmd == "verify":
        want = sum(counts[c] for c in parts[int(sys.argv[5])])
        total = int(ET.parse(sys.argv[4]).getroot().find(".//{*}Counters").get("total"))
        print(f"shard {sys.argv[5]}: {total} tests run, {want} expected from {len(parts[int(sys.argv[5])])} classes")
        if total != want:
            sys.exit("the shard ran another number of tests than its classes have")
    else:
        sys.exit("unknown command")


main()
