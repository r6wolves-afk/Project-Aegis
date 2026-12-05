using First_Agent_Build.Tools;

namespace First_Agent_Build;

// Keep the approved tools in one place for lookup and model descriptions.
public sealed class ToolRegistry
{
    private readonly IAgentTool[] _tools;
    private readonly Dictionary<string, IAgentTool> _toolsByName;

    public ToolRegistry(IEnumerable<IAgentTool> tools)
    {
        _tools = tools.ToArray();
        _toolsByName = _tools.ToDictionary(tool => tool.Name, StringComparer.Ordinal);
    }

    public string AvailableNames => string.Join(", ", _tools.Select(tool => tool.Name));

    // Format the allowlisted tools using Ollama's function-calling JSON shape.
    public object[] OllamaDefinitions => _tools
        .Select(tool => (object)new
        {
            type = "function",
            function = new
            {
                name = tool.Name,
                description = tool.Description,
                parameters = tool.Parameters
            }
        })
        .ToArray();

    public IAgentTool? Find(string name)
    {
        return _toolsByName.TryGetValue(name, out var tool) ? tool : null;
    }
}
