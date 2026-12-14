"""Sums up a MemoryBench mab results file: right answers, cost and prompt cache, by variant, history and type.

Usage: python mab-report.py <results.jsonl>
"""

import json
import sys
from collections import defaultdict


def main(path):
    rows = [json.loads(line) for line in open(path, encoding="utf-8") if line.strip()]
    by = defaultdict(list)
    for r in rows:
        by[r["variant"]].append(r)

    print("variant  questions  right  cost$   summaries$  judge$  input tokens  cached  written  largest  over100k")
    for variant, rs in sorted(by.items()):
        print(f'{variant:8} {len(rs):9}  {sum(r["correct"] for r in rs):5}  {sum(r["costUsd"] for r in rs):6.2f}  '
              f'{sum(r.get("summaryCostUsd", 0) for r in rs):10.2f}  {sum(r["judgeCostUsd"] for r in rs):6.3f}  '
              f'{sum(r["inputTokens"] for r in rs):12,}  {sum(r["cachedInputTokens"] for r in rs) / max(1, sum(r["inputTokens"] for r in rs)):5.0%}  '
              f'{sum(r["cacheWriteTokens"] for r in rs):8,}  {max(r["largestInput"] for r in rs):7,}  '
              f'{sum(r["largestInput"] > 100_000 for r in rs):8}')

    print("\nBy history (cost $ / right answers):")
    contexts = sorted({r.get("context") for r in rows})
    for c in contexts:
        parts = []
        for variant, rs in sorted(by.items()):
            mine = [r for r in rs if r.get("context") == c]
            parts.append(f'{variant} {sum(r["costUsd"] + r["judgeCostUsd"] for r in mine):.2f} / {sum(r["correct"] for r in mine)} of {len(mine)}')
        print(f"  {c}: " + ", ".join(parts))

    print("\nBy type (right answers):")
    types = sorted({r["type"] for r in rows})
    for t in types:
        print(f"  {t:26} " + ", ".join(
            f'{v} {sum(r["correct"] for r in rs if r["type"] == t)}/{sum(1 for r in rs if r["type"] == t)}' for v, rs in sorted(by.items())))

    if {"None", "Summary"} <= by.keys():
        none = {(r.get("context"), r["id"]): r["correct"] for r in by["None"]}
        summ = {(r.get("context"), r["id"]): r["correct"] for r in by["Summary"]}
        both = none.keys() & summ.keys()
        only_s = sum(summ[k] and not none[k] for k in both)
        only_n = sum(none[k] and not summ[k] for k in both)
        print(f"\nPaired on {len(both)} questions: only summary right {only_s}, only none right {only_n}.")

    total = sum(r["costUsd"] + r["judgeCostUsd"] for r in rows)
    print(f"\nTotal ${total:.2f}")


if __name__ == "__main__":
    main(sys.argv[1])
