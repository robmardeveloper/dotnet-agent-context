# Plan: summaries written by the model (LongMemEval, second round)

Written before any code or run for it. The predictions and the target stay as they were written, so the results can
be compared with them.

## Where we are

The first LongMemEval run (docs/memory-plan.md) kept 21 of the 32 questions the whole history got right: 66%.
billion-context, the project this one is measured against, reports 79.2% against 83.2% for the whole history on all
500 questions, so 95% kept, at 30.5k tokens per request against 106k.

## What billion-context does that this library did not

Read from its code and its paper (github.com/ranxianglei/billion-context, v0.1.202):

1. **The model writes the summaries.** When the context grows, the model is asked to summarize ranges of old messages
   while it can still read them, with strict rules: keep exact values, names, dates and decisions word for word, keep
   what the user asked for, drop filler. A summary is about 1/8 of what it replaces. Each range is summarized once and
   never again. This library replaced each block with a stub ("N earlier messages compressed") and counted on the model
   to search. Their paper says models of this size rarely search on their own. In our run the model did not search on
   13 of 50 questions, and got 11 of them wrong.
2. **More room.** Their requests are 29% of the whole history (30.5k of 106k). Ours were 10% (16k of 166k).
3. **A better search.** BM25 ranking with stemming plus fuzzy matching, results ordered by score. Ours returns lines
   that hold the exact words, in the order they were stored. Their paper suggests search helped little on LongMemEval:
   the summaries did the work.

What they do not have: embeddings or a reranker. Those were in the arms they compared against, not in their system.

## What changes

1. **`ContextManagementOptions.MessageSummarizer`**, an `IChatClient`. When it is set, each block of old messages is
   summarized by that model, with rules in our own words that follow billion-context's: keep word for word every
   name, number, amount, date, place, decision and preference, and the dates of the chat sessions. About 1/8 of the
   original. The summary is made once per block and kept in the store, so the next requests reuse it word for word
   and the prompt cache keeps working, as before. The full text stays in the store for `context_restore`. Blocks that
   need a summary are summarized in parallel (4 at a time by default), because a long history arriving at once needs
   many. If the summarizer fails, the block gets the old stub, so the chat never breaks because of it.
2. **Search ranked by BM25**, by message, with light stemming (plural and verb endings) so "bikes" finds "bike". Each
   hit shows the id of its block, whose summary in the context carries the session dates.
3. **The same room as billion-context:** a limit of 48,000 tokens, 29% of the mean real size of our histories
   (166,500), the share they used.

## The target, written now

On the same questions, with the same model:

- `context` keeps **at least 90%** of what `none` gets right, with requests at most 30% of `none`'s size. 95% is
  billion-context's figure and the aim, but they measured with another model and their own run with a different model
  kept 88%, so 90% is the bar for "as good as billion-context" and 95% for "matches it".
- `context` costs, summaries included, **at most half** of `none`.

## The pilot (before any big run)

- **5 questions** of the 50 already run, picked by `MemoryBench select` over those 50 with the same seed, each type in
  its share. No hand picking.
- Variants: `context` (new) and `truncate` with the new limit of 48,000. `none` is not run again: its answers on
  these questions from the first run are used.
- What it is for: the real cost per question, summaries included, and whether the summaries keep the facts the
  questions ask about (read by hand, question by question). 5 questions say nothing about accuracy.
- Cost worked out before running (Claude Haiku 5.5: input $0.10, output $0.50 per million tokens): summarizing about
  120,000 tokens per question costs about $0.012 of input and $0.008 of output (1/8 written out), then the answer
  about $0.005 to $0.01. About $0.03 per question, **about $0.15 for the pilot** with truncate and grading. The user
  approved up to $0.20. The program checks the budget before each answer, so it is given $0.17: one answer started
  just under it still ends below $0.20.

## Checks before the pilot, with no API call

- Unit tests for the summarizer path: summaries reused word for word, the stub when the summarizer fails, parallel
  blocks in order.
- `MemoryBench prefix` with a fake summarizer: the second request must start like the first on all 50 questions.
- `MemoryBench estimate` with a fake summarizer that returns 1/8 of each block: the first request must stay under
  48,000.

### What the checks found (before the pilot)

- 78 of 78 tests pass, the old ones and the new ones (summaries, failures, parallel blocks, ranking, endings).
- `estimate` on the 50 questions, with the limit of 48,000: the first request with summaries averages 34,100
  estimated tokens, about 46,000 real with the ratio measured in the first run. 28% of `none`.
- `prefix --variant summary`: 50 of 50 questions start their second request like the first.
- The pilot picked by `select --within`: b6019101, a9f6b44c, ceb54acb, 95bcc1c8, 0bc8ad92 (one each of
  knowledge-update, multi-session, single-session-assistant, single-session-user, temporal-reasoning).
- **One thing changed.** In the first run, `none` answered each question first and taught the shared estimate the
  real size of the whole history. The pilot does not run `none`, so the first answer of `truncate` would have been
  sized with the untaught estimate, about 1.35 times over the limit. `run --learn-from` now gives the estimate the
  sizes `none` measured in the first run, question by question, at no cost.

## Predictions

- The summaries are where the accuracy comes back. On the pilot, the facts the questions need are in the summaries in
  at least 4 of 5 questions.
- The summaries cost more than the answers: about two thirds of the cost of `context`.
- Multi-session questions (counting or adding things across sessions) stay the weakest: a count needs every mention,
  and one summary that drops one breaks the answer.

## After the pilot

The real cost per question goes to the user, with the cost of 200 and of 500 questions. Nothing bigger runs without
their approval.

## What the pilot found (2026-12-13)

The budget of $0.17 stopped the run after 4 questions with summaries (the fifth, temporal-reasoning, ran only with
`truncate`). Spent: $0.172, inside the $0.20 the user approved.

| Question | Type | `none` (first run) | `context` (first run) | `truncate` (pilot) | `summary` (pilot) |
|---|---|---|---|---|---|
| b6019101 | knowledge-update | right | right | wrong | right |
| a9f6b44c | multi-session | wrong | wrong | wrong | right |
| ceb54acb | single-session-assistant | wrong | right | wrong | right |
| 95bcc1c8 | single-session-user | right | right | wrong | right |
| 0bc8ad92 | temporal-reasoning | wrong | wrong | wrong | not run |

