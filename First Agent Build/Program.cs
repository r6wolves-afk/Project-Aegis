using System.Net.Http;
using System.Text;
using System.Text.Json;
using First_Agent_Build;
using First_Agent_Build.Tools;

const string model = "qwen2.5:7b";
const int maxToolRounds = 4;
const int maxToolCallsPerPrompt = 5;

// Register only the tools this learning app is allowed to run.
var toolRegistry = new ToolRegistry(new IAgentTool[]
{
    new GetCurrentTimeTool(),
    new CalculatorTool()
});

// Keep the chat history and HTTP client for the lifetime of this app.
using var httpClient = new HttpClient();
var messages = new List<JsonElement>
{
    JsonSerializer.SerializeToElement(new
    {
        role = "system",
        content = "Use get_current_time for current-time questions and calculate for arithmetic. Do not guess results those tools can provide. For other questions, answer normally."
    })
};

// Start a new user turn each time; type "exit" to stop the app.
while (true)
{
    Console.Write("You (type 'exit' to quit): ");
    var prompt = Console.ReadLine();

    if (prompt is null || prompt.Trim().Equals("exit", StringComparison.OrdinalIgnoreCase))
    {
        break;
    }

    if (string.IsNullOrWhiteSpace(prompt))
    {
        continue;
    }

    messages.Add(JsonSerializer.SerializeToElement(new { role = "user", content = prompt }));
    var toolCallCount = 0;
    var receivedFinalAnswer = false;

    // Let the model request tools for a limited number of rounds, then ask for a final text answer.
    for (var round = 0; round <= maxToolRounds; round++)
    {
        var toolsAvailable = round < maxToolRounds && toolCallCount < maxToolCallsPerPrompt;
        var request = new
        {
            model,
            messages,
            tools = toolsAvailable ? toolRegistry.OllamaDefinitions : Array.Empty<object>(),
            stream = false
        };

        // Send the full conversation and the currently allowed tools to Ollama.
        var requestJson = JsonSerializer.Serialize(request);
        using var requestContent = new StringContent(requestJson, Encoding.UTF8, "application/json");
        using var response = await httpClient.PostAsync("http://localhost:11434/api/chat", requestContent);
        var responseJson = await response.Content.ReadAsStringAsync();

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"Ollama returned {(int)response.StatusCode} ({response.StatusCode}): {responseJson}");
        }

        // Read Ollama's assistant message and check whether it requested any tools.
        using var responseDocument = JsonDocument.Parse(responseJson);
        var responseRoot = responseDocument.RootElement;
        if (!responseRoot.TryGetProperty("message", out var assistantMessage))
        {
            throw new InvalidOperationException("Ollama's response did not contain a message.");
        }

        var hasToolCalls = assistantMessage.TryGetProperty("tool_calls", out var toolCalls)
            && toolCalls.ValueKind == JsonValueKind.Array
            && toolCalls.GetArrayLength() > 0;

        if (!hasToolCalls)
        {
            if (!assistantMessage.TryGetProperty("content", out var content)
                || content.ValueKind != JsonValueKind.String)
            {
                throw new InvalidOperationException("Ollama's response did not contain message.content.");
            }

            var reply = content.GetString();
            if (reply is null)
            {
                throw new InvalidOperationException("Ollama returned a null message.content.");
            }

            messages.Add(assistantMessage.Clone());
            Console.WriteLine($"Model: {reply}");
            receivedFinalAnswer = true;
            break;
        }

        if (!toolsAvailable)
        {
            throw new InvalidOperationException("Ollama requested a tool after the tool-call limit was reached.");
        }

        // Preserve the assistant's tool request so the tool results fit the chat protocol.
        messages.Add(assistantMessage.Clone());

        foreach (var toolCall in toolCalls.EnumerateArray())
        {
            if (!toolCall.TryGetProperty("function", out var function)
                || !function.TryGetProperty("name", out var nameElement)
                || nameElement.ValueKind != JsonValueKind.String)
            {
                throw new InvalidOperationException("Ollama returned a tool call without a function name.");
            }

            var toolName = nameElement.GetString()
                ?? throw new InvalidOperationException("Ollama returned a null tool name.");
            var arguments = function.TryGetProperty("arguments", out var parsedArguments)
                ? parsedArguments
                : default;
            var argumentsJson = arguments.ValueKind == JsonValueKind.Undefined
                ? "{}"
                : arguments.GetRawText();

            Console.WriteLine($"[TOOL REQUEST] {toolName} {argumentsJson}");

            string result;
            if (toolCallCount >= maxToolCallsPerPrompt)
            {
                result = "Tool call limit reached. No more tools can run for this prompt.";
                Console.WriteLine($"[TOOL REJECTED] {result}");
            }
            else
            {
                toolCallCount++;
                var tool = toolRegistry.Find(toolName);

                if (tool is null)
                {
                    result = $"Tool '{toolName}' is not allowed. Available tools: {toolRegistry.AvailableNames}.";
                    Console.WriteLine($"[TOOL REJECTED] {result}");
                }
                else
                {
                    result = tool.Execute(arguments);
                    Console.WriteLine($"[TOOL RESULT] {toolName}: {result}");
                }
            }

            // Return the tool result to the model so it can answer or choose another step.
            messages.Add(JsonSerializer.SerializeToElement(new
            {
                role = "tool",
                tool_name = toolName,
                content = result
            }));
        }
    }

    if (!receivedFinalAnswer)
    {
        Console.WriteLine("[LIMIT] The tool-call limit was reached before a final answer.");
    }
}
