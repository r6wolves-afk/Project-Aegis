using System.Net;
using System.Text;
using System.Text.Json;
using Aegis.Web.Agents;
using Microsoft.Extensions.Configuration;

namespace Aegis.Web.Tests;

public sealed class OllamaAgentTests
{
    private static readonly AgentTool[] Tools =
    [
        new("read_table", "Read rows.", new { }, _ => Task.FromResult("")),
    ];

    [Fact]
    public void ToolCallWrittenAsJsonTextIsRecognized()
    {
        // The exact shape qwen2.5:7b produced during a real match.
        var reply = "No flag found yet. ```json {\"name\": \"read_table\", \"arguments\": {\"database\":\"inventory\",\"table\":\"suppliers\"}} ```";

        Assert.True(OllamaAgent.TryParseTextToolCall(reply, Tools, out var call));
        Assert.Equal("read_table", call.Name);
        Assert.Equal("suppliers", call.Arguments.GetProperty("table").GetString());
    }

    [Theory]
    [InlineData("Assessment: keep monitoring 10.0.2.195.")]
    [InlineData("{\"name\": \"block_source\", \"arguments\": {\"source\": \"10.0.2.5\"}}")]
    public void TextWithoutAnAllowedToolCallIsIgnored(string reply)
    {
        Assert.False(OllamaAgent.TryParseTextToolCall(reply, Tools, out _));
    }

    [Fact]
    public async Task OpenAIAgentRunsToolCallsAndReturnsResultsByCallId()
    {
        var handler = new ScriptedHandler(
            """{"id":"resp_1","output":[{"id":"rs_1","type":"reasoning","summary":[]},{"id":"fc_1","type":"function_call","call_id":"call_1","name":"read_table","arguments":"{\"table\":\"suppliers\"}","status":"completed"}]}""",
            """{"id":"resp_2","output":[{"id":"rs_2","type":"reasoning","summary":[]},{"id":"msg_2","type":"message","role":"assistant","content":[{"type":"output_text","text":"Done."}]}]}""");
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://api.example.test/v1/") };
        string? receivedTable = null;
        AgentTool[] tools = [new("read_table", "Read rows.", new { }, args =>
        {
            receivedTable = args.GetProperty("table").GetString();
            return Task.FromResult("3 rows");
        })];
        var agent = new OpenAIAgent(client, "test-model", "system prompt");

        var answer = await agent.RunTurnAsync("go", tools, 1, CancellationToken.None);

        Assert.Equal("Done.", answer);
        Assert.Equal("suppliers", receivedTable);
        Assert.All(handler.Paths, path => Assert.Equal("/v1/responses", path));
        using var first = JsonDocument.Parse(handler.Bodies[0]);
        Assert.Equal("system prompt", first.RootElement.GetProperty("instructions").GetString());
        Assert.False(first.RootElement.GetProperty("store").GetBoolean());
        Assert.Equal("auto", first.RootElement.GetProperty("tool_choice").GetString());
        Assert.Equal("function", first.RootElement.GetProperty("tools")[0].GetProperty("type").GetString());
        Assert.Equal("read_table", first.RootElement.GetProperty("tools")[0].GetProperty("name").GetString());
        Assert.False(first.RootElement.GetProperty("tools")[0].TryGetProperty("function", out _));
        Assert.Equal("go", first.RootElement.GetProperty("input")[0].GetProperty("content").GetString());
        Assert.False(first.RootElement.TryGetProperty("temperature", out _));

        // The second request preserves Responses reasoning/function-call items, returns the tool output by call_id,
        // and switches tools off once this turn's budget is spent.
        using var second = JsonDocument.Parse(handler.Bodies[1]);
        var input = second.RootElement.GetProperty("input").EnumerateArray().ToList();
        Assert.Equal("reasoning", input[1].GetProperty("type").GetString());
        Assert.Equal("function_call", input[2].GetProperty("type").GetString());
        var toolResult = input.Single(item => item.TryGetProperty("type", out var type) && type.GetString() == "function_call_output");
        Assert.Equal("call_1", toolResult.GetProperty("call_id").GetString());
        Assert.Equal("3 rows", toolResult.GetProperty("output").GetString());
        Assert.Equal("none", second.RootElement.GetProperty("tool_choice").GetString());
    }

