using System.Text.Json;
using AgentConsole;
using Anthropic;
using Anthropic.Models.Messages;
using Microsoft.Extensions.AI;

// Usage: AgentConsole --workspace <folder> --task <file> [--variant none|truncate|context] [--model <id>] [--max-context <tokens>] [--thinking on|off] [--out <file>]
// The Anthropic client reads the API key from the ANTHROPIC_API_KEY environment variable.
var arguments = Arguments.Parse(args);
var workspace = arguments.Required("workspace");
var task = File.ReadAllText(arguments.Required("task"));
var variant = Enum.Parse<Variant>(arguments.Optional("variant") ?? "context", ignoreCase: true);
var modelId = arguments.Optional("model") ?? "claude-haiku-5-5";
var settings = new AgentSettings();
if (arguments.Optional("max-context") is { } maxContext)
{
    // Each compression goes a quarter of the limit below it, the same ratio as the defaults (30k and 8k).
    var limit = int.Parse(maxContext, System.Globalization.CultureInfo.InvariantCulture);
    settings = settings with { MaxContextTokens = limit, CompressInBlocksOf = limit / 4 };
}
// Off turns extended thinking off. The bench uses it to measure only what the library manages: with thinking on,
// the model's earlier reasoning blocks are also sent back during the tool loop, and the library does not touch them.
var thinking = !string.Equals(arguments.Optional("thinking"), "off", StringComparison.OrdinalIgnoreCase);
const int MaxOutputTokens = 8_192;

using var model = new AnthropicClient().AsIChatClient(modelId, MaxOutputTokens);

// Top-level cache control: Anthropic caches the request up to its last block, so each call reads the previous one.
var options = new ChatOptions
{
    RawRepresentationFactory = _ => thinking
        ? new MessageCreateParams
        {
            Model = modelId,
            MaxTokens = MaxOutputTokens,
            Messages = [],
            CacheControl = new CacheControlEphemeral(),
        }
        : new MessageCreateParams
        {
            Model = modelId,
            MaxTokens = MaxOutputTokens,
            Messages = [],
            CacheControl = new CacheControlEphemeral(),
            Thinking = new ThinkingConfigDisabled(),
        },
};

var result = await CodingAgent.RunAsync(model, workspace, task, variant, settings, options);
var json = JsonSerializer.Serialize(result, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });
if (arguments.Optional("out") is { } outFile)
{
    File.WriteAllText(outFile, json);
}

Console.WriteLine(json);
return result.Error is null ? 0 : 1;
