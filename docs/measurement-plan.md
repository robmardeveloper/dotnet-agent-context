# Measurement plan

This plan is written before the runs it describes. The predictions are left as they were written, so the results
can be compared with them.

## What the measurement has to show

The library claims two things:

1. it keeps an agent's context under a limit, and
2. the agent can still get back what was compressed, with `context_restore` and `context_search`, without
   running its tools again.

The baseline is plain truncation: keep the task and the newest messages that fit. Truncation also keeps the
context under the limit. The difference only shows when the agent needs something from an old, long tool result.
With truncation that result is gone, so the agent has to fetch it again (read the file again, run the tests again)
or work without it.

## What the first five tasks showed

Tasks 01 to 05, 3 repetitions each, a 20,000 token limit, extended thinking off:

| Variant | Passed | Largest request | Cost |
|---|---|---|---|
| none | 15 of 15 | 106.9k tokens | $0.091 |
| truncate | 15 of 15 | 20.2k tokens | $0.078 |
| context | 15 of 15 | 25k tokens | $0.109 |

All variants passed. Those tasks are short and never need an early result later, so truncation loses nothing
that matters. They do not have what the specification asks for: tool results that are long on purpose (test logs
and large files).

## Two new tasks

- **06-bad-merge.** Five independent bugs in five files and three projects (domain, application, API). The first
  test run returns one long log with every failure: about 80,000 characters, which the tool cuts to 60,000
  (about 15,000 tokens, most of the 20,000 token limit). The agent has to fix all five, and the log is the only
  list of what is broken.
- **07-price-list.** A price list of 341 lines (about 29,000 characters) with its rules written as comments at
  the top, in the middle and at the end of the file. The agent writes a calculator that follows them. The hidden
  tests check every rule: half hours, the time zone offset, the floodlight surcharge in the middle, and the
  rounding at the end.

Both are checked without any model by `bench/verify-tasks.ps1`: they fail as given and pass with the reference
solution.

## New counters

The sample agent now counts what it fetches again:

- **RepeatedReads:** reading a file it had already read and has not changed since.
- **RepeatedTestRuns:** running the tests with no change to any file since the previous run.

## Settings

Same as the first five tasks, so the results can be put together: Haiku, a 20,000 token limit, extended thinking
off, 3 variants, 3 repetitions. 18 runs, with the script stopping at $0.60.

## Predictions

| Task | Variant | Prediction |
|---|---|---|
| 06 | none | Passes. The largest request grows well over the limit. |
| 06 | truncate | Passes most times, with more repeated test runs: the first log is dropped before all five bugs are fixed. |
| 06 | context | Passes. Fewer repeated test runs than truncation, some restores or searches instead. |
| 07 | none | Passes. |
| 07 | truncate | The price list is dropped a few steps after it is read. Either the agent reads it again (repeated reads) or it misses a rule from the middle or the end of the file and a hidden test fails. |
| 07 | context | Passes. It gets the rules back with a search or a restore rather than a new read. |

Cost: the library is expected to cost more than truncation, as in the first five tasks. Compressing rewrites the
cached prefix, and truncation is cheap.

## What would make the comparison useless

- The variant without management fails the tasks. Then Haiku cannot do them and the comparison says nothing
  (specification, 7.1).
- No run goes over the limit. Then neither truncation nor the library ever acts.

Whatever comes out is published, including a result where the library does no better than truncation.
