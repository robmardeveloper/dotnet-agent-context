# dotnet-agent-context

Memory for long conversations in .NET, on top of Microsoft.Extensions.AI.

A chat or an agent that runs for hours piles up more history than the model can take, or more than is worth paying
for on every turn. This library keeps the request under a limit you set. Old messages are replaced by summaries that a
model writes once and reuses. The originals stay in a store, and before each answer the library searches them for the
words of the question and puts the best lines in front of the model. Nothing is lost for good: the model can read
anything back with a tool.

It is one line in an `IChatClient` pipeline. On MemoryAgentBench, five conversations of about 530,000 tokens each with
300 questions, it got more answers right than sending the whole history, on two model families, at a third of the cost
or less:

| Model | Whole history | This library (summaries and recall) | Paired comparison | Cost against the whole history |
|---|---|---|---|---|
| Claude Haiku 5.5 | 136 of 300 | **176 of 300** | 70 against 30, p = 0.0001 | $0.88 against $9.84 |
| OpenAI gpt-6-luna | 152 of 300 | **182 of 300** | 64 against 34, p = 0.003 | $0.82 against $2.60 |

How that was measured, and where it does not help, is below.

## Where the idea comes from

The idea is taken from [billion-context](https://github.com/ranxianglei/billion-context), a TypeScript proxy for
terminal agents. It compresses context in a way that can be undone and keeps the provider's prompt cache in mind.
No code is taken from it, only the idea.

What this project adds:

- **It runs inside a .NET application,** as a `DelegatingChatClient`. billion-context is a proxy in front of
  terminal agents.
- **Recall.** Before each answer, the library searches what was compressed for the words of the question and puts
  the best lines in front of the model, so it does not have to decide to search. This is where most of the gain comes
  from.
- **Its own measurement,** with a plan and predictions written before each run, on two model families. The runs use
  their own judge model, so they compare the variants with each other, not with billion-context's numbers.

## How to use it

```csharp
var context = new ContextManagementOptions
{
    MaxContextTokens = 48_000,       // above this, old messages are compressed
    CompressOldMessages = true,      // old user and assistant messages, in blocks of about 16,000 characters
    MessageSummarizer = model,       // a small, cheap model is enough. Without it, a block becomes a short stub
    RecallLines = 20,                // before each answer, add the 20 stored lines that best match the question
};

IChatClient client = new ChatClientBuilder(model)
    .UseFunctionInvocation(configure: f => f.AdditionalTools = [.. context.Tools])
    .UseContextManagement(context)
    .Build();
```

**The order matters.** In a `ChatClientBuilder` the first thing added is the outermost. Context management goes
after `UseFunctionInvocation`, so it sees every round trip of the tool loop. The other way round it would only see the
first call of each turn, so building it that way throws an `ArgumentException` that says how to fix the order.

`context.Tools` are the two tools the model uses to get things back. The context layer adds them to every
request, and the tool loop has to know them to run them.

The last `KeepRecentMessages` (20 by default) are not compressed while there is room. Tell the model in its
instructions that older messages are summaries and that it should search before saying it does not know.

**Use summaries and recall together.** Summaries alone depend on how well the model writes them, and that changes from
one run to the next (see the results). Recall brings back the original lines, which makes the result steady.

Agents that call tools get one more thing for free: old tool results are replaced with a short mechanical summary, and
the model reads them back when it needs them. That part is cheap, but on coding tasks it gains little (see below).

## How it works

1. **Count.** Before each call to the model, it estimates the tokens of the history. The estimate starts at
   4 characters per token and corrects itself with the real usage each response reports.
2. **Compress.** Above `MaxContextTokens`, old tool results are replaced, oldest first, with a summary like this:

   ```
   [ctx-3f9a1c2b] Compressed result of read_file({"path":"src/Pricing/PriceList.cs"}): 341 lines, about 7200 tokens saved.
      1: namespace CourtBookings.Domain.Pricing;
      ... (the first 6 lines and the last 6, with how many were left out in between)
   [Call context_restore with id "ctx-3f9a1c2b" to get the full text.]
   ```

   Long arguments of old tool calls (a whole file passed to `write_file`) are compressed the same way.
   The summary is built without calling any model, so it costs nothing.
3. **Get it back.** Two tools are added for the model:
   - `context_restore(id, fromLine, fromColumn)` returns the full text, in parts of at most a quarter of
     `MaxContextTokens`, counted with the counter in use. Each part says which lines it holds and how to ask for the
     next, so reading back a huge result never fills the context by itself. A single line longer than a part, such as
     minified JSON, comes in pieces, and `fromColumn` says where the next piece starts.
   - `context_search(query)` finds lines in everything that was compressed. With an empty query it lists the 50 most
     recent items and says how many there are in all.
4. **Keep the cache.** Providers bill a repeated prefix at a tenth of the price. A summary is always the same for
   the same result, and it compresses in blocks, so the prefix changes once per block and not on every turn.
5. **Old messages, with `CompressOldMessages`.** Old user and assistant messages are compressed in blocks of about
   16,000 characters. With a `MessageSummarizer`, a model writes a summary of each block once, and it is stored and
   reused on every later turn. When the summaries no longer fit in the limit, the oldest are merged in groups of 8.
   The original messages stay in the store, so search and restore still reach them.
6. **Recall, with `RecallLines`.** Before each call, the library searches the stored originals for the words of the
   last user message (BM25 ranking with light stemming) and adds the best lines to that message, each with the id of
   its block. The model gets the exact words without having to decide to search, and can restore the block behind a
   line if it needs more.
7. **Metrics.** OpenTelemetry counters and histograms under the meter `DotnetAgentContext`: tokens before and after,
   tokens saved, compressions, restores and searches, and `context.over_limit` for the requests that did not fit
   (see below). That counter has a tag `source`: `estimate` before sending, `reported` when the provider's figure
   comes back over. A request can count once with each.

Images count as 1,600 tokens each, whatever their size, which is about what a large image costs with the main
providers. PDF and audio attachments are not counted.

## What it guarantees

**Every request the model receives fits `MaxContextTokens` by the library's count, or it is signalled.**

When the usual compression is not enough, a last resort runs, in this order, and stops as soon as the history fits:

1. The recent tool results are compressed, except the newest.
2. With `CompressOldMessages`, the recent messages are compressed too, up to the user's last message, small blocks
   included.
3. The newest result is compressed, unless it is a part read back with `context_restore`. The model reads it back
   in parts.
4. Every result but the newest becomes one line with its id. Then the oldest rounds of tool calls are replaced by one
   note with the ids of their results and one id that gives the calls with their arguments.
5. With `CompressOldMessages`, one more pass over the conversation, now that the tool rounds no longer split it into
   small pieces. This pass makes stubs only and never calls the `MessageSummarizer`: the notes it works on change on
   every request, so a written summary would be paid for and not reused.

Nothing written is lost at any step: every original stays in the store, and every id the model sees leads to it with
`context_restore`, in parts if it is long. The one exception is images and files in old messages, which the last
resort replaces with a mark saying what was there. The price is the prompt cache and the store. These steps change
recent messages, so the requests where they act read less of the cache, and the store keeps a new copy of what they
compress each time.

What is never compressed: the instructions, the tool definitions, the user's last message, and the newest tool
result of the current turn when it is a part read back with `context_restore`. If they alone are over the limit, the
request goes over. Then:

- The counter `context.over_limit` goes up, with the tag `source` set to `estimate`.
- With `ThrowWhenOverLimit = true`, the library throws `ContextLimitExceededException` instead, with the figures,
  and sends nothing.
- If the model then reports more input tokens than the limit, the same counter goes up with `source` set to
  `reported`.

**Conversations fit only with `CompressOldMessages`.** Without it, user and assistant messages are never compressed,
so a long chat goes over the limit and is signalled.

**How it is checked.** Besides the unit tests, where each fix has a test that fails without it, 300 random
conversations run on every build, each from a fixed seed so a failure can be replayed. The limits and settings are
random, and a third of the conversations with `CompressOldMessages` have a model writing summaries. There are long
messages, images, rounds of up to 30 tool calls at once, results from empty to bigger than the limit, single lines
longer than a whole part, and the model reading back with `context_restore`. On every request the test checks
that the user's last message arrives whole and that every id the model sees is in the store. At the end it reads
back everything stored, part after part, and compares it with the original. With `CompressOldMessages` on, 17 of
3,788 requests went over the limit. In each of those, the instructions, the tools and the current turn took more than
nine tenths of the limit by themselves, and the test fails if that is not the case.

The count is the library's estimate, not the provider's tokenizer. See the limits below.

## The measurement

### Long conversations (MemoryAgentBench)

[MemoryAgentBench](https://huggingface.co/datasets/ai-hyz/MemoryAgentBench) joins LongMemEval chat histories into 5
long conversations of about 110 sessions and 530,000 tokens each, and asks 60 questions about each one, 300 in all.
That is how the library is meant to be used: a long chat where summaries written once serve every later question.

- **Models:** Claude Haiku 5.5 and OpenAI's gpt-6-luna. Each one answers and writes its own summaries. A Claude Haiku
  5.5 judge grades every answer.
- **Limit:** 48,000 tokens, blocks of 16,000 characters, the last 10 messages kept as they are.
- **Variants:**
  - `none`: the whole history, which fits in both models' window of about 1 million tokens.
  - `reducer`: Microsoft's `SummarizingChatReducer`, which keeps the newest messages and folds the rest into one
    summary, set to send about as much as the library.
  - `summary`: this library with `CompressOldMessages` and a `MessageSummarizer`.
  - `summary + recall`: the same, with `RecallLines = 20`. This is the setting the README recommends.

The targets, the predictions and every run are in [docs/summaries-plan.md](docs/summaries-plan.md), written before
each run. Costs include the summaries and the judge.

| Variant | Claude Haiku 5.5, right of 300 | Cost | gpt-6-luna, right of 300 | Cost | Median request |
|---|---|---|---|---|---|
| none | 136 | $9.84 | 152 | $2.60 | 331k to 531k tokens |
| reducer | 40 | $0.47 | not run | | 34k tokens |
| summary | 114 and 137 (two runs) | $0.84 | 178 and 167 (two runs) | $0.86 | 21k to 34k tokens |
| summary + recall | **176** and 164 (two runs) | $0.88 | **182** and 182 (two runs) | $0.82 | 21k to 27k tokens |

Paired on the same questions (exact McNemar test, ratio of right answers with a 95% bootstrap interval), with the last
run of each:

- **Summary and recall against the whole history:** on Claude Haiku 70 questions only the library got right and 30
  only the whole history, p = 0.0001, ratio 1.29 (1.14 to 1.47). On gpt-6-luna 64 against 34, p = 0.003, ratio 1.20
  (1.07 to 1.35).
- **Summary and recall against Microsoft's reducer** (Claude Haiku): 149 against 13, ratio 4.4.
- **On questions nobody looked at.** Recall was designed by looking at the 300 questions. To check that its gain is not
  tuned to them, it was run on the 200 LongMemEval questions that MemoryAgentBench does not use, built into 4
  conversations the same way ([bench/memory/lme-heldout.py](bench/memory/lme-heldout.py)), with Claude Haiku. Summary
  got 98 right and summary with recall 128: 52 against 22, p = 0.0006.

What this says:

- **Summaries with recall get more right than the whole history, on both model families,** by a fifth or more, at a
  third of the cost or less. With 530,000 tokens in front of it, the model often does not find the fact and says it
  does not know. The library puts the facts in a tenth of the space.
- **It is steady.** Two runs of each model gave 164 and 176 on Claude Haiku, 182 and 182 on gpt-6-luna.
- **Summaries alone are not steady.** The model writes each conversation's summaries once, and not the same way twice.
  A weak summary pulls down every question about that conversation. On Claude Haiku two runs gave 137 and 114, one
  about as good as the whole history and one worse. A rehearsal with no API call checked that the library sent the
  same requests in both runs: only the summaries differed. Recall uses the same summaries and does not suffer, because
  it brings back the original lines.
- **The gain is in single facts said once.** Over the 500 Claude Haiku questions, questions about something the user
  said went from 38 to 60 of 70 with recall, about something the assistant said from 22 to 51 of 56. Questions that
  need several sessions put together, a date worked out or an updated fact gain little. Recall finds lines, it does not
  reason across them.
- **Microsoft's reducer loses almost everything old.** It keeps no originals, and its summary, folded about 40 times,
  keeps few facts from the early sessions.

What it does not show:

- One benchmark of personal chat histories and two small models. Other uses were not measured this way.
- A Claude Haiku judge grades every answer. The scores cannot be compared with published MemoryAgentBench results,
  which use a GPT-4o judge.
- The 300 questions come from 5 conversations, and the summaries of one conversation affect all its questions, so the
  p values overstate the certainty somewhat. The two runs of each variant show how much a result moves.
- The questions of this benchmark name the fact they ask for, which suits a word search. A question that shares no
  words with its answer gets nothing from recall.
- The reducer ran with its default prompt. A tuned prompt would likely do better.

### Coding tasks

The same library also compresses old tool results inside an agent. That was measured on a small coding agent in .NET
([samples/AgentConsole](samples/AgentConsole)) with six tools, working on CourtBookings, a small ASP.NET Core
application. Claude Haiku 5.5, extended thinking off, a limit of 20,000 tokens, low on purpose. Pass or fail is decided
by hidden tests, not by the model.

Two tasks have long tool results on purpose, and the agent needs something from an early result later on: five bugs at
once with a test log of about 80,000 characters (06), and a price calculator from a 341-line price list with its rules
spread across the file (07). 3 runs per task and variant:

| Variant | Passed | Model calls per run | Files read again | Largest request | Mean cost per run |
|---|---|---|---|---|---|
| none, the whole history | 6 of 6 | 7 to 10 | 0 | 83k tokens | $0.013 |
| truncate, keep the newest that fit | 4 of 6 | 15 to 41 | 12 to 53 | 41k tokens | $0.051 |
| this library | 5 of 6 | 17 to 35 | 1 to 7 | 21k tokens | $0.043 |

What this says:

- **The library helps against truncation, which loses its way:** it forgets what it read and reads it again, once 53
  times. The library mostly read things back with a restore instead.
- **It does not beat sending everything** when the whole history fits in the model's window: that is cheaper and
  passed every run.
- **Its failure** was a rule in the middle of the price list that the agent left out, though it had read the whole
  file and could read it back. With 3 runs this cannot be told apart from a slip of the model.
- **On five short tasks** (01 to 05) every variant passed every run, and truncation was the cheapest. The library adds
  nothing there.

The predictions were written before the runs, in [docs/measurement-plan.md](docs/measurement-plan.md).

### Run it yourself

```powershell
# Check the coding tasks are fair, with no model: each one fails as given and passes with its reference solution.
./bench/verify-tasks.ps1

# Run the coding measurement. This calls the Anthropic API and costs money. Take the prices from the pricing page.
./bench/run.ps1 -Repetitions 3 -MaxContextTokens 20000 -Thinking off `
    -InputPerMTok 0.10 -CacheReadPerMTok 0.01 -CacheWritePerMTok 0.125 -OutputPerMTok 0.50 -BudgetUsd 1
```

The API key is read from a file into that process only (`-KeyFile`). The script stops starting new runs once the
budget is spent, and writes one CSV row per run to `bench/results`.

The long conversation run needs the Accurate_Retrieval file of MemoryAgentBench (from
huggingface.co/datasets/ai-hyz/MemoryAgentBench), turned into the format the program reads:

```powershell
python -I bench/memory/mab-convert.py <path>/Accurate_Retrieval-00000-of-00001.parquet mab.json

# Add -DryRun first: a stand-in for the API answers, so it shows what the run would send and cost, for free.
./bench/memory/run-mab.ps1 -Data mab.json -Out bench/results/mab.jsonl -Variants 'summary,recall,none' `
    -InputPerMTok 0.10 -CacheReadPerMTok 0.01 -CacheWritePerMTok 0.125 -OutputPerMTok 0.50 `
    -LongPromptFrom 100000 -LongPriceFactor 5 -BudgetUsd 12
```

Requests over 100,000 tokens are billed at a higher rate, so take that tier from the pricing page too. Only `none`
reaches it here.

To run it on OpenAI, add `-Provider openai -Model gpt-6-luna` and OpenAI's prices. The key is read from
`-OpenAIKeyFile`, and the judge stays Claude Haiku. gpt-6-luna bills prompts over 272,000 tokens at 2 times the input
price and 1.5 times the output price (`-LongPromptFrom 272000 -LongPriceFactor 2 -LongOutputFactor 1.5`). Projects
with data kept in Europe need `-Endpoint https://eu.api.openai.com/v1`, which costs 10% more.

## Limits

- **The search finds words, not meanings.** It ranks lines with BM25 and light stemming. A question worded
  differently from its answer is not found. Most memory systems add embeddings.
- **Summaries alone vary from run to run,** as the results show. Use them with recall.
- **The token count is an estimate.** It comes from characters and corrects itself with the usage the model reports,
  rising at once when a response shows more tokens than estimated and falling slowly. It only learns from responses,
  so a request that adds text denser in tokens than the history, such as code after prose, can go over by a few
  percent. In the coding runs, with an earlier version that followed the average, requests went up to 6.2% over the
  20,000 limit. In the long conversations, by 0.1% at most. If going over is not acceptable, set `MaxContextTokens` a
  little below the real limit, or plug in an exact `ITokenCounter`.
- **Restores can go round in circles.** A part read back is kept only while it is the newest result. If the model
  asks for several large results at once, or reads a part and then calls another tool near the limit, what it read
  can be compressed again, and it may ask for it again. Each restore costs a call, and nothing stops a model that
  keeps asking.
- **Hidden reasoning is not managed.** With extended thinking on, the model's reasoning blocks travel with the
  history inside the tool loop, and the library cannot see or compress them. The measurement turns thinking off for
  that reason.
- **Conversation messages are compressed only with `CompressOldMessages`.** It is off by default.
- **A restore can cost the cache.** `context_restore` brings back up to a quarter of the limit. If that takes the
  history over the limit again, one more block is compressed and that call does not read the cache.
- **Tool result summaries are mechanical.** They say what the result was and how long, not what it means. Only old
  messages get summaries written by a model.
- **Merged summaries lose detail.** When old summaries are merged to fit the limit, single facts are the first to go.
  Recall is what brings them back.

## Build and test

```
dotnet build
dotnet test
```

.NET 10. Tests use xUnit v3.

## License

MIT.
