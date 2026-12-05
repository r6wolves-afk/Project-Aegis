using Aegis.Web.Agents;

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
}
