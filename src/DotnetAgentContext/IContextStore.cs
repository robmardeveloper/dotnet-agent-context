using System.Collections.Concurrent;

namespace DotnetAgentContext;

/// <summary>
/// A tool result, or the long arguments of a tool call, taken out of the context and kept whole so the model can ask
/// for it back.
/// </summary>
/// <param name="Id">The short id the model sees in the summary, for example <c>ctx-3f9a1c2b</c>.</param>
/// <param name="ToolName">The tool that produced the result, or that was called with the arguments.</param>
/// <param name="Original">The full text of the result, or the arguments as plain text, one section per argument.</param>
/// <param name="Summary">The text that replaced it in the conversation. Reused word for word on every request.</param>
public sealed record CompressedResult(string Id, string ToolName, string Original, string Summary);

/// <summary>Where compressed tool results are kept.</summary>
public interface IContextStore
{
    /// <summary>The result with this id, or null if there is none.</summary>
    CompressedResult? Find(string id);

    /// <summary>Keeps a result. Saving the same id again replaces it.</summary>
    void Save(CompressedResult result);

    /// <summary>Every result kept so far, oldest first.</summary>
    IReadOnlyList<CompressedResult> All();
}

/// <summary>Keeps compressed results in memory for the life of the process. Thread safe.</summary>
public sealed class InMemoryContextStore : IContextStore
{
    private readonly ConcurrentDictionary<string, (long Order, CompressedResult Result)> results = new();
    private long order;

    /// <inheritdoc />
    public CompressedResult? Find(string id) => results.TryGetValue(id, out var entry) ? entry.Result : null;

    /// <inheritdoc />
    public void Save(CompressedResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var next = Interlocked.Increment(ref order);
        results.AddOrUpdate(result.Id, (next, result), (_, existing) => (existing.Order, result));
    }

    /// <inheritdoc />
    public IReadOnlyList<CompressedResult> All() =>
        [.. results.Values.OrderBy(entry => entry.Order).Select(entry => entry.Result)];
}