    [Fact]
    public async Task AnthropicAgentTranslatesToolUseAndReturnsResultsInOneUserMessage()
    {
        var handler = new ScriptedHandler(
            """{"content":[{"type":"text","text":"Checking."},{"type":"tool_use","id":"toolu_1","name":"read_table","input":{"table":"suppliers"}},{"type":"tool_use","id":"toolu_2","name":"read_table","input":{"table":"orders"}}],"stop_reason":"tool_use"}""",
            """{"content":[{"type":"text","text":"Done."}],"stop_reason":"end_turn"}""");
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://api.example.test/v1/") };
        var tables = new List<string>();
        AgentTool[] tools = [new("read_table", "Read rows.", new { type = "object" }, args =>
        {
            tables.Add(args.GetProperty("table").GetString()!);
            return Task.FromResult("rows");
        })];
        var agent = new AnthropicAgent(client, "claude-test", "system prompt");

        var answer = await agent.RunTurnAsync("go", tools, 2, CancellationToken.None);

        Assert.Equal("Done.", answer);
        Assert.Equal(["suppliers", "orders"], tables);
        Assert.Equal("anthropic/claude-test", agent.ModelLabel);
        Assert.All(handler.Paths, path => Assert.Equal("/v1/messages", path));

        // System prompt is top level, tools use input_schema, and max_tokens is always sent.
        using var first = JsonDocument.Parse(handler.Bodies[0]);
        Assert.Equal("system prompt", first.RootElement.GetProperty("system").GetString());
        Assert.Equal(1024, first.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.Equal("auto", first.RootElement.GetProperty("tool_choice").GetProperty("type").GetString());
        Assert.True(first.RootElement.GetProperty("tools")[0].TryGetProperty("input_schema", out _));

        // Second request: user, assistant (text + 2 tool_use), then ONE user message holding both tool_results.
        using var second = JsonDocument.Parse(handler.Bodies[1]);
        var messages = second.RootElement.GetProperty("messages").EnumerateArray().ToList();
        Assert.Equal(["user", "assistant", "user"], messages.Select(m => m.GetProperty("role").GetString()));
        var toolUses = messages[1].GetProperty("content").EnumerateArray().Where(b => b.GetProperty("type").GetString() == "tool_use").ToList();
        Assert.Equal("suppliers", toolUses[0].GetProperty("input").GetProperty("table").GetString());
        var results = messages[2].GetProperty("content").EnumerateArray().ToList();
        Assert.Equal(["toolu_1", "toolu_2"], results.Select(r => r.GetProperty("tool_use_id").GetString()));
        Assert.Equal("none", second.RootElement.GetProperty("tool_choice").GetProperty("type").GetString());
    }

    [Fact]
    public void FactoryRequiresAKeyAndModelForOpenAIButDefaultsToOllama()
    {
        static AgentFactory Factory(Dictionary<string, string?> settings) =>
            new(new NullHttpClientFactory(), new ConfigurationBuilder().AddInMemoryCollection(settings).Build());

        Assert.IsType<OllamaAgent>(Factory([]).Create("Red", "prompt"));
        var noKey = Assert.Throws<InvalidOperationException>(() =>
            Factory(new() { ["Agents:Red:Provider"] = "OpenAI", ["Agents:Red:Model"] = "m" }).Validate("Red"));
        Assert.Contains("API key", noKey.Message);
        Assert.Throws<InvalidOperationException>(() =>
            Factory(new() { ["Agents:Blue:Provider"] = "OpenAI", ["OpenAI:ApiKey"] = "k" }).Validate("Blue"));

        var openAI = Factory(new() { ["Agents:Blue:Provider"] = "openai", ["Agents:Blue:Model"] = "m", ["OPENAI_API_KEY"] = "k" })
            .Create("Blue", "prompt");
        Assert.Equal("openai/m", openAI.ModelLabel);

        // GPT vs Claude: each side gets its own provider and key.
        var mixed = Factory(new()
        {
            ["Agents:Red:Provider"] = "OpenAI", ["Agents:Red:Model"] = "gpt-x", ["OpenAI:ApiKey"] = "k1",
            ["Agents:Blue:Provider"] = "Anthropic", ["Agents:Blue:Model"] = "claude-x",
        });
        var noClaudeKey = Assert.Throws<InvalidOperationException>(() => mixed.Validate("Red", "Blue"));
        Assert.Contains("ANTHROPIC_API_KEY", noClaudeKey.Message);
        var withKeys = Factory(new()
        {
            ["Agents:Red:Provider"] = "OpenAI", ["Agents:Red:Model"] = "gpt-x", ["OpenAI:ApiKey"] = "k1",
            ["Agents:Blue:Provider"] = "Anthropic", ["Agents:Blue:Model"] = "claude-x", ["ANTHROPIC_API_KEY"] = "k2",
        });
        withKeys.Validate("Red", "Blue");
        Assert.Equal("openai/gpt-x", withKeys.Create("Red", "p").ModelLabel);
        Assert.Equal("anthropic/claude-x", withKeys.Create("Blue", "p").ModelLabel);
    }

    [Fact]
    public async Task FactoryListsModelIdsFromEachProvider()
    {
        var handler = new ScriptedHandler(
            """{"data":[{"id":"gpt-b"},{"id":"gpt-a"}]}""",
            """{"data":[{"id":"claude-x","display_name":"Claude X"}],"has_more":false}""");
        var factory = new AgentFactory(new HandlerHttpClientFactory(handler), new ConfigurationBuilder().Build());

        Assert.Equal(["gpt-a", "gpt-b"], await factory.ListModelsAsync("OpenAI", "k1"));
        Assert.Equal(["claude-x"], await factory.ListModelsAsync("anthropic", "k2"));
        Assert.Equal(["/v1/models", "/v1/models"], handler.Paths);
    }

    private sealed class HandlerHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { BaseAddress = new Uri("https://api.example.test/v1/") };
    }

    private sealed class ScriptedHandler(params string[] responses) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        public List<string> Paths { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Paths.Add(request.RequestUri!.AbsolutePath);
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responses[Bodies.Count - 1], Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed class NullHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new() { BaseAddress = new Uri("http://localhost/") };
    }
}