- **Accuracy.** `summary` answered 4 of 4, `none` 2 of the same 4. Four questions prove nothing about the 95% target,
  but no question that `none` got right was lost, and the multi-session count (the predicted weak spot) came back
  right after 4 searches.
- **Size.** The answer request with summaries was 39,800 to 41,200 tokens, 24% of `none` (166,000 to 169,000). Under
  the 30% target.
- **Cost, the target missed.** About $0.037 per question: $0.031 to $0.033 for writing 28 or 29 summaries and $0.005
  for the answer. `none` costs $0.017. On this benchmark every question is a new conversation, so all the summaries
  are written for one answer. In a real conversation each summary is written once and reused, word for word, by
  every later request, and those requests are 24% of the size. The benchmark does not show that saving, so the
  "cost no more than half of `none`" target cannot be met by measuring one question per conversation.
- **Cache.** In a9f6b44c the second request read 36,588 tokens from the cache: the summaries stayed word for word.
- `truncate` at 48,000 tokens got 0 of 5. Keeping only the latest sessions does not answer questions about old ones.

## The 50 questions (2026-12-14)

With the user's approval, `summary` ran on the other 46 questions of the first run (45 new ones and the one the
pilot's budget stopped). Cost $1.69, no errors. Together with the pilot, all 50 questions have a `summary` answer, and
`none` and `context` come from the first run.

| | `none` | `context` | `summary` |
|---|---|---|---|
| Right answers out of 50 | 32 | 21 | **37** |
| Share of `none`'s right answers | 100% | 66% | **116%** |
| Request size, share of `none` | 100% | | 23% (largest 44,251 tokens) |
| Cost per question | $0.017 | | $0.037 ($0.032 of it writing summaries) |

- Both right on 27 questions. `summary` right and `none` wrong on 10. `none` right and `summary` wrong on 5
  (60036106, 5025383b, 1a8a66a6, 1c0ddc50, gpt4_98f46fc6).
- By type (questions, `none` right, `summary` right): knowledge-update 7/5/6, multi-session 12/9/8,
  single-session-assistant 5/3/5, single-session-preference 3/1/1, single-session-user 6/6/6,
  temporal-reasoning 13/5/7, abstention 4/3/4.
- Accuracy target met: `summary` keeps more than 95% of `none`'s right answers. With 50 questions the margin is wide
  (10 wins against 5 losses could still be chance), so the honest reading is "at least as good as the whole history",
  not "better".
- `summary` beating `none` fits a known effect: the answering model finds a fact more easily in 40,000 short lines
  than in 166,000 tokens of chat. billion-context did not see it with their models.
- The model searched 18 times in 50 questions and never restored a block.
- Cost target missed on this benchmark, for the reason given after the pilot: every question pays for all its
  summaries at once.

## Plan for the full benchmark (written 2026-12-14, before the run)

Why: 50 questions cannot settle it. The paired test on the 50 (10 questions only `summary` got right, 5 only `none`)
gives an exact McNemar p of 0.30, and a bootstrap 95% interval for `summary`'s share of `none`'s right answers of 94%
to 146%. So not even the 95% target is proven yet. billion-context and the third-party check of it used all 500.

- Data: `longmemeval_s_cleaned.json` (the September 2025 cleaned release), all 500 questions. The 450 not yet run are in
  `bench/memory/rest450.txt`, shuffled with seed 20261214, so if the run stops early what is done is a random sample.
- Variants: `none` and `summary`, question by question, same model (Claude Haiku 5.5), same judge, same limit (48,000),
  same prices as before. `none` is run fresh, not reused, for the new questions.
- Budget: the user approved about $25. Expected $24 (450 x ($0.017 + $0.037), judge about $0.0003 a question). The
  program stops at $26.
- Reported after: right answers out of 500 for each, the share of `none`'s right answers with a bootstrap 95%
  interval, the exact McNemar test on the paired answers, results by question type, how many wrong answers are
  refusals ("I don't have that"), request size and cost, with the cost of writing summaries apart.
- Target, unchanged: `summary` keeps at least 95% of `none`'s right answers (90% = "as good").
- Known limit, to state in the README: one model family only.

## Correction: prices over 100,000 tokens (2026-12-14)

The full run was stopped after 18 questions of `none` and 17 of `summary`, because the prices used everywhere so far
were wrong for long requests. Anthropic's pricing page: a Claude Haiku 5.5 request whose prompt is over 100,000 tokens
(cache reads and writes included) pays $0.50 input, $0.625 cache write, $0.05 cache read and $2.50 output per million,
five times the short-prompt prices. Every `none` request here is about 166,000 tokens.

- `none` really costs about $0.085 a question, not $0.017. `summary` stays at $0.037, since its summaries and answers
  are all under 100,000 tokens.
- So `summary` is **cheaper than `none` even for a single question**, about 44% of its cost. The cost target is met.
- Spend recomputed with the right prices (approximate, the provider's bill is the real figure): first run $4.41 (was
  reported as $1.06), pilot $0.17, the 46 questions $1.69, the stopped run $2.12 (reported $0.92). About $8.40 on
  LongMemEval, against about $3.85 reported.
- MemoryBench must price each request by its own prompt size before any further paid run.

## Plan for the long conversation: MemoryAgentBench (written 2026-12-14, before the run)

Why: in LongMemEval every question has its own history of about 166,000 tokens, so the summaries of a history serve one
question. That is not how the library is meant to be used. MemoryAgentBench (MIT licence, HF `ai-hyz/MemoryAgentBench`)
joins LongMemEval histories into 5 long conversations and asks 60 questions about each one, as in a long chat where
summaries made once serve every later question. It is also the benchmark published results use for long-context
models and memory systems.

- Data: the 5 rows of the Accurate_Retrieval split with source `longmemeval_s*`, turned into one file by
  `bench/memory/mab-convert.py`. 107 to 116 sessions and about 1.55 million characters per history, about 520,000 to
  560,000 Claude Haiku tokens (2.94 characters per token, measured on our `none` runs). 300 questions, 13 abstention.
