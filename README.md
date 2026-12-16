# dotnet-agent-context

Context management for AI agents in .NET, on top of Microsoft.Extensions.AI.

An agent that reads files and runs tests fills its context with long tool results. This library replaces old tool
results with a short summary and keeps the full text aside. If the model needs the detail again, it asks for it
with a tool. Nothing is lost for good.

It is one line in an `IChatClient` pipeline. It was measured against the simple alternatives on real coding tasks,
and on long conversations from MemoryAgentBench and LongMemEval. The results, good and bad, are below.

## Where the idea comes from

The idea is taken from [billion-context](https://github.com/ranxianglei/billion-context), a TypeScript proxy for
terminal agents. It compresses context in a way that can be undone and keeps the provider's prompt cache in mind.
No code is taken from it, only the idea.

What this project adds:

- **It runs inside a .NET application,** as a `DelegatingChatClient`. billion-context is a proxy in front of
  terminal agents.
- **It is measured on coding tasks** as well as on long conversations. billion-context was measured on long
  conversation benchmarks, not on an agent that writes code. The long conversation runs here use their own judge
  model, so they compare the variants with each other, not with billion-context's numbers.
- **Recall.** Before each answer, the library can search what was compressed for the words of the question and put
  the best lines in front of the model, so it does not have to decide to search.

Context compression is not new. What is new here is having it as a .NET library that knows about tokens, tools and
caching, and measuring it on coding tasks and long conversations.

## How to use it

```csharp
var context = new ContextManagementOptions
{
    MaxContextTokens = 60_000,      // above this, old tool results are compressed
    CompressInBlocksOf = 10_000,    // how far below the limit each compression goes
    KeepRecentToolResults = 3,      // the newest results are never touched
};

IChatClient client = new ChatClientBuilder(model)
    .UseFunctionInvocation(configure: f => f.AdditionalTools = [.. context.Tools])
    .UseContextManagement(context)
    .Build();
```

**The order matters.** In a `ChatClientBuilder` the first thing added is the outermost. Context management goes
after `UseFunctionInvocation`, so it sees every round trip of the tool loop, which is where the results pile up.
The other way round it would only see the first call of each turn. A test checks this.

`context.Tools` are the two tools the model uses to get things back. The context layer adds them to every
request, and the tool loop has to know them to run them.

For long chats, compress old messages too, have a model summarize them and turn recall on:

```csharp
var context = new ContextManagementOptions
{
    MaxContextTokens = 48_000,
    CompressOldMessages = true,      // old user and assistant messages, in blocks of about 16,000 characters
    MessageSummarizer = model,       // a small, cheap model is enough. Without it, a block becomes a short stub
    RecallLines = 20,                // before each answer, add the 20 stored lines that best match the question
};
```

The last `KeepRecentMessages` (20 by default) are never compressed. Tell the model in its instructions that older
messages are summaries and that it should search before saying it does not know. The long conversation results below
show what each of these settings is worth.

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
   - `context_restore(id)` returns the full text.
   - `context_search(query)` finds lines in everything that was compressed.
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
   tokens saved, compressions, restores and searches.

## The measurement

### Setup

- **Agent:** a small coding agent in .NET ([samples/AgentConsole](samples/AgentConsole)) with six tools: list,
  read, search, replace, write files and run the tests.
- **Code base:** CourtBookings, a small ASP.NET Core application with unit, integration and architecture tests.
- **Model:** Claude Haiku 5.5, with extended thinking off (see the limits for why).
- **Limit:** 20,000 tokens, low on purpose, so the context handling has to act on short tasks.
- **Variants:**
  - `none`: no management, the whole history goes every time.
  - `truncate`: keep the task and the newest messages that fit in the limit, drop the rest for good.
  - `context`: this library.
- **Pass or fail:** decided by a script, not by the model. After the agent stops, hidden tests are copied in and
  the whole test suite must pass.
- **Repetitions:** 3 per task and variant.

Why truncation and not Microsoft's `MessageCountingChatReducer`: that reducer drops every tool call and tool result,
so inside an agent the model would never see what its tools returned. Truncation by tokens is the fair simple
alternative, with the same limit and the same token estimate as the library.

### Seven tasks

| Task | What the agent has to do |
|---|---|
| 01 | Fix a failing unit test (overlapping bookings). |
| 02 | Fix a bug a user reports (cancellation penalty). |
| 03 | Fix a failing integration test (status code). |
| 04 | Add a rule (opening hours) with a new error, texts in two languages and tests. |
| 05 | Add a rule (at most 3 upcoming bookings) without breaking any repository. |
| 06 | Five bugs in five files at once. The first test run returns a log of about 80,000 characters. |
| 07 | Write a price calculator from a 341-line price list, with its rules spread across the file. |

Tasks 01 to 05 are short. Tasks 06 and 07 have long tool results on purpose, and the agent needs something from an
early result later on.

### Results

Short tasks (01 to 05), 15 runs per variant:

| Variant | Passed | Largest request | Mean cost per run |
|---|---|---|---|
| none | 15 of 15 | 107k tokens | $0.0061 |
| truncate | 15 of 15 | 20k tokens | $0.0052 |
| context | 15 of 15 | 25k tokens | $0.0073 |

Long tool results (06 and 07), 6 runs per variant:

| Variant | Passed | Model calls per run | Files read again | Test runs with nothing changed | Mean cost per run |
|---|---|---|---|---|---|
| none | 6 of 6 | 7 to 10 | 0 | 0 | $0.0133 |
| truncate | 4 of 6 | 15 to 41 | 12 to 53 | 0 to 12 | $0.0512 |
| context | 6 of 6 | 11 to 25 | 1 to 8 | 0 | $0.0362 |

What this says:

- **On short tasks the library adds nothing.** Truncation passes as often and costs less. The agent never needs
  anything old, so dropping it is fine, and every compression rewrites the cached prefix.
- **When the agent needs an old result, truncation loses its way.** It forgets what it already read and fetches it
  again. In one run it ran the tests 15 times, 12 of them with nothing changed. In task 07 it failed 2 of 3 runs:
  once it kept reading the price list until it ran out of steps, and once its own tests forgot the rounding rule
  from the end of the file.
- **The library passed every run.** It asked for 1 to 5 restores or searches per run instead of repeating work,
  and on these two tasks it cost less than truncation.
- **No management at all is the cheapest,** as long as the whole history fits in the model's window. Requests
  reached 107k tokens. With a smaller window, that stops working.

The sample is small: 3 runs per task and variant. The tables give totals and ranges, and they are a signal, not a
proof. The predictions were written before the runs, in [docs/measurement-plan.md](docs/measurement-plan.md),
with what turned out right and wrong. The runs in these tables cost $0.88 in total.

### Long conversations (MemoryAgentBench)

[MemoryAgentBench](https://huggingface.co/datasets/ai-hyz/MemoryAgentBench) joins LongMemEval chat histories into 5
long conversations of about 110 sessions and 530,000 tokens each, and asks 60 questions about each one, 300 in all.
That is how the library is meant to be used: a long chat where summaries written once serve every later question.

- **Model:** Claude Haiku 5.5, which also writes the summaries, and then OpenAI's gpt-6-luna (below). A Claude Haiku
  5.5 judge grades each answer.
- **Limit:** 48,000 tokens, blocks of 16,000 characters, the last 10 messages kept as they are.
- **Variants:**
  - `none`: the whole history, which fits in the model's 1 million token window.
  - `reducer`: Microsoft's `SummarizingChatReducer`, which keeps the newest messages and folds the rest into one
    summary, set to send about as much as `summary`.
  - `summary`: this library with `CompressOldMessages` and a `MessageSummarizer`.
  - `summary + recall`: the same, with `RecallLines = 20`.

The targets, the predictions and every run are in [docs/summaries-plan.md](docs/summaries-plan.md), written before
each run.

| Variant | Right, of 300 | Median request | Largest request | Cost, summaries and judge included |
|---|---|---|---|---|
| none | 136 | 531k tokens | 575k tokens | $9.84 |
| reducer | 40 | 34k tokens | 40k tokens | $0.79 |
| summary | 137 | 34k tokens | 48k tokens | $1.54 |
| summary + recall | **164** | 27k tokens | 48k tokens | $1.56 |

Paired on the same questions (exact McNemar test, ratio of right answers with a 95% bootstrap interval):

- **Recall against summary:** 63 questions only recall got right, 36 only summary. p = 0.009, ratio 1.20 (1.05 to
  1.36).
- **Recall against the whole history:** 63 against 35. p = 0.006, ratio 1.21 (1.06 to 1.38), at a sixth of the cost.
- **Summary against the reducer:** 103 against 6. p < 0.001, ratio 3.42.

**On questions nobody looked at.** Recall was designed by looking at those 300 questions. To check that its gain is
not tuned to them, it was measured again on the 200 LongMemEval questions that MemoryAgentBench does not use, built
into 4 conversations the same way ([bench/memory/lme-heldout.py](bench/memory/lme-heldout.py)). Summary got 98 right
and recall 128: 52 against 22, p = 0.0006, ratio 1.31 (1.13 to 1.53). That run cost $1.07. The 500 questions
together: 292 against 235, p = 0.00002, ratio 1.24 (1.13 to 1.37).

**On another model family.** To check that the gain is not a Claude Haiku habit, the same 300 questions were run with
OpenAI's gpt-6-luna answering and writing the summaries, with the same settings and the same Claude Haiku judge. That
run cost $4.07.

| Variant | Right, of 300 | Median request | Largest request | Cost, summaries and judge included |
|---|---|---|---|---|
| none | 152 | 331k tokens | 360k tokens | $2.60 |
| summary | 167 | 21k tokens | 54k tokens | $0.85 |
| summary + recall | **182** | 21k tokens | 47k tokens | $0.86 |

- **Recall against the whole history:** 58 against 28. p = 0.002, ratio 1.20 (1.08 to 1.34), at a third of the cost.
  The same gain as with Claude Haiku.
- **Summary against the whole history:** 50 against 35. p = 0.13, ratio 1.10 (0.98 to 1.23). At least as good.
- **Recall against summary:** 43 against 28. p = 0.096, ratio 1.09 (0.99 to 1.20). Better, but not by enough to rule
  out chance. gpt-6-luna already does well with the summaries alone (167, against 137 for Claude Haiku), so recall
  has less to win back.

What this says:

- **On both model families, summaries with recall get more right than the whole history,** by a fifth, at a third of
  the cost or less.
- **Summaries keep what the whole history gets right, at a sixth of the cost.** With 530,000 tokens in front of it,
  the model often does not find the fact and says it does not know. The summaries put the facts in a tenth of the
  space.
- **With Claude Haiku, recall adds about a fifth more right answers** on top of that, and the gain held on the new
  questions. With gpt-6-luna it adds less, and the difference could be chance.
- **The gain is in single facts said once.** Over the 500 questions: questions about something the user said went
  from 38 to 60 of 70, about something the assistant said from 22 to 51 of 56. Questions that need several sessions
  put together (51 to 56 of 133), a date worked out (61 to 59 of 133) or an updated fact (53 to 53 of 78) gain
  little. Recall finds lines, it does not reason across them.
- **Microsoft's reducer loses almost everything old.** It keeps no originals, and its summary, folded about 40 times,
  keeps few facts from the early sessions.

What it does not show:

- One benchmark of personal chat histories, 300 questions (500 with Claude Haiku), and two small models. Other uses,
  such as long coding sessions, were not measured this way.
- A Claude Haiku judge grades every answer. The scores cannot be compared with published MemoryAgentBench results,
  which use a GPT-4o judge.
- One `summary` request reached 54,000 tokens, above the 48,000 limit. The model had asked for many searches at once,
  and the library kept all those recent results whole. Now recent results are compressed too when the history does
  not fit, except the newest (see Limits). The numbers above were measured before that change.
- The questions of this benchmark name the fact they ask for, which suits a word search. A question that shares no
  words with its answer gets nothing from recall.
- The reducer ran with its default prompt. A tuned prompt would likely do better.

### Run it yourself

```powershell
# Check the tasks are fair, with no model: each one fails as given and passes with its reference solution.
./bench/verify-tasks.ps1

# Run the measurement. This calls the Anthropic API and costs money. Take the prices from the pricing page.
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

- **What can still go over the limit.** The library keeps the last `KeepRecentToolResults` results whole, because
  the model is using them. When that does not fit, they are compressed too, oldest first, except the newest one. So
  a request goes over the limit only when what cannot be compressed is bigger than the limit: the newest result, the
  last `KeepRecentMessages` messages and the summaries themselves (12 lines of each result, so dozens of large
  results in one turn can still fill it). In task 06 one test log was about 34,000 tokens, more than the whole 20,000 token limit. So
  requests went over the limit with the library (up to 53k) and with truncation (up to 41k). Logs full of paths take
  about 1.8 characters per token, not 4, so the estimate also falls short until it calibrates.
- **Many tools at once can loop.** If the model asks for several large results in one round and they do not fit,
  all but the newest reach it as summaries. It can restore them one by one, at the cost of more calls.
- **Hidden reasoning is not managed.** With extended thinking on, the model's reasoning blocks travel with the
  history inside the tool loop, about 1,100 tokens each, and the library cannot see or compress them. The
  measurement turns thinking off for that reason.
- **Conversation messages are compressed only with `CompressOldMessages`.** It is off by default.
- **The search finds words, not meanings.** It ranks lines with BM25 and light stemming. A question worded
  differently from its answer is not found. Most memory systems add embeddings.
- **The token count is an estimate.** It comes from characters and corrects itself with the usage the model reports,
  and recalled lines are added after it. In the long conversation runs, 4 requests of 500 went over the 48,000 limit,
  the largest by 2.4%. If going over by a few percent is not acceptable, set `MaxContextTokens` a little below the
  real limit, or plug in an exact `ITokenCounter`.
- **A restore can cost the cache.** `context_restore` brings back a whole block. If that takes the history over the
  limit again, one more block is compressed and that call does not read the cache.
- **Small results are not compressed.** Below `MinToolResultTokens` (500 by default) a summary would save little.
- **Tool result summaries are mechanical.** They say what the result was and how long, not what it means. Only old
  messages get summaries written by a model.
- **Merged summaries lose detail.** When old summaries are merged to fit the limit, single facts are the first to go.
  Recall is what brings them back.
- **On short tasks, truncation is enough** and cheaper, as the results show.

## Build and test

```
dotnet build
dotnet test
```

.NET 10. Tests use xUnit v3.

## License

MIT.
