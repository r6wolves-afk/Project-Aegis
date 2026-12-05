using System.Text;
using System.Text.Json;

namespace Aegis.Web.Agents;

// One tool an agent may call. Parameters is the JSON schema sent to the model.
public sealed record AgentTool(string Name, string Description, object Parameters, Func<JsonElement, Task<string>> ExecuteAsync);

// One recorded step of a turn: a tool call with its result, or (ToolName empty) the agent's final answer.
// Reasoning is the text the model wrote alongside that step.
public sealed record AgentStep(string ToolName, string Arguments, string Result, string Reasoning);

// An LLM-backed agent with its own private conversation history.
// It can only call the tools it is handed each turn, so Red can't reach Blue's tools and vice versa.
public class OllamaAgent(HttpClient httpClient, string model, string systemPrompt)
{
    private const int MaxHistoryMessages = 30;
    private const int MaxToolResultLength = 2000;
    private readonly List<JsonElement> history = [];

    // onStep (optional) is told about every tool call and the final answer, so the UI can show the agent's work.
    public async Task<string> RunTurnAsync(string instruction, IReadOnlyList<AgentTool> tools, int maxToolCalls,
        CancellationToken cancellationToken, Func<AgentStep, Task>? onStep = null)
    {
        history.Add(Serialize(new { role = "user", content = instruction }));
        var toolCallCount = 0;

        // Let the model call tools until its budget is spent, then take its written answer.
        while (true)
        {
            var toolsAllowed = toolCallCount < maxToolCalls;
            var message = await SendAsync(toolsAllowed ? tools : [], cancellationToken);
            history.Add(message);

            var text = message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String
                ? content.GetString() ?? ""
                : "";
            var calls = ReadToolCalls(message, text, tools);

            if (calls.Count == 0 || !toolsAllowed)
            {
                TrimHistory();
                if (onStep is not null)
                {
                    await onStep(new AgentStep("", "", "", text));
                }

                return text;
            }

            // Run each requested tool from the allowlist and return its result to the model.
            foreach (var (toolName, arguments) in calls)
            {
                string result;
                var tool = tools.FirstOrDefault(candidate => candidate.Name == toolName);
                if (toolCallCount >= maxToolCalls)
                {
                    result = "Tool budget for this turn is used up.";
                }
                else if (tool is null)
                {
                    result = $"Tool '{toolName}' is not available. Available tools: {string.Join(", ", tools.Select(t => t.Name))}.";
                }
                else
                {
                    toolCallCount++;
                    result = await tool.ExecuteAsync(arguments);
                }

                if (result.Length > MaxToolResultLength)
                {
                    result = result[..MaxToolResultLength] + "\n(truncated)";
                }

                history.Add(Serialize(new { role = "tool", tool_name = toolName, content = result }));
                if (onStep is not null)
                {
                    await onStep(new AgentStep(toolName, arguments.GetRawText(), result, text));
                }
            }
        }
    }

    private async Task<JsonElement> SendAsync(IReadOnlyList<AgentTool> tools, CancellationToken cancellationToken)
    {
        var messages = new List<JsonElement> { Serialize(new { role = "system", content = systemPrompt }) };
        messages.AddRange(history);

        var request = new
        {
            model,
            messages,
            tools = tools.Select(tool => new
            {
                type = "function",
                function = new { name = tool.Name, description = tool.Description, parameters = tool.Parameters },
            }),
            stream = false,
            options = new { temperature = 0.4, num_ctx = 8192 },
        };

        using var content = new StringContent(JsonSerializer.Serialize(request), Encoding.UTF8, "application/json");
        using var response = await httpClient.PostAsync("api/chat", content, cancellationToken);
        var responseJson = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Ollama returned {(int)response.StatusCode}: {responseJson}");
        }

        using var document = JsonDocument.Parse(responseJson);
        return document.RootElement.TryGetProperty("message", out var message)
            ? message.Clone()
            : throw new InvalidOperationException("Ollama's response did not contain a message.");
    }

    // Collect the tool calls from a reply: the native tool_calls field first, otherwise a call written as JSON text.
    private static List<(string Name, JsonElement Arguments)> ReadToolCalls(JsonElement message, string text, IReadOnlyList<AgentTool> tools)
    {
        var calls = new List<(string, JsonElement)>();
        if (message.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
        {
            foreach (var toolCall in toolCalls.EnumerateArray())
            {
                var function = toolCall.GetProperty("function");
                calls.Add((function.GetProperty("name").GetString() ?? "", ParseArguments(function)));
            }
        }

        if (calls.Count == 0 && TryParseTextToolCall(text, tools, out var textCall))
        {
            calls.Add(textCall);
        }

        return calls;
    }

    // Small models sometimes write {"name": ..., "arguments": {...}} in their reply instead of calling the tool.
    // Treat that as a real call, but only when the name matches a tool this agent was given.
    internal static bool TryParseTextToolCall(string text, IReadOnlyList<AgentTool> tools, out (string Name, JsonElement Arguments) call)
    {
        call = default;
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(text[start..(end + 1)]);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("name", out var name)
                || name.ValueKind != JsonValueKind.String
                || tools.All(tool => tool.Name != name.GetString()))
            {
                return false;
            }

            call = (name.GetString()!, ParseArguments(root));
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // Some models send arguments as an object and others as a JSON string; accept both.
    private static JsonElement ParseArguments(JsonElement function)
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

        return arguments.Clone();
    }

    // Keep the context small for a 7B model, and always start the kept history at a user message.
    private void TrimHistory()
    {
        if (history.Count <= MaxHistoryMessages)
        {
            return;
        }

        history.RemoveRange(0, history.Count - MaxHistoryMessages);
        while (history.Count > 0 && history[0].GetProperty("role").GetString() != "user")
        {
            history.RemoveAt(0);
        }
    }

    private static JsonElement Serialize(object value) => JsonSerializer.SerializeToElement(value);
}
