using System.Globalization;
using System.Text.Json;

namespace First_Agent_Build.Tools;

// Return the computer's local date and time without changing anything.
public sealed class GetCurrentTimeTool : IAgentTool
{
    public string Name => "get_current_time";
    public string Description => "Get the current local date, time, and UTC offset.";

    public object Parameters { get; } = new
    {
        type = "object",
        properties = new { },
        required = Array.Empty<string>()
    };

    public string Execute(JsonElement arguments)
    {
        var now = DateTimeOffset.Now;
        return now.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);
    }
}