- Variants: `none` (the whole history, which fits Claude Haiku 5.5's 1 million token window) and `summary` (the library
  with the same settings as LongMemEval: limit 48,000, blocks of 16,000 characters, the last 10 messages kept).
- Questions are independent, as in MemoryAgentBench: each one gets the history and its question alone.
- One store per history for `summary`: its summaries are written on the first question and reused by the other 59.
- Prompt cache on both sides: a breakpoint on the last message before the question (`CacheBreakpointHandler`), so
  every question after the first reads the history from the cache. Order per question: `summary`, then `none`, so the
  first `summary` question, which writes all the summaries and takes minutes, never lets `none`'s cache expire.
- Every request is priced on its own with the long-prompt tier (over 100,000 tokens, five times). Both variants are
  over 100,000 tokens here: `none` about 540,000, `summary` about 140,000, because summaries come out at about a
  quarter of the text, not the eighth they aim at. That is over the 48,000 limit. The library sends what is left
  when everything old is summarized, and the report will give the real sizes.

Rehearsal with no API call (`mab --dry-run yes`): a stand-in for the API answers, with summaries a quarter of each
block, a search in 36% of the `summary` questions (as in the 50 LongMemEval questions) and a simulated prompt cache
under the API's rules. All 600 answers ran with no error. Results:

| | `none` | `summary` |
| --- | --- | --- |
| Cost of the 300 answers | $9.57 | $3.96, of which $0.60 writing summaries |
| Share of input read from the cache | 98% | 99% |
| Largest request | 562,000 tokens | 148,000 tokens |
| Summaries per history | - | 88 to 96, written once |

- Expected cost: $13.54, judge included. The program stops at a budget of $16, which covers caches that expire
  between questions, longer answers and more searches than the rehearsal.
- Targets: `summary` keeps at least 95% of `none`'s right answers, and costs less over the whole conversation. Cache
  reads must confirm that each history and its summaries are paid in full only once.
- Reported after: right answers out of 300 for each, by question type and by history, the paired comparison with the
  exact McNemar test, refusals, request sizes, cost with summaries apart.
- Not comparable one to one with published MemoryAgentBench scores: their judge is GPT-4o, ours is Claude Haiku 5.5.
- Known limits: one model family. The data seems built from the original LongMemEval, not the cleaned release, and
  some sessions are dated after the date of some questions.

## The long conversation: results (2026-12-14)

Run as planned, all 600 answers, no error. Results in `bench/results/mab-20261214.jsonl`, summed up by
`bench/memory/mab-report.py`.

| | `none` (whole history) | `summary` |
| --- | --- | --- |
| Right answers | 136 of 300 (45.3%) | **164 of 300 (54.7%)** |
| Cost of the 300 answers | $9.83 | **$3.05**, of which $0.52 writing summaries |
| Average request | about 540,000 tokens | about 108,000 tokens |
| Share of input read from the cache | 98% | 98% |
| Wrong answers that are refusals ("I don't know") | 138 of 164 | 84 of 136 |

- Paired: 57 questions only `summary` got right, 29 only `none`. Exact McNemar p = 0.003. `summary` gets 121% of
  `none`'s right answers, bootstrap 95% interval 107% to 137%. **Target met: `summary` keeps more than 95% of
  `none`'s right answers, and here it is significantly better.**
- Better on 4 of the 5 histories, and on 5 of the 6 question types (knowledge-update 25 against 26).
  Single-session-user 39 against 29, multi-session 34 against 27, temporal-reasoning 35 against 29.
- Both got the 13 abstention questions right.
- Cost: 31% of `none`. The summaries of each history were written once (about $0.10) and reused by its 60 questions.
- The model searched in 52 of 300 questions (112 searches) and restored a block twice.
- Why `none` does worse: most of its wrong answers are refusals. With 540,000 tokens in front of it, the model often
  does not find the fact and says it does not know. The summaries put the same facts in a fifth of the space.
- Total spend $12.90, against $13.54 expected.
- Not comparable one to one with published MemoryAgentBench scores (their judge is GPT-4o). One model family only.

## Plan: inside the limit, and against Microsoft's reducer (written 2026-12-14, before the run)

The run above had one flaw: on these histories the summaries alone came to about 108,000 tokens, over the 48,000
limit, so `summary` sent more than the limit allowed. The library now merges groups of 8 summaries into one when they
do not fit, and groups of groups if needed (commit 5170d7b). Restoring a group gives back its summaries with their
ids, so every message can still be restored. This run measures two things:

1. Whether `summary` keeps its right answers now that it stays inside the limit.
2. How it compares with what .NET developers have today: `SummarizingChatReducer` from Microsoft.Extensions.AI.

**Variants.** The same 300 questions, the same model (Claude Haiku 5.5, thinking off), the same judge and prompts.

- `summary`: this library with the merge, `MaxContextTokens` 48,000, the tools as before.
- `reducer`: Microsoft's `SummarizingChatReducer` as it ships, with its own prompt (a summary of at most five
  sentences that folds in the previous one). Only the two counts are chosen: keep 60 messages and summarize when 30
  more arrive, so it keeps 60 to 90 messages, about 25,000 to 39,000 tokens, the size `summary` sends. It is used as in
  a live chat: the messages arrive one at a time and the reducer runs whenever it has too many, about 40 summaries
  per history. The reduced history is made once per history and reused by its 60 questions. No tools: the reducer
  keeps no originals, so there is nothing to search.
- `none` is not run again. Its 136 of 300 from the run above is the reference.

**Expected, from the rehearsal with the fake API.** `summary` requests have a median of about 35,000 tokens, all
under the 100,000-token price tier. Cost about $1.02 for `summary` and $0.38 for `reducer`, $1.42 with the judge.
The rehearsal of the previous run predicted $13.54 and the run cost $12.90.

**Budget.** Stop at $4.

**Decision rule, written before the run.**

- Target for `summary`: at least 95% of `none`'s right answers (129 of 300), and not significantly worse than the
  old `summary` (164).
- Against `reducer`: McNemar exact test on the paired questions, p < 0.05, and the bootstrap interval of the ratio.
  Whatever the result, it goes in the README as it comes out.

