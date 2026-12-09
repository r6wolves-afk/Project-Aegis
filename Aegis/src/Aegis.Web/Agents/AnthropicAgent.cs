using System.Text.Json;

namespace Aegis.Web.Agents;

// Talks to the Anthropic Messages API (Claude). The HttpClient must already carry the base address
// (https://api.anthropic.com/v1/) plus the x-api-key and anthropic-version headers; this class never sees the key.
//
// The shared ChatAgent loop keeps history in Chat Completions shape (role, content, tool_calls, role "tool").
// This class translates that history into Anthropic's content blocks on every request and translates the
// reply back, so Claude plays under exactly the same loop, budget and history rules as the other models.
public class AnthropicAgent(HttpClient httpClient, string model, string systemPrompt, int maxTokens = 1024,
    double? temperature = null) : ChatAgent(systemPrompt)
{
    public override string ModelLabel => $"anthropic/{model}";

    protected override async Task<JsonElement> SendAsync(IReadOnlyList<JsonElement> messages, IReadOnlyList<AgentTool> tools,
        bool toolsAllowed, CancellationToken cancellationToken)
    {
        // Anthropic takes the system prompt as a top-level field, not as a message.
        var system = string.Join("\n\n", messages
            .Where(message => Role(message) == "system")
            .Select(message => message.GetProperty("content").GetString()));
        var request = new Dictionary<string, object>
        {
            ["model"] = model,
            ["max_tokens"] = maxTokens,
            ["system"] = system,
            ["messages"] = ToAnthropicMessages(messages),
        };

        if (tools.Count > 0)
        {
            // Same as OpenAI: keep the tool list stable and switch tools off with tool_choice once the budget is spent.
            request["tools"] = tools.Select(tool => new
            {
                name = tool.Name,
                description = tool.Description,
                input_schema = tool.Parameters,
            });
            request["tool_choice"] = new { type = toolsAllowed ? "auto" : "none" };
        }

        if (temperature is not null)
        {
            request["temperature"] = temperature.Value;
        }

        var responseJson = await PostJsonWithRetriesAsync(httpClient, "messages", JsonSerializer.Serialize(request),
            $"Anthropic (model '{model}')", cancellationToken);
        return ReadAssistantMessage(responseJson);
    }

    protected override JsonElement CreateToolResultMessage(ToolCall call, string result) =>
        Serialize(new { role = "tool", tool_call_id = call.Id ?? "", content = result });

    // Convert the shared history into Anthropic messages:
    //   assistant tool_calls -> tool_use blocks
    //   role "tool"          -> tool_result blocks inside a user message
    // Back-to-back messages with the same role are merged, so all results for one assistant turn arrive together.
    private static List<object> ToAnthropicMessages(IReadOnlyList<JsonElement> messages)
    {
        var converted = new List<(string Role, List<object> Blocks)>();
        foreach (var message in messages)
        {
            var role = Role(message);
            List<object> blocks;
            if (role == "system")
            {
                continue;
            }
            else if (role == "tool")
            {
                role = "user";
                blocks = [new
                {
                    type = "tool_result",
                    tool_use_id = message.GetProperty("tool_call_id").GetString(),
                    content = message.GetProperty("content").GetString(),
                }];
            }
            else
            {
                blocks = [];
                var text = message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String
                    ? content.GetString()
                    : null;
                if (!string.IsNullOrWhiteSpace(text))
                {
                    blocks.Add(new { type = "text", text });
                }

                if (message.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
                {
                    foreach (var call in toolCalls.EnumerateArray())
                    {
                        var function = call.GetProperty("function");
                        blocks.Add(new
                        {
                            type = "tool_use",
                            id = call.GetProperty("id").GetString(),
                            name = function.GetProperty("name").GetString(),
                            input = ReadInput(function),
                        });
                    }
                }

                // Anthropic rejects empty or whitespace-only messages.
                if (blocks.Count == 0)
                {
                    blocks.Add(new { type = "text", text = "(no response)" });
                }
            }

            if (converted.Count > 0 && converted[^1].Role == role)
            {
                converted[^1].Blocks.AddRange(blocks);
            }
            else
            {
                converted.Add((role, blocks));
            }
        }

        return converted.Select(message => (object)new { role = message.Role, content = message.Blocks }).ToList();
    }

    // Turn Claude's content blocks back into the shared shape: text joined into content, tool_use into tool_calls.
    private static JsonElement ReadAssistantMessage(string responseJson)
    {
        using var document = JsonDocument.Parse(responseJson);
        if (!document.RootElement.TryGetProperty("content", out var blocks) || blocks.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("Anthropic's response did not contain content.");
        }

        var texts = new List<string>();
        var toolCalls = new List<object>();
        foreach (var block in blocks.EnumerateArray())
        {
            switch (block.GetProperty("type").GetString())
            {
                case "text":
                    texts.Add(block.GetProperty("text").GetString() ?? "");
                    break;
                case "tool_use":
                    toolCalls.Add(new
                    {
                        id = block.GetProperty("id").GetString(),
                        type = "function",
                        function = new { name = block.GetProperty("name").GetString(), arguments = block.GetProperty("input").Clone() },
                    });
                    break;
            }
        }

        var assistant = new Dictionary<string, object?> { ["role"] = "assistant", ["content"] = string.Join("\n", texts) };
        if (toolCalls.Count > 0)
        {
            assistant["tool_calls"] = toolCalls;
        }

        return Serialize(assistant);
    }

    // Tool arguments are stored as an object here, but accept a JSON string too (Anthropic needs an object).
    private static JsonElement ReadInput(JsonElement function)
    {
        if (!function.TryGetProperty("arguments", out var arguments))
        {
            return Serialize(new { });
        }

        if (arguments.ValueKind == JsonValueKind.String)
        {
            try
            {
                using var document = JsonDocument.Parse(arguments.GetString() ?? "{}");
                return document.RootElement.Clone();
            }
            catch (JsonException)
            {
                return Serialize(new { });
            }
        }

        return arguments.ValueKind == JsonValueKind.Object ? arguments.Clone() : Serialize(new { });
    }

    private static string Role(JsonElement message) => message.GetProperty("role").GetString() ?? "";
}
