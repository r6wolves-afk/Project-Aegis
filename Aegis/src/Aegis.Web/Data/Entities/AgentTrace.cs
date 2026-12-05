namespace Aegis.Web.Data.Entities;

// One step of Red's or Blue's turn, kept so their tool calls and reasoning can be checked afterwards.
// ToolName is empty for the agent's final answer of the turn.
public class AgentTrace
{
    public int Id { get; set; }
    public int MatchId { get; set; }
    public string Role { get; set; } = "";
    public int Round { get; set; }
    public string ToolName { get; set; } = "";
    public string Arguments { get; set; } = "";
    public string Result { get; set; } = "";
    public string Reasoning { get; set; } = "";
    public DateTime Timestamp { get; set; }
}