**What it does not show.** One model family, a Haiku judge, one benchmark. The reducer is tested with its default
prompt. A tuned prompt might do better, and the README will say so.

**Restart (same day).** The first launch stopped after one question, having spent $0.13. Two fixes, then a new
rehearsal (no request over 48,000 tokens, $1.39 expected) and a restart from zero with a $3.85 cap, so the run stays
within $4:

- Microsoft's reducer sends its instructions as a system message after the conversation, and the Messages API
  refused it there. The bench now moves system messages to the front for the reducer's calls. Same text.
- The first request of each history went to 65,000 tokens. The token estimate assumes 4 characters per token until
  the first response, and Claude's tokenizer gives about 2.9 on this text. The library now starts from a safe guess
  (`EstimatingTokenCounter.DefaultInitialCorrection` = 1.4) that real usage replaces on the first response.

**Second restart (same day).** The reducer's system message at the front left the conversation ending with an assistant
message, and the API refused that too, after one more `summary` question ($0.13). The bench now sends a system message
that comes after the conversation has started as a user message in the same place, so the reducer's instructions stay
last, as it writes them. The fake API now refuses both cases, as the real one does, and the rehearsal passed. Restart
from zero with a $3.70 cap.

## Results: inside the limit, and against Microsoft's reducer (2026-12-15)

300 questions per variant, no errors. `summary` stayed inside the limit: its largest request was 47,674 tokens (median
33,990), against the 48,000 allowed.

