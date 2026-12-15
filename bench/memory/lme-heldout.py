"""Builds long conversations from the LongMemEval questions that the MemoryAgentBench file does not use.

Why: recall was designed by looking at the 300 MemoryAgentBench questions. To check that its gain is not tuned to those
questions, it is measured again on questions nobody looked at. LongMemEval has 500 questions and MemoryAgentBench uses
300 of them, so 200 are left.

How, copying what MemoryAgentBench does (checked against its file): each long conversation is made only of the
sessions that hold the answers to its questions (`answer_session_ids`), each session once, in date order. The 200
questions are shuffled with a fixed seed and split into 4 conversations of 50.

The output has the same shape as the file mab-convert.py writes, so MemoryBench reads it as it is.

Usage (run with -I because the data is downloaded):
    python -I lme-heldout.py <longmemeval_s_cleaned.json> <mab-lme.json> <out.json>
"""

import json
import random
import sys

SEED = 20261215
CONVERSATIONS = 4


def main(source, used_file, target):
    with open(source, encoding="utf-8") as f:
        questions = json.load(f)
    with open(used_file, encoding="utf-8") as f:
        used = {q["id"] for c in json.load(f) for q in c["questions"]}

    left = sorted((q for q in questions if q["question_id"] not in used), key=lambda q: q["question_id"])
    random.Random(SEED).shuffle(left)
    size = -(-len(left) // CONVERSATIONS)

    contexts = []
    for n in range(CONVERSATIONS):
        group = left[n * size:(n + 1) * size]
        sessions = {}
        for q in group:
            found = dict(zip(q["haystack_session_ids"], zip(q["haystack_dates"], q["haystack_sessions"])))
            for sid in q["answer_session_ids"]:
                if sid in found and sid not in sessions:
                    date, turns = found[sid]
                    sessions[sid] = {
                        "date": date,
                        "turns": [{"role": t["role"], "content": t["content"] or ""} for t in turns],
                    }
        contexts.append({
            "id": f"heldout-{n + 1}",
            "sessions": sorted(sessions.values(), key=lambda s: s["date"]),
            "questions": [{
                "id": q["question_id"], "type": q["question_type"], "question": q["question"],
                "date": q["question_date"], "answer": str(q["answer"]),
            } for q in group],
        })

    with open(target, "w", encoding="utf-8") as out:
        json.dump(contexts, out, ensure_ascii=False)
    for c in contexts:
        chars = sum(len(t["content"]) for s in c["sessions"] for t in s["turns"])
        print(f'{c["id"]}: {len(c["sessions"])} sessions, {chars} characters, {len(c["questions"])} questions')


if __name__ == "__main__":
    main(sys.argv[1], sys.argv[2], sys.argv[3])
