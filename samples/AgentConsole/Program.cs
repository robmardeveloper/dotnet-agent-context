using System.Text.Json;
using AgentConsole;
using Anthropic;
using Anthropic.Models.Messages;
using Microsoft.Extensions.AI;

// Usage: AgentConsole --workspace <folder> --task <file> [--variant none|truncate|context] [--model <id>] [--out <file>]
// The Anthropic client reads the API key from the ANTHROPIC_API_KEY environment variable.
var arguments = Arguments.Parse(args);
var workspace = arguments.Required("workspace");
var task = File.ReadAllText(arguments.Required("task"));
var variant = Enum.Parse<Variant>(arguments.Optional("variant") ?? "context", ignoreCase: true);
var modelId = arguments.Optional("model") ?? "claude-haiku-5-5";
const int MaxOutputTokens = 8_192;

using var model = new AnthropicClient().AsIChatClient(modelId, MaxOutputTokens);

// Top-level cache control: Anthropic caches the request up to its last block, so each call reads the previous one.
var options = new ChatOptions
{
    RawRepresentationFactory = _ => new MessageCreateParams
    {
        Model = modelId,
        MaxTokens = MaxOutputTokens,
        Messages = [],
        CacheControl = new CacheControlEphemeral(),
    },
};

var result = await CodingAgent.RunAsync(model, workspace, task, variant, new AgentSettings(), options);
var json = JsonSerializer.Serialize(result, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });
if (arguments.Optional("out") is { } outFile)
{
    File.WriteAllText(outFile, json);
}

Console.WriteLine(json);
return result.Error is null ? 0 : 1;