| Variant | Right | Of `none` | Cost |
|---|---|---|---|
| `summary` (this library, inside the limit) | 137 / 300 | 101% | $0.91 |
| `reducer` (Microsoft's `SummarizingChatReducer`) | 40 / 300 | 29% | $0.47 |
| `none` (previous run, whole history, 540,000 tokens) | 136 / 300 | 100% | $9.84 |
| `summary` (previous run, over the limit, about 108,000 tokens) | 164 / 300 | 121% | $3.06 |

Paired comparisons on the same questions (McNemar exact test, ratio of right answers with a 95% bootstrap interval):

- `summary` against `reducer`: 103 questions only `summary` got right, 6 only `reducer`. p < 0.001, ratio 3.42
  (2.65 to 4.67).
- `summary` against `none`: 44 against 43. p = 1, ratio 1.01 (0.88 to 1.15). The same accuracy at about a tenth of
  the cost.
- `summary` against the previous `summary`: 33 against 60. p = 0.007, ratio 0.84 (0.74 to 0.94).

**Against the decision rule.**

- At least 95% of `none` (129): met, 137.
- Not significantly worse than the previous `summary`: not met. Staying inside the limit costs about one right answer
  in six. The previous run sent twice as much summary text as the limit allowed, so it was not a fair setting. The
  merged summaries are shorter and lose detail: the biggest drops are in questions about a single session
  (single-session-user 39 to 28, single-session-assistant 22 to 13), the kind of fact a merge leaves out.
- Against `reducer`: significantly better. The reducer keeps no originals, and its five-sentence summary folded about
  40 times loses almost every fact from the early sessions. It mostly answers that it has no information.

By question type (right / total):

| Type | `summary` | `reducer` | `none` | previous `summary` |
|---|---|---|---|---|
| knowledge-update | 29/45 | 15/45 | 26/45 | 25/45 |
| multi-session | 28/75 | 8/75 | 27/75 | 34/75 |
| single-session-assistant | 13/30 | 2/30 | 17/30 | 22/30 |
| single-session-preference | 10/30 | 6/30 | 8/30 | 9/30 |
| single-session-user | 28/45 | 5/45 | 29/45 | 39/45 |
| temporal-reasoning | 29/75 | 4/75 | 29/75 | 35/75 |

The model searched in 89 of 300 questions (189 searches) and restored 16 times. Summaries: 514 calls for $0.63 in
`summary`, 202 for $0.32 in `reducer`.

**Spend.** $1.38 for this run, against $1.39 expected, plus $0.27 in the two stopped launches. $1.65 in all, within the
$4 approved.

**What it does not show.** One model family, a Haiku judge, one benchmark, five histories. The reducer ran with its
default prompt and counts chosen to match the size `summary` sends. A tuned prompt or a larger window would likely do
better. The loss against the previous `summary` points at the merge prompt as the next thing to improve.

## Plan: recall (written 2026-12-15, before the run)

**Why the drop.** I looked at the 60 questions the previous `summary` got right and the new one got wrong, with no API
call. The model searched in only 12 of them, and 34 of its answers say it has no record of the fact. In 48 the answer is
in the stored originals, and a BM25 search with the question as the query puts it in the top 20 lines for 33. So the
facts were there and the search would have found most of them. The model did not ask.

The instructions already told it to search before saying it does not know (`SummaryVariantInstructions`). A second
instruction would not change much. The fix has to come from the library.

**What changed.** `RecallLines` (off by default). When it is above zero, the client takes the words of the last user
message, ranks the stored originals with the same BM25 as `context_search`, and appends the best lines to that message,
each with the id that `context_restore` reads. Words with no letter are left out of the query: the benchmark puts the
date in front of each question, and with the bare numbers the right line was in the top 20 for only 17 of the 60 lost
questions (28 without them). Lines that would go over the limit are dropped.

**What runs.** One new variant, `recall`: `summary` with `RecallLines = 20`. The same 300 questions, histories, model,
judge, prompts and limit (48,000 tokens) as the run of 2026-12-15. The other variants are not run again: their results
are paired by question with this one.

**Rehearsal, with no API call.** 300 of 300 questions with no error, largest request 37,679 tokens, estimated cost
$1.04. The rehearsal for the previous run said $1.39 and the run cost $1.38. Budget cap: $2.

**Prediction.** About 150 of 300. Recall should win back the lost questions whose answer the search finds, but not
those where the merged summary misleads the model.

**Decision rule.** `recall` against `summary` (137), paired, two-sided McNemar test:

- Significantly better (p < 0.05): recall works. The README recommends it and shows both numbers.
- Not significantly different: recall is kept as an option, and the README says it made no measurable difference here.
- Significantly worse: it is removed before the README.

Also reported, with no decision attached: `recall` against the previous `summary` (164, over the limit) and against
`none` (136), with the ratio of right answers and its 95% bootstrap interval.

## Results: recall (2026-12-15)

`bench/results/mab-recall-20261215.jsonl`. 300 of 300 questions with no error. Largest request 47,777 tokens, inside
the 48,000 limit.

| Variant | Right | Cost |
|---|---|---|
| `recall` | **162/300** | $0.93 |
| `summary` (2026-12-15) | 137/300 | $0.91 |
| `none` | 136/300 | $9.84 |
| previous `summary` (over the limit) | 164/300 | $3.06 |

Paired by question (only one right / only the other right, two-sided McNemar, ratio of right answers with 95% bootstrap
interval):

| `recall` against | Only `recall` | Only the other | p | Ratio |
|---|---|---|---|---|
| `summary` | 64 | 39 | 0.018 | 1.18 (1.03 to 1.35) |
| previous `summary` | 45 | 47 | 0.92 | 0.99 (0.88 to 1.11) |
| `none` | 60 | 34 | 0.0095 | 1.19 (1.05 to 1.36) |

**Verdict, by the rule written before the run.** Significantly better than `summary`: recall works, and the README
recommends it. It also matches the previous `summary`, which sent requests of about 108,000 tokens, while staying
inside a limit of 48,000. Of the 60 questions that `summary` lost against it, `recall` gets 36 back. The prediction
was about 150, the result was 162.

By question type (right / total): knowledge-update 27/45, multi-session 30/75, single-session-assistant 27/30,
single-session-preference 10/30, single-session-user 37/45, temporal-reasoning 31/75. The biggest gains over `summary`
are in the single-session types (assistant 13 to 27, user 28 to 37), the facts a merged summary leaves out.

The model called `context_search` in only 13 questions (19 searches), fewer than with `summary`, and `context_restore`
71 times, against 16. The recalled lines gave it the ids, and it read the originals behind them.

**Spend.** $0.93, against $1.04 estimated and a $2 cap.

**What it does not show.** The same limits as the run before: one model family, a Haiku judge, one benchmark, five
histories. The questions of this benchmark name the fact they ask for, which suits a word search. A question that
shares no words with the answer gets nothing from recall, and still depends on the model searching.

## Plan: recall on questions nobody looked at (written 2026-12-15, before the run)

**Why.** Recall was designed by looking at the same 300 questions it was measured on: leaving bare numbers out of the
query came from studying the 60 questions `summary` lost. A gain found that way can be partly tuned to those
questions. Running the same questions again would not help either: the model answers at temperature 0, so it would
give almost the same answers. The check is on questions that were never looked at.

**Data.** LongMemEval has 500 questions and MemoryAgentBench uses 300 of them. `bench/memory/lme-heldout.py` builds
long conversations from the other 200 the way MemoryAgentBench builds its own (checked against its file: each
conversation is only the sessions that hold the answers to its questions, each once, in date order). The 200 are
shuffled with seed 20261215 and split into 4 conversations of 50 questions, of 92 to 103 sessions and 1.27 to 1.44
million characters. That is a bit smaller than MemoryAgentBench's 1.52 to 1.65 million, still about ten times the
limit. There are no single-session-preference questions left (MemoryAgentBench took all 30). 17 are abstention
questions. The data is the cleaned release of LongMemEval, not the original that MemoryAgentBench seems built from.

**What runs.** `summary` and `recall`, question by question, on the same summaries (one store per conversation, shared
by both), with the same model, judge, prompts, limit (48,000) and settings as the runs of 2026-12-15. Nothing in the
library or the bench changes between that run and this one.

**Rehearsal, with no API call.** 400 answers with no error, largest request 30,753 tokens, estimated cost $0.79. The
last two rehearsals were within 11% of the real cost. Budget cap: $2.

**Decision rule.** `recall` against `summary`, paired, two-sided McNemar test:

- Significantly better (p < 0.05): the gain is confirmed on new questions. The README gives both measurements.
- Better but not significant: consistent with the first run, not proven on its own. The README says so, with both
  numbers and the interval. The 500 questions together are reported too, marked as including the 300 used for design.
- Equal or worse: the gain did not hold. The README says recall helped on the questions it was designed on and not on
  new ones, and does not recommend it.

**Power, said before.** If the true effect is the one measured on the 300 (64 questions only `recall` got right, 39
only `summary`), a sample of 200 reaches p < 0.05 about half the time (simulated, 4,000 draws). So a result short of
significance would not by itself mean the gain is not real. That is why the second case above is spelled out.

## Results: recall on questions nobody looked at (2026-12-15)

Run as planned, 400 answers with no error, $0.79 in all (the rehearsal said $0.79). Results in
`bench/results/heldout-20261215.jsonl`.

| | `summary` | `recall` |
|---|---|---|
| Correct, of 200 | 98 | 129 |
| Only this variant right | 23 | 54 |

`recall` against `summary`: McNemar p = 0.0005, ratio 1.32 (95% bootstrap interval 1.13 to 1.54). By the rule written
before the run, **the gain is confirmed on new questions.** It is larger than on the 300 design questions (1.18), so
there is no sign that recall was tuned to them. The 500 questions together: 291 against 235 correct, p = 0.00004,
ratio 1.24 (1.12 to 1.37).

By type, the gain is where the first run put it: single-session-assistant 9 to 26 of 26, single-session-user 10 to 20
of 25. Multi-session 23 to 27 of 58, temporal-reasoning 32 to 33 of 58, knowledge-update 24 to 23 of 33. Questions that
need several facts put together, or a date worked out, gain little: recall finds lines, it does not reason across them.
The model searched in 9 questions and restored 42 times with `recall` (7 with `summary`).

**One request over the limit.** With `summary`, one request (heldout-3, question 8979f9ec) was 48,113 tokens, 113 over
the 48,000 limit (0.2%). The library counts tokens with an estimate from characters that corrects itself with the
usage the model reports, so it can miss by a little. The largest `recall` request was 47,928. In the earlier runs no
request went over. Who needs a hard limit should set `MaxContextTokens` a little below it, or plug in an exact
`ITokenCounter`. The README says so.

## Correction: recall ran without the search instruction (2026-12-15)

Found while writing the README, after both recall runs. The plan said `recall` was `summary` with `RecallLines = 20`
and the same prompts. It was not: in `MemoryBench`, only `summary` got `SummaryVariantInstructions` (answer from the
summaries, search before saying you do not know). `recall` got the base instructions alone, as `none` does. The
mistake was in commit 71cc9b6 and is fixed in the next one.

So both comparisons above, 162 against 137 and 129 against 98, changed two things at once: the recalled lines were
added and the search instruction was taken away. They show that this configuration (recalled lines, no instruction)
beats `summary` with the instruction. They do not show how much of that comes from the lines. It also explains part of
why the model searched less with `recall` (13 questions against 89).

## Plan: recall with the search instruction (written 2026-12-15, before the run)

**Why.** The correction above leaves the two recall results without a clean reading. This run measures `recall` as the
plan described it: `summary` plus the recalled lines, with the same instructions. Nothing else changes.

**What runs.** `recall` only, on the 300 MemoryAgentBench questions and on the 200 held-out ones, with the same
summaries, model, judge, limit (48,000) and settings as the runs above. `summary` and the first `recall` are not run
again: at temperature 0 they would give almost the same answers, and their files are kept. The held-out questions are
no longer unseen, but nothing in this change was chosen by looking at them: it only restores what the plan said.

**Rehearsal, with no API call.** 500 answers with no error, largest request 37,864 tokens. Estimated cost $1.04 for the
300 and $0.69 for the 200, $1.73 in all. The last rehearsals were within 11% of the real cost. Budget cap: $3.

**Decision rule.** Paired, two-sided McNemar test, on each set and on the 500 together:

- Against `summary` (137 of 300, 98 of 200). Significantly better: recall is confirmed as a gain on its own, and the
  README recommends it with these numbers. Better but not significant: the README gives the numbers and says so.
  Equal or worse: the earlier gain came from dropping the instruction, not from the lines, and the README says that.
- Against the first `recall` (162 of 300, 129 of 200). This says whether the instruction helps once the lines are
  there. If it is significantly worse, the README says that with recall the instruction should be left out, and shows
  both. Otherwise the README uses this run, since it is the configuration the plan described.

## Results: recall with the search instruction (2026-12-15)

Real cost $1.56 ($0.92 for the 300, $0.64 for the 200), 10% below the $1.73 estimate. No errors.

| Set | `summary` | `recall`, this run | McNemar against `summary` | Ratio (95% bootstrap) | First `recall` | McNemar against it |
|---|---|---|---|---|---|---|
| MemoryAgentBench, 300 | 137 | 164 | 63 to 36, p = 0.009 | 1.20 (1.05 to 1.36) | 162 | 31 to 29, p = 0.90 |
| Held-out, 200 | 98 | 128 | 52 to 22, p = 0.0006 | 1.31 (1.13 to 1.53) | 129 | 16 to 17, p = 1 |
| Together, 500 | 235 | 292 | 115 to 58, p = 0.00002 | 1.24 (1.13 to 1.37) | 291 | 47 to 46, p = 1 |

"63 to 36" means 63 questions only `recall` got right and 36 only `summary` got right.

**Against `summary`: significantly better on each set and on the 500.** The recalled lines are a gain on their own,
not an effect of the missing instruction. The README recommends `recall` with these numbers.

**Against the first `recall`: no difference** (292 against 291 of 500). With the lines in the prompt, the instruction
neither helps nor hurts the score. It does change behaviour: the model searched in 47 answers instead of 22, and made
113 restores. The README uses this run, as the plan said, since it is the configuration the library describes.

By question type, over the 500 (`summary`, then this `recall`): single-session-user 38 and 60 of 70,
single-session-assistant 22 and 51 of 56, single-session-preference 10 and 13 of 30, knowledge-update 53 and 53 of 78,
multi-session 51 and 56 of 133, temporal-reasoning 61 and 59 of 133. The gain is in questions about one detail said
once. Questions that need several sessions put together, or dates, are not helped.

**Requests over the limit.** On the 300, the largest request was 47,755 tokens. On the 200, 4 requests went over the
48,000 limit: 48,014, 48,072, 48,411 and 49,172 tokens, at most 2.4% over. The token count is an estimate from
characters, corrected with the usage the model reports, and recalled lines are added after it. Who needs a hard limit
should set `MaxContextTokens` a little below it, or plug in an exact `ITokenCounter`.

Against the whole history (`none`, 136 of 300): 164 against 136, 63 questions only `recall` right and 35 only `none`,
p = 0.006, ratio 1.21 (1.06 to 1.38), at a sixth of the cost.

## Plan: another model family, OpenAI's gpt-6-luna (written 2026-12-15, before the run)

Why: every result so far comes from one model family, Claude Haiku 5.5, which also wrote the summaries. A gain that
only holds for one family says less about the library than about that model. gpt-6-luna is OpenAI's small model, at the
same short-prompt prices as Claude Haiku 5.5, so it is the fair counterpart.

**What is measured.** The 300 MemoryAgentBench questions, with the same three variants as the Claude Haiku runs and the
same settings (limit 48,000, blocks of 16,000 characters, the last 10 messages kept, 20 recalled lines, output up to
1,024 tokens):

- `none`: the whole history, about 530,000 tokens, inside gpt-6-luna's 1.05 million token window.
- `summary`: this library, with gpt-6-luna writing the summaries.
- `recall`: the same with `RecallLines = 20`, sharing `summary`'s store, so each history is summarized once.

The judge stays Claude Haiku 5.5 with the same prompts, so the scores can be set beside the Claude Haiku runs. The 200
held-out questions are not repeated: they already showed that recall was not tuned to the 300.

**Prices** (OpenAI pricing page, read 2026-12-15, Standard tier, per million tokens): input $0.10, cache read $0.01,
cache write $0.125 (1.25 times input, 30-minute lifetime), output $0.50. A request over 272,000 input tokens pays
$0.20 input, $0.02 cache read, $0.25 cache write and $0.75 output. The page does not say whether the long rate covers
the whole request or only the tokens above 272,000. The run prices the whole request at the long rate, the higher of
the two readings. Only `none` reaches it.

**Changes to the bench, with no change to the library:**

1. A `--provider openai` option. The answering model and the summaries go through Microsoft's
   `Microsoft.Extensions.AI.OpenAI` package, with the key read from `C:\kit-secrets\openai-key.txt` into the process
   only. The judge keeps its own Anthropic client.
2. Prices with separate long-prompt factors for input and output (2 and 1.5 here). Today one factor covers both.
3. Reasoning set to its lowest setting, as thinking was off for Claude Haiku. Reasoning tokens are billed as output,
   so the report will give them apart.
4. Prompt caching is on by default at OpenAI, with the breakpoint at the end of the last message. Whether a request
   reads the history written by the question before is checked in the pilot, from the cached tokens the API reports,
   and a breakpoint before the question is set explicitly if the API needs it.

**Pilot first, then the run.** 3 questions of one history with all three variants, about $0.30, to check that answers,
summaries, cache reads and usage come back as expected and that the cost per question matches the estimate below. If
the pilot's cost per question is more than 30% above it, the run stops there and the plan is revised.

**Estimated cost**, from the tokens the Claude Haiku runs used at these prices:

| Part | Cost |
|---|---|
| `summary`, 300 answers and the summaries | about $1.55 |
| `recall`, 300 answers | about $0.90 |
| `none`, 300 answers (long rate) | about $3.90 |
| Judge (Claude Haiku) | about $0.03 |
| Pilot | about $0.30 |
| **Total** | **about $6.70** |

Each provider counts tokens its own way, so the real cost may move by 20 to 30%. The program stops at a budget of $10,
and the account is prepaid with auto-reload off, so OpenAI stops the requests when the credit runs out.

**Targets and predictions, written now:**

- `summary` keeps at least 95% of `none`'s right answers. Prediction: met, as with Claude Haiku.
- `recall` is significantly better than `summary` (McNemar, p < 0.05). Prediction: met, with a smaller ratio than
  Claude Haiku's 1.20, about 1.10 to 1.15, because a different model reads the recalled lines differently.
- `recall` costs less than a third of `none`. Prediction: about a quarter, a smaller gap than with Claude Haiku
  because OpenAI's long-prompt rate is 2 times, not 5.
- If `recall` is not better than `summary` here, the README will say that the gain was shown on one model family only.

Reported after: right answers out of 300 for each variant, the paired comparisons with the exact McNemar test and the
bootstrap ratio, results by question type, request sizes, cache reads, reasoning tokens and cost.

**Change before the pilot (2026-12-15).** The key belongs to a project with its data kept in Europe, so the requests go
to `eu.api.openai.com`. OpenAI's pricing page: "Regional processing (data residency) adds 10% for models released on
or after March 5, 2026." The page does not give gpt-6-luna's release date, so the run takes the higher reading and
prices every request 10% up: input $0.11, cache read $0.011, cache write $0.1375, output $0.55 per million, with the
same long-prompt factors. The estimate goes from about $6.70 to about $7.35, still under the $10 budget. The judge is
unchanged.

## Results: gpt-6-luna (run 2026-12-15 and 16)

**Pilot.** 3 questions of `mab-17` with the three variants, $0.205 against about $0.33 estimated, no error. Answers,
summaries and usage came back as planned. The explicit breakpoint before the question works: the second question of
`none` read 330,287 of its 330,952 tokens from the cache. Results in `bench/results/openai-pilot-20261215.jsonl`.

**Run.** All 900 answers, no error, $3.86 (pilot included, $4.07). Results in `bench/results/mab-openai-20261215.jsonl`.
gpt-6-luna counts the histories as 328,000 to 360,000 tokens, against about 530,000 for Claude Haiku, so every `none`
request still paid the long rate. The largest `summary` request was 54,141 tokens, the largest `recall` one 46,770.
Cache reads: 99% of `none`'s input, 90% of `summary`'s and 88% of `recall`'s. Reasoning was off: 65,000 output tokens
in all, nothing billed as reasoning. Summaries: 513 calls for $0.46. The model searched in 125 of the 300 `recall`
questions (231 searches).

| Variant | Right of 300 | Cost | Claude Haiku 5.5, right of 300 |
|---|---|---|---|
| `none` | 152 | $2.59 | 136 |
| `summary` | 167 | $0.85 (summaries $0.46 included) | 137 |
| `recall` | 182 | $0.40, $0.86 with the summaries | 164 |

Paired comparisons, exact McNemar test and 95% bootstrap interval of the ratio:

- `summary` against `none`: 50 against 35, p = 0.13, ratio 1.10 (0.98 to 1.23).
- `recall` against `summary`: 43 against 28, p = 0.096, ratio 1.09 (0.99 to 1.20).
- `recall` against `none`: 58 against 28, p = 0.002, ratio 1.20 (1.08 to 1.34).

By type (`none` / `summary` / `recall`): knowledge-update 31 / 31 / 29 of 45, multi-session 20 / 33 / 33 of 75,
single-session-assistant 29 / 26 / 30 of 30, single-session-preference 5 / 8 / 16 of 30, single-session-user
37 / 38 / 42 of 45, temporal-reasoning 30 / 31 / 32 of 75.

**Against the targets written before the run:**

- `summary` keeps at least 95% of `none`'s right answers: met, 167 against 152 (110%). As predicted.
- `recall` significantly better than `summary`: not met. The ratio, 1.09, is where the prediction put it (1.10 to
  1.15), but with p = 0.096 the difference could be chance. On this family the gain of recall over summary alone is not
  shown.
- `recall` costs less than a third of `none`: met by a hair, 33.1% with the summaries counted (15% without them). The
  prediction said about a quarter. It missed because gpt-6-luna's tokens are fewer and its cache reads cheap, so the
  whole history costs less than expected.

What holds on both families: `recall` beats the whole history, with the same ratio, 1.20 on gpt-6-luna and 1.21 on
Claude Haiku, both significant, at a third of the cost or less. What holds only on Claude Haiku: `recall` beating
`summary` alone. gpt-6-luna does better than Claude Haiku with `summary` alone (167 against 137), which leaves recall
less to win back.

## Plan: the final version, measured again (written 2026-12-16, before the run)

**Why.** Two changes came after the runs above: recent tool results are compressed too when the history does not fit,
except the newest, and a last resort keeps every request within the limit, with results read back in parts
(commits 79d2dc8 and aa58a5c). The unit tests and the 300 random conversations check them, but the tables in the README
were measured before. This run measures the version that will be published, so the README shows its numbers and
nothing else.

**What runs.** Only what the library takes part in. `none` and Microsoft's reducer do not use the library, so their
results stand.

| Part | What | Runs | Estimate, from the earlier runs |
|---|---|---|---|
| A | Coding tasks 06 and 07, variant `context`, limit 20,000, thinking off, Claude Haiku 5.5 | 6 | about $0.25 |
| B | MemoryAgentBench, 300 questions, `summary` and `recall` sharing one store, Claude Haiku 5.5 | 600 answers | about $2.50 |
| C | The same on gpt-6-luna, data kept in Europe | 600 answers | about $1.30 |
| | **Total** | | **about $4.05** |

The 200 held-out questions are not run again. They checked that recall was not tuned to the 300 questions, and these
changes do not touch recall.

**Steps.**

1. Prices read again on the day from the Anthropic and OpenAI pricing pages, whole, with the long prompt tiers.
2. A rehearsal with `-DryRun` for B, free, to check the estimate and that no request goes over the limit. If it gives
   more than $3.50 for B, the run stops and the plan is revised.
3. A, then B, then C. Each with its own cap: $0.60, $3.50 and $2. In all, no more than $6.10. The program stops
   starting new questions at its cap. Anthropic's account is prepaid, OpenAI's too with auto-reload off.

**Targets and predictions, written now.**

- **No request over the limit** in B and C, by the library's count. Requests over by the provider's count are
  reported with their size. Prediction: none by the library's count, and at most a few by the provider's, by less than
  3%, as before.
- **The same right answers, within chance.** Paired with the earlier run of the same variant and model, exact McNemar
  test: no significant difference (p ≥ 0.05). At temperature 0 most answers come out the same, since most requests fit
  without the last resort. Prediction: within 5 answers of 137 and 164 on Claude Haiku, and of 167 and 182 on
  gpt-6-luna.
- **Coding tasks:** 6 of 6 passed, as before. The largest request in task 06, 53,000 tokens before, now within 20,000.
  Prediction: met. The agent reads the long test log back in parts, so it may make more calls and cost a little more.

**What the README does with the result.**

- If the targets are met, the tables show the new numbers, the note about the 54,000 token request goes, and the first
  limit about task 06 says what was measured.
- If a variant is significantly worse, the README says so with both numbers, and the cause is looked for before
  publishing.
- If a coding task fails, the README shows it and why.

## Results: the final version, measured again (2026-12-16)

Prices read again on the day from both pricing pages, unchanged. The rehearsal for B estimated $2.02, with no request
over the limit. Real cost: A $0.26, B $1.10, C $1.22, **$2.58 in all**, against $4.05 estimated and $6.10 of caps. No
errors. Results in `bench/results/final-coding-20261216.csv`, `final-haiku-20261216.jsonl` and
`final-openai-20261216.jsonl`.

**A, coding tasks 06 and 07, `context`.**

| Task | Passed | Model calls | Largest request (provider's count) | Cost |
|---|---|---|---|---|
| 06 | 3 of 3 | 17 to 26 | 19,805 to 20,275 | $0.086 |
| 07 | 2 of 3 | 25 to 35 | 21,237 to 21,240 | $0.171 |

- The largest request went from 53,000 tokens to 21,240, with a limit of 20,000. 20 of 149 requests were over by the
  provider's count, by 6.2% at most. The estimate comes from characters and learns the ratio from the last responses.
  Code has fewer characters per token than prose, so on these tasks it runs a little short. Tool definitions are
  counted.
- The failed run of 07 left out the floodlight rule of court 3, which sits in the middle of the price list (hidden test:
  43.50 expected, 41.30 given). The agent read the whole file at the start and made 10 restores, so the rule was within
  its reach. With 3 runs this cannot be told apart from a slip of the model. Before, `context` passed 6 of 6.

**B, Claude Haiku 5.5, 300 questions.**

| Variant | Before | Now | Only now / only before | McNemar p | Largest request |
|---|---|---|---|---|---|
| `summary` | 137 | 114 | 29 / 52 | 0.014 | 48,047 |
| `recall` | 164 | 176 | 39 / 27 | 0.18 | 47,756 |

**C, gpt-6-luna, 300 questions.**

| Variant | Before | Now | Only now / only before | McNemar p | Largest request |
|---|---|---|---|---|---|
| `summary` | 167 | 178 | 43 / 32 | 0.25 | 35,710 (54,141 before) |
| `recall` | 182 | 182 | 35 / 35 | 1 | 34,887 |

**Why `summary` on Claude Haiku went down.** Not the library. A rehearsal with no API call, run on the version
measured before (f726508) and on this one, sends the same 600 requests: the same compressions, model calls, searches and
restores. The only difference is 123 tokens per call, the longer description of `context_restore`. The last resort
never acted on these conversations. What changes between runs is the summaries: the model writes them once per
history, and not the same way twice. The loss sits in two of the five histories (mab-21 from 29 to 15, mab-20 from 32 to
23), while mab-18 went up from 24 to 29. A weak summary of one history pulls down all its questions together, so the 300
questions are not 300 independent draws, and the McNemar test overstates the certainty. `recall`, which uses the same
summaries, went up, because it brings back the original lines.

**Against the targets written before the run:**

- No request over the limit: met on C, where the request of 54,141 tokens is gone. On B one request reached 48,047
  tokens by the provider's count, 0.1% over. On A, 6.2% over at most (see above). By the library's count, none.
- The same right answers within chance: met for `recall` on both models and for `summary` on gpt-6-luna. Not met for
  `summary` on Claude Haiku, for the reason above.
- Coding tasks 6 of 6: not met, 5 of 6.

What the README takes from this: `recall` is the setting to recommend, steady across runs and models (164 and 176 of 300
on Claude Haiku, 182 and 182 on gpt-6-luna, against 136 and 152 for the whole history). `summary` alone depends on how
well the model writes each history's summaries, and on Claude Haiku it gave 137 and 114 in two runs.
