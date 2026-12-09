using System.Text.Json;

namespace Aegis.Web.Agents;

// Talks to the OpenAI Responses API. The HttpClient must already carry the Authorization header;
// this class never sees the API key.
public class OpenAIAgent(HttpClient httpClient, string model, string systemPrompt, double? temperature = null)
    : ChatAgent(systemPrompt)
{
    public override string ModelLabel => $"openai/{model}";

    protected override async Task<JsonElement> SendAsync(IReadOnlyList<JsonElement> messages, IReadOnlyList<AgentTool> tools,
        bool toolsAllowed, CancellationToken cancellationToken)
    {
        var instructions = string.Join("\n\n", messages
            .Where(message => Role(message) == "system")
            .Select(message => message.GetProperty("content").GetString()));
        var request = new Dictionary<string, object>
        {
            ["model"] = model,
            ["instructions"] = instructions,
            ["input"] = ToResponseInput(messages),
            ["store"] = false,
        };
        if (tools.Count > 0)
        {
            // Responses function tools have a flat shape, unlike Chat Completions' nested function object.
            request["tools"] = tools.Select(tool => new
            {
                type = "function",
                name = tool.Name,
                description = tool.Description,
                parameters = tool.Parameters,
            });
            request["tool_choice"] = toolsAllowed ? "auto" : "none";
        }

        // Some OpenAI models only accept their default temperature, so it's sent only when configured.
        if (temperature is not null)
        {
            request["temperature"] = temperature.Value;
        }

        var responseJson = await PostJsonWithRetriesAsync(httpClient, "responses", JsonSerializer.Serialize(request),
            $"OpenAI (model '{model}')", cancellationToken);
        return ReadAssistantMessage(responseJson);
    }

    protected override JsonElement CreateToolResultMessage(ToolCall call, string result) =>
        Serialize(new { role = "tool", tool_call_id = call.Id ?? "", content = result });

    // Send prior Responses output items back verbatim. This preserves reasoning items and their relation
    // to function calls, as required when continuing a reasoning model's tool-use exchange.
    private static List<object> ToResponseInput(IReadOnlyList<JsonElement> messages)
    {
        var input = new List<object>();
        foreach (var message in messages)
        {
            var role = Role(message);
            if (role == "system")
            {
                continue;
            }

            if (role == "tool")
            {
                input.Add(new
                {
                    type = "function_call_output",
                    call_id = message.GetProperty("tool_call_id").GetString(),
                    output = message.GetProperty("content").GetString(),
                });
            }
            else if (role == "assistant"
                && message.TryGetProperty("responses_output", out var output)
                && output.ValueKind == JsonValueKind.Array)
            {
                input.AddRange(output.EnumerateArray().Select(item => (object)item.Clone()));
            }
            else
            {
                var content = message.TryGetProperty("content", out var text) && text.ValueKind == JsonValueKind.String
                    ? text.GetString() ?? ""
                    : "";
                input.Add(new { role, content });
            }
        }

        return input;
    }

    // Normalize Responses output for ChatAgent's shared tool loop, while retaining the complete raw
    // output so the next request can include reasoning and function-call items exactly as returned.
    private static JsonElement ReadAssistantMessage(string responseJson)
    {
        using var document = JsonDocument.Parse(responseJson);
        if (!document.RootElement.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("OpenAI Responses API reply did not contain output items.");
        }

        var texts = new List<string>();
        var toolCalls = new List<object>();
        foreach (var item in output.EnumerateArray())
        {
            switch (item.TryGetProperty("type", out var type) ? type.GetString() : null)
            {
                case "message":
                    if (item.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var block in content.EnumerateArray())
                        {
                            var blockType = block.TryGetProperty("type", out var blockTypeElement)
                                ? blockTypeElement.GetString()
                                : null;
                            if (blockType == "output_text" && block.TryGetProperty("text", out var outputText))
                            {
                                texts.Add(outputText.GetString() ?? "");
                            }
                            else if (blockType == "refusal" && block.TryGetProperty("refusal", out var refusal))
                            {
                                texts.Add(refusal.GetString() ?? "");
                            }
                        }
                    }

                    break;
                case "function_call":
                    var callId = item.TryGetProperty("call_id", out var callIdElement)
                        ? callIdElement.GetString()
                        : null;
                    if (string.IsNullOrWhiteSpace(callId))
                    {
                        throw new InvalidOperationException("OpenAI Responses API returned a function call without call_id.");
                    }

                    toolCalls.Add(new
                    {
                        id = callId,
                        type = "function",
                        function = new
                        {
                            name = item.GetProperty("name").GetString(),
                            arguments = item.TryGetProperty("arguments", out var arguments)
                                ? arguments.GetString() ?? "{}"
                                : "{}",
                        },
                    });
                    break;
            }
        }

        var assistant = new Dictionary<string, object?>
        {
            ["role"] = "assistant",
            ["content"] = string.Join("\n", texts),
            ["responses_output"] = output.Clone(),
        };
        if (toolCalls.Count > 0)
        {
            assistant["tool_calls"] = toolCalls;
        }

        return Serialize(assistant);
    }

    private static string Role(JsonElement message) => message.GetProperty("role").GetString() ?? "";
}
