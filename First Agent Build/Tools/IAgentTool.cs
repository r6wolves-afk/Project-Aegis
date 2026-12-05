using System.Text.Json;

namespace First_Agent_Build.Tools;

// Every tool provides a description for the model and a method our app can execute.
public interface IAgentTool
{
    string Name { get; }
    string Description { get; }
    object Parameters { get; }
    string Execute(JsonElement arguments);
}
