# How dotnet-agent-context works

The short version is in the [README](../README.md). This is the detail: what happens on each call, what the library guarantees and how that is checked.

## What happens on each call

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

The count is the library's estimate, not the provider's tokenizer. See the limits in the [README](../README.md#limits).
