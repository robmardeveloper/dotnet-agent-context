# Memory measurement plan (LongMemEval)

This plan is written before the runs it describes. The predictions are left as they were written, so the results
can be compared with them.

## Why this measurement

billion-context was measured on long conversation benchmarks, LongMemEval among them. The first measurement of
this library (docs/measurement-plan.md) used coding tasks, where the history is mostly tool results. The two are not
comparable. This one uses the same kind of test as billion-context: a long chat history and one question about
something said in it.

For it, the library gained an option, `CompressOldMessages`. Blocks of old user and assistant messages (about
16,000 characters each) are replaced with one short message that says how many messages it stands for and shows the
start of the first and the last. The full text goes to the store, where `context_search` and `context_restore`
already reach it. No model is called to summarize: the summary is cut from the text, so it costs nothing and is the
same on every request.

## The dataset

LongMemEval, the cleaned version: `longmemeval_s_cleaned.json`, 277 MB, MIT licence, from
huggingface.co/datasets/xiaowu0162/longmemeval-cleaned. It is kept outside the repository. Only the ids of the
chosen questions are committed (`bench/memory/questions.txt`).

Each question comes with a history of about 50 chat sessions, about 115,000 tokens (figures from the LongMemEval
paper, checked with `MemoryBench estimate` after the download). The 500 questions are of six types: facts the user
said, facts the assistant said, the user's preferences, facts spread over several sessions, facts that changed over
time (the latest one counts), and dates and time spans. 30 of them ask about something never said, and the right
answer is to say so.

## What runs

- **50 questions**, picked by `MemoryBench select` with seed `dotnet-agent-context`: each type in the same share as
  in the whole dataset, and inside each type by a hash of the seed and the id, so nobody picks them by hand.
- **Three variants**, the same as before:
  - `none`: the whole history in one call, about 115,000 tokens. The ceiling: the model sees everything.
  - `truncate`: the newest messages that fit in 20,000 tokens, in one call. The plain baseline.
  - `context`: this library with `CompressOldMessages`, a 20,000 token limit, the last 10 messages kept whole, and
    up to 8 rounds of `context_search` and `context_restore`. Its instructions add two sentences telling the model
    the old messages are compressed and how to search them, as anyone using the library would.
- **Model:** Claude Haiku 5.5, extended thinking off, answers of at most 1,024 tokens. One run per question and
  variant.
- **Grading:** the same model, temperature 0, with one prompt per question type that follows the official
  LongMemEval grader (`src/evaluation/evaluate_qa.py`) in our own words. The official grader uses GPT-4o, so the
  scores compare our three variants with each other, not with published LongMemEval scores or billion-context's.
- **Recorded per question and variant:** correct or not, tokens (input, cache reads and writes, output), largest
  request, searches, restores, cost.

## Cost, worked out before running

Prices of Claude Haiku 5.5 per million tokens: input $0.10, cache read $0.01, cache write $0.125, output $0.50.

| Variant | Calls per question | Input per question | Cost for 50 |
|---|---|---|---|
| none | 1 | about 115,000 tokens | about $0.58 |
| truncate | 1 | about 20,000 tokens | about $0.10 |
| context | 1 to 9 | 15,000 on the first call, then mostly cache reads plus what the tools return | about $0.15 to $0.40 |
| grading | 150 | about 600 tokens | about $0.01 |
| **Total** | | | **about $0.85 to $1.10** |

The run is capped at **$1.50**: the program stops starting new questions when it gets there. It answers question
by question with every variant in turn, so if it stops early, all variants still have the same questions.

## Predictions

- `none` gets the most right, around 50%. Haiku is a small model and a 115,000 token history is hard for any model.
- `truncate` gets around 20%. It sees only the newest sixth of the history. Its hits come from questions whose
  answer is recent and from the questions where the right answer is "I do not know".
- `context` sits between them, 35% to 50%, at a third of the cost of `none` or less.
- `context` does worst on questions about dates and spread facts. A search returns lines without their session
  date, so the model has to restore whole blocks to see when something was said.

## What would count as success

- `context` beats `truncate` by at least 15 points, and
- `context` costs at most half of what `none` costs.

## What would count as failure, and what it would mean

- `context` no better than `truncate`: the model does not search, or the keyword search does not find what it
  needs. The compression would then lose information like truncation does, only more slowly.
- `context` as good as `none` and cheaper: better than predicted. With 50 questions, a difference of less than
  about 10 points between two variants is within chance, so the conclusion would be "as good", not "better".

## Limits, written down now

- 50 questions out of 500, one run each. Enough to see big differences, not small ones.
- The grader is the same model that answers.
- The keyword search is simple: it finds words, not meanings. billion-context and most memory systems use
  embeddings. This measures what the library does today.
