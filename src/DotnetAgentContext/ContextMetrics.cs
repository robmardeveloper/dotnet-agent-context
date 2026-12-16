using System.Diagnostics.Metrics;

namespace DotnetAgentContext;

/// <summary>
/// OpenTelemetry metrics, published with <see cref="System.Diagnostics.Metrics"/>. Listen to the meter named
/// <see cref="MeterName"/>, for example with <c>AddMeter("DotnetAgentContext")</c> in the OpenTelemetry SDK.
/// </summary>
public sealed class ContextMetrics : IDisposable
{
    /// <summary>The name of the meter.</summary>
    public const string MeterName = "DotnetAgentContext";

    private readonly Histogram<int> tokensBefore;
    private readonly Histogram<int> tokensAfter;
    private readonly Counter<long> tokensSaved;
    private readonly Counter<long> compressions;
    private readonly Counter<long> restores;
    private readonly Counter<long> searches;
    private readonly Counter<long> summaries;
    private readonly Counter<long> recalled;
    private readonly Counter<long> overLimit;

    /// <summary>Creates the instruments, on a meter from <paramref name="meterFactory"/> if there is one.</summary>
    public ContextMetrics(IMeterFactory? meterFactory = null)
    {
        Meter = meterFactory?.Create(MeterName) ?? new Meter(MeterName);
        tokensBefore = Meter.CreateHistogram<int>("context.request.tokens.before", "{token}", "Estimated tokens of the history as the caller sent it.");
        tokensAfter = Meter.CreateHistogram<int>("context.request.tokens.after", "{token}", "Estimated tokens of the history sent to the model.");
        tokensSaved = Meter.CreateCounter<long>("context.tokens.saved", "{token}", "Estimated tokens taken out of requests by compression.");
        compressions = Meter.CreateCounter<long>("context.compressions", "{result}", "Tool results compressed for the first time.");
        restores = Meter.CreateCounter<long>("context.restores", "{call}", "Calls to context_restore. Tag found says if the id existed.");
        searches = Meter.CreateCounter<long>("context.searches", "{call}", "Calls to context_search.");
        summaries = Meter.CreateCounter<long>("context.summaries", "{block}", "Blocks of old messages sent to the summarizer. Tag ok says if a summary came back and was used.");
        overLimit = Meter.CreateCounter<long>("context.over_limit", "{request}", "Requests over MaxContextTokens. Tag source is estimate (counted before sending, after every compression) or reported (the input tokens the provider reported).");
        recalled = Meter.CreateCounter<long>("context.recalled.lines", "{line}", "Lines of compressed text added to the user's last message by RecallLines.");
    }

    /// <summary>The meter the instruments belong to.</summary>
    public Meter Meter { get; }

    internal void Compacted(Compaction compaction)
    {
        tokensBefore.Record(compaction.TokensBefore);
        tokensAfter.Record(compaction.TokensAfter);
        if (compaction.TokensBefore > compaction.TokensAfter)
        {
            tokensSaved.Add(compaction.TokensBefore - compaction.TokensAfter);
        }

        if (compaction.NewlyCompressed > 0)
        {
            compressions.Add(compaction.NewlyCompressed);
        }
    }

    internal void Restored(bool found) => restores.Add(1, new KeyValuePair<string, object?>("found", found));

    internal void OverLimit(string source) => overLimit.Add(1, new KeyValuePair<string, object?>("source", source));

    internal void Searched() => searches.Add(1);

    internal void Recalled(int lines) => recalled.Add(lines);

    internal void Summarized() => summaries.Add(1, new KeyValuePair<string, object?>("ok", true));

    internal void SummaryFailed() => summaries.Add(1, new KeyValuePair<string, object?>("ok", false));

    /// <inheritdoc />
    public void Dispose() => Meter.Dispose();
}
