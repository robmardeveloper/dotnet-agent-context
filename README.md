# dotnet-agent-context

Context management for AI agents in .NET, on top of Microsoft.Extensions.AI.

An agent that reads files and runs tests fills its context with long tool results. This library replaces old tool
results with a short summary and keeps the full text aside. If the model needs the detail again, it asks for it
with a tool. Nothing is lost for good.

It is one line in an `IChatClient` pipeline. It was measured against the simple alternative on real coding tasks,
and on long chat histories from LongMemEval. The results, good and bad, are below.

## Where the idea comes from

The idea is taken from [billion-context](https://github.com/ranxianglei/billion-context), a TypeScript proxy for
terminal agents. It compresses context in a way that can be undone and keeps the provider's prompt cache in mind.
No code is taken from it, only the idea.

What this project adds:

- **It runs inside a .NET application,** as a `DelegatingChatClient`. billion-context is a proxy in front of
  terminal agents.
- **It is measured on coding tasks.** billion-context was measured on long conversation benchmarks (LongMemEval
  and others), not on an agent that writes code. The two measurements answer different questions and their
  numbers cannot be compared. A small LongMemEval run is included too, with its own grader, so those numbers
  compare the variants with each other, not with billion-context's.

Context compression is not new. What is new here is having it as a .NET library that knows about tokens, tools and
caching, and measuring it on coding tasks.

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

For long chats, `CompressOldMessages = true` also compresses old user and assistant messages, in blocks of about
16,000 characters, and never the last `KeepRecentMessages` (20 by default). Tell the model in its instructions that
old messages are compressed and that it should search them before answering (see the LongMemEval results for why).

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
5. **Metrics.** OpenTelemetry counters and histograms under the meter `DotnetAgentContext`: tokens before and after,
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

### Long chat histories (LongMemEval)

The same three variants on 50 questions from LongMemEval (the cleaned `_s` set), each with a chat history of about
50 sessions and 167,000 tokens, and one question about something said in it. Same model, same 20,000 token limit.
`context` compresses old messages (`CompressOldMessages`). A model grades each answer with prompts that follow the
official LongMemEval grader. The plan, the checks done before the run and the full results are in
[docs/memory-plan.md](docs/memory-plan.md).

| Variant | Correct | Cost for 50 questions |
|---|---|---|
| none | 32 of 50 (64%) | $0.84 |
| truncate | 10 of 50 (20%) | $0.10 |
| context | 21 of 50 (42%) | $0.12 |

What this says:

- **The library keeps about two thirds of what the whole history gets right, at a seventh of the cost.**
  Truncation keeps a third. On 14 questions only the library was right, on 3 only truncation.
- **The model has to search, and it did not always do it.** On 13 questions it answered without searching, although
  its instructions said to, and got 11 of them wrong. When it searched, it was right on 51%.
- **Counting across sessions is the weak point: 1 of 12.** The model finds one mention and stops looking.

50 questions, one run each: the differences above are large enough to show, small ones would not be. The run cost
$1.06.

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

The LongMemEval run needs `longmemeval_s_cleaned.json` (277 MB, from huggingface.co/datasets/xiaowu0162/longmemeval-cleaned):

```powershell
./bench/memory/run-memory.ps1 -Data <path>/longmemeval_s_cleaned.json -Out bench/results/memory.jsonl `
    -InputPerMTok 0.10 -CacheReadPerMTok 0.01 -CacheWritePerMTok 0.125 -OutputPerMTok 0.50 -BudgetUsd 1.5
```

## Limits

- **A single result bigger than the limit stays.** The newest results are never compressed, because the model is
  using them. In task 06 one test log was about 34,000 tokens, more than the whole 20,000 token limit. So requests
  went over the limit with the library (up to 53k) and with truncation (up to 41k). Logs full of paths take about
  1.8 characters per token, not 4, so the estimate also falls short until it calibrates.
- **Hidden reasoning is not managed.** With extended thinking on, the model's reasoning blocks travel with the
  history inside the tool loop, about 1,100 tokens each, and the library cannot see or compress them. The
  measurement turns thinking off for that reason.
- **Conversation messages are compressed only with `CompressOldMessages`.** It is off by default.
- **The search finds words, not meanings.** It looks for the exact phrase, then for lines with all its words. Most
  memory systems use embeddings.
- **A restore can cost the cache.** `context_restore` brings back a whole block. If that takes the history over the
  limit again, one more block is compressed and that call does not read the cache.
- **Small results are not compressed.** Below `MinToolResultTokens` (500 by default) a summary would save little.
- **The summary is mechanical.** It says what the result was and how long, not what it means. Summaries written by
  a model are a possible next step.
- **On short tasks, truncation is enough** and cheaper, as the results show.

## Build and test

```
dotnet build
dotnet test
```

.NET 10. Tests use xUnit v3.

## License

MIT.
