using System.Text.Json;

namespace Aegis.Web.Agents;

// One tool an agent may call. Parameters is the JSON schema sent to the model.
public sealed record AgentTool(string Name, string Description, object Parameters, Func<JsonElement, Task<string>> ExecuteAsync);

// One recorded step of a turn: a tool call with its result, or (ToolName empty) the agent's final answer.
// Reasoning is the text the model wrote alongside that step.
public sealed record AgentStep(string ToolName, string Arguments, string Result, string Reasoning);

// A tool call requested by the model. Id is required by OpenAI to match each result to its call.
public sealed record ToolCall(string? Id, string Name, JsonElement Arguments);

// An LLM-backed agent with its own private conversation history. Subclasses only handle the wire format of a
// specific provider (Ollama, OpenAI, Anthropic); the tool loop, budget and history rules are shared so models compete fairly.
// An agent can only call the tools it is handed each turn, so Red can't reach Blue's tools and vice versa.
public abstract class ChatAgent(string systemPrompt)
{
    private const int MaxHistoryMessages = 30;
    private const int MaxToolResultLength = 2000;
    private readonly List<JsonElement> history = [];

    // Shown on the dashboard and saved with each match, e.g. "ollama/qwen2.5:7b" or "openai/gpt-...".
    public abstract string ModelLabel { get; }

    // Whether a tool call written as JSON text (instead of a native tool call) should be accepted.
    protected virtual bool AcceptsTextToolCalls => false;

    // Send the conversation and return the assistant message in Chat Completions shape (role, content, tool_calls).
    protected abstract Task<JsonElement> SendAsync(IReadOnlyList<JsonElement> messages, IReadOnlyList<AgentTool> tools,
        bool toolsAllowed, CancellationToken cancellationToken);

    // Build the provider-specific message that returns one tool result to the model.
    protected abstract JsonElement CreateToolResultMessage(ToolCall call, string result);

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
            var messages = new List<JsonElement> { Serialize(new { role = "system", content = systemPrompt }) };
            messages.AddRange(history);
            var message = await SendAsync(messages, tools, toolsAllowed, cancellationToken);
            history.Add(message);

            var text = message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String
                ? content.GetString() ?? ""
                : "";
            var calls = ReadToolCalls(message, text, tools);

            if (calls.Count == 0 || !toolsAllowed)
            {
                // Every native tool call must get an answer, or providers like OpenAI reject the next request.
                foreach (var call in calls)
                {
                    history.Add(CreateToolResultMessage(call, "Tool budget for this turn is used up."));
                }

                TrimHistory();
                if (onStep is not null)
                {
                    await onStep(new AgentStep("", "", "", text));
                }

                return text;
            }

            // Run each requested tool from the allowlist and return its result to the model.
            foreach (var call in calls)
            {
                string result;
                var tool = tools.FirstOrDefault(candidate => candidate.Name == call.Name);
                if (toolCallCount >= maxToolCalls)
                {
                    result = "Tool budget for this turn is used up.";
                }
                else if (tool is null)
                {
                    result = $"Tool '{call.Name}' is not available. Available tools: {string.Join(", ", tools.Select(t => t.Name))}.";
                }
                else
                {
                    toolCallCount++;
                    result = await tool.ExecuteAsync(call.Arguments);
                }

                if (result.Length > MaxToolResultLength)
                {
                    result = result[..MaxToolResultLength] + "\n(truncated)";
                }

                history.Add(CreateToolResultMessage(call, result));
                if (onStep is not null)
                {
                    await onStep(new AgentStep(call.Name, call.Arguments.GetRawText(), result, text));
                }
            }
        }
    }

    // Collect the tool calls from a reply: the native tool_calls field first, otherwise (if allowed) a call written as JSON text.
    private List<ToolCall> ReadToolCalls(JsonElement message, string text, IReadOnlyList<AgentTool> tools)
    {
        var calls = new List<ToolCall>();
        if (message.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
        {
            foreach (var toolCall in toolCalls.EnumerateArray())
            {
                var id = toolCall.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String
                    ? idElement.GetString()
                    : null;
                var function = toolCall.GetProperty("function");
                calls.Add(new ToolCall(id, function.GetProperty("name").GetString() ?? "", ParseArguments(function)));
            }
        }

        if (calls.Count == 0 && AcceptsTextToolCalls && TryParseTextToolCall(text, tools, out var textCall))
        {
            calls.Add(new ToolCall(null, textCall.Name, textCall.Arguments));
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

    // Ollama sends arguments as an object and OpenAI as a JSON string; accept both.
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

    // Keep the context bounded (the same for every model, so comparisons are fair),
    // and always start the kept history at a user message so no tool result loses its call.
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

    protected static JsonElement Serialize(object value) => JsonSerializer.SerializeToElement(value);

    // POST a JSON body and return the response text. Rate limits and temporary server errors (including
    // Anthropic's 529 "overloaded") are retried with backoff, honoring Retry-After when the provider sends it.
    protected static async Task<string> PostJsonWithRetriesAsync(HttpClient httpClient, string path, string body,
        string providerName, CancellationToken cancellationToken)
    {
        const int maxAttempts = 4;
        for (var attempt = 1; ; attempt++)
        {
            using var content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
            using var response = await httpClient.PostAsync(path, content, cancellationToken);
            var responseJson = await response.Content.ReadAsStringAsync(cancellationToken);

            var status = (int)response.StatusCode;
            var retryable = status is 429 or 500 or 502 or 503 or 504 or 529;
            if (retryable && attempt < maxAttempts)
            {
                var delay = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(Math.Pow(2, attempt));
                await Task.Delay(delay, cancellationToken);
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"{providerName} returned {status}: {responseJson}");
            }

            return responseJson;
        }
    }
}
