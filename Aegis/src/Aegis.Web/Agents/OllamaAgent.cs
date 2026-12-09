using System.Text;
using System.Text.Json;

namespace Aegis.Web.Agents;

// Talks to a local Ollama server through its native /api/chat endpoint.
public class OllamaAgent(HttpClient httpClient, string model, string systemPrompt) : ChatAgent(systemPrompt)
{
    public override string ModelLabel => $"ollama/{model}";

    // Small local models sometimes write tool calls as JSON text, so accept those (only for allowed tools).
    protected override bool AcceptsTextToolCalls => true;

    protected override async Task<JsonElement> SendAsync(IReadOnlyList<JsonElement> messages, IReadOnlyList<AgentTool> tools,
        bool toolsAllowed, CancellationToken cancellationToken)
    {
        var request = new
        {
            model,
            messages,
            tools = (toolsAllowed ? tools : []).Select(tool => new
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

    protected override JsonElement CreateToolResultMessage(ToolCall call, string result) =>
        Serialize(new { role = "tool", tool_name = call.Name, content = result });
}
