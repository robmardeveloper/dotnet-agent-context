using System.ClientModel;
using System.ClientModel.Primitives;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using AgentConsole;
using Microsoft.Extensions.AI;
using OpenAI.Responses;

namespace MemoryBench;

/// <summary>
/// The answering model on OpenAI's Responses API, to check the results on a second model family. The library is the
/// same. Only the bench talks to another provider.
/// </summary>
internal static class OpenAIBench
{
    public static IChatClient Create(string modelId, string endpoint)
    {
        var key = Environment.GetEnvironmentVariable("OPENAI_API_KEY")
            ?? throw new InvalidOperationException("OPENAI_API_KEY is not set.");
        var http = new HttpClient(new OpenAIRequestHandler(new HttpClientHandler())) { Timeout = TimeSpan.FromMinutes(10) };
#pragma warning disable OPENAI001 // The Responses client is marked experimental in this SDK version.
        var client = new ResponsesClient(new ApiKeyCredential(key), new ResponsesClientOptions
        {
            Endpoint = new Uri(endpoint),
            Transport = new HttpClientPipelineTransport(http),
            NetworkTimeout = TimeSpan.FromMinutes(10),
        });
        return new CacheWriteCounter(client.AsIChatClient(modelId));
#pragma warning restore OPENAI001
    }
}

/// <summary>
/// Shapes each request the way the Claude Haiku runs were shaped, and keeps the cache writes the API reports.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Reasoning off (effort "none"), as thinking was off for Claude Haiku. Nothing is stored at OpenAI.</item>
/// <item>A request with a question gets an explicit cache breakpoint on the last user message before it, so the
/// history is written once and read by every later question. The default implicit breakpoint at the end stays, so the
/// rounds of a tool loop read each other. Without the explicit one, a new question does not read the history.</item>
/// <item>A request with no question (a summary) is sent once, so it uses no cache at all and pays no write.</item>
/// <item>The SDK does not pass on <c>cache_write_tokens</c>, so it is read here, by response id.</item>
/// </list>
/// </remarks>
internal sealed class OpenAIRequestHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    public static readonly ConcurrentDictionary<string, long> Writes = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Content is null || request.RequestUri?.AbsolutePath.EndsWith("/responses", StringComparison.Ordinal) != true)
        {
            return await base.SendAsync(request, cancellationToken);
        }

        var body = JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken))!.AsObject();
        Shape(body);
        request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

        var response = await base.SendAsync(request, cancellationToken);
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        if (response.IsSuccessStatusCode && JsonNode.Parse(text) is JsonObject reply
            && (string?)reply["id"] is { } id
            && reply["usage"]?["input_tokens_details"]?["cache_write_tokens"] is JsonValue written)
        {
            Writes[id] = written.GetValue<long>();
        }

        var copy = new StringContent(text, Encoding.UTF8, "application/json");
        response.Content = copy;
        return response;
    }

    internal static void Shape(JsonObject body)
    {
        body["reasoning"] = new JsonObject { ["effort"] = "none" };
        body["store"] = false;
        body.Remove("temperature");

        if (body["input"] is not JsonArray input)
        {
            return;
        }

        var question = -1;
        for (var i = input.Count - 1; i >= 0; i--)
        {
            if (IsUser(input[i]) && TextOf(input[i]!).StartsWith(CacheBreakpointHandler.QuestionMark, StringComparison.Ordinal))
            {
                question = i;
                break;
            }
        }

        var before = -1;
        for (var i = question - 1; i >= 0; i--)
        {
            if (IsUser(input[i]))
            {
                before = i;
                break;
            }
        }

        if (question < 0 || before < 0)
        {
            body["prompt_cache_options"] = new JsonObject { ["mode"] = "explicit" };
            return;
        }

        var message = input[before]!;
        if (message["content"] is JsonValue plain)
        {
            message["content"] = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = (string?)plain });
        }

        if (message["content"] is JsonArray { Count: > 0 } parts)
        {
            parts[^1]!["prompt_cache_breakpoint"] = new JsonObject { ["mode"] = "explicit" };
        }
    }

    private static bool IsUser(JsonNode? item) =>
        (string?)item?["role"] == "user" && ((string?)item["type"] ?? "message") == "message";

    private static string TextOf(JsonNode message) => message["content"] switch
    {
        JsonValue value => (string?)value ?? "",
        JsonArray parts => parts.FirstOrDefault(p => (string?)p?["type"] == "input_text")?["text"]?.GetValue<string>() ?? "",
        _ => "",
    };
}

/// <summary>Puts the cache writes the handler read back into the usage, where the tally prices them.</summary>
internal sealed class CacheWriteCounter(IChatClient inner) : DelegatingChatClient(inner)
{
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var response = await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        if (response.ResponseId is { } id && OpenAIRequestHandler.Writes.TryRemove(id, out var written) && response.Usage is { } usage)
        {
            usage.AdditionalCounts ??= [];
            usage.AdditionalCounts[UsageTally.CacheWriteKey] = written;
        }

        return response;
    }
}
