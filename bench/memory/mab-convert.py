"""Turns the LongMemEval (S*) part of MemoryAgentBench into one JSON file that MemoryBench reads.

MemoryAgentBench (https://huggingface.co/datasets/ai-hyz/MemoryAgentBench, MIT licence) joins many LongMemEval chat
histories into 5 long ones, about 1.55 million characters each (about 520,000 Claude Haiku tokens), with 60
questions on each. The rows are in the Accurate_Retrieval split, with metadata source "longmemeval_s*".

Usage (needs pyarrow, run with -I because the data is downloaded):
    python -I mab-convert.py <Accurate_Retrieval-00000-of-00001.parquet> <out.json>

The context is stored as the text of a Python list that alternates "Chat Time: <date>" and the turns of that session.
It is read with ast.literal_eval, which only accepts literals and never runs code. Each question comes as
"Current Date: <date>,\n\n Now Answer the Question: <question>". The date is kept apart, so MemoryBench words it the
same way as in the LongMemEval runs.
"""

import ast
import json
import sys

import pyarrow.parquet as pq

QUESTION_MARK = "Now Answer the Question:"


def sessions_of(context):
    items = ast.literal_eval(context)
    sessions = []
    for i in range(0, len(items), 2):
        header, turns = items[i], items[i + 1]
        if not isinstance(header, str) or not header.startswith("Chat Time:") or not isinstance(turns, list):
            raise ValueError(f"unexpected item at {i}: {str(header)[:60]!r}")
        sessions.append({
            "date": header[len("Chat Time:"):].strip(),
            "turns": [{"role": t["role"], "content": t["content"] or ""} for t in turns],
        })
    return sessions


def main(source, target):
    rows = pq.read_table(source).to_pylist()
    contexts = []
    for index, row in enumerate(rows):
        meta = row["metadata"] or {}
        if meta.get("source") != "longmemeval_s*":
            continue
        questions = []
        for q, answers, qid, qtype, qdate in zip(
                row["questions"], row["answers"], meta["question_ids"], meta["question_types"], meta["question_dates"]):
            text = q.split(QUESTION_MARK, 1)[1].strip() if QUESTION_MARK in q else q.strip()
            questions.append({
                "id": qid, "type": qtype, "question": text, "date": qdate,
                "answer": " / ".join(str(a) for a in answers),
            })
        contexts.append({"id": f"mab-{index}", "sessions": sessions_of(row["context"]), "questions": questions})

    with open(target, "w", encoding="utf-8") as out:
        json.dump(contexts, out, ensure_ascii=False)
    for c in contexts:
        turns = sum(len(s["turns"]) for s in c["sessions"])
        print(f'{c["id"]}: {len(c["sessions"])} sessions, {turns} turns, {len(c["questions"])} questions')


if __name__ == "__main__":
    main(sys.argv[1], sys.argv[2])
