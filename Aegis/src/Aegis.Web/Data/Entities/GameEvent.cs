namespace Aegis.Web.Data.Entities;

// One reported action or observation during a match.
// Mirrors the event fields from the AEGIS design document.
public class GameEvent
{
    public int Id { get; set; }
    public int MatchId { get; set; }
    public Match? Match { get; set; }
    public int AgentId { get; set; }
    public Agent? Agent { get; set; }
    // DateTime (not DateTimeOffset) because SQLite cannot sort DateTimeOffset columns.
    public DateTime Timestamp { get; set; }
    public string EventType { get; set; } = "";          // e.g. "Recon", "Detection", "Mitigation"
    public string Severity { get; set; } = "Info";       // "Info", "Low", "Medium", "High", "Critical"
    public string Description { get; set; } = "";
    public string Outcome { get; set; } = "";             // "Success", "Failure", "Blocked"
    public string VerificationStatus { get; set; } = "Unverified"; // Agent claims are never auto-trusted
    public int DurationMs { get; set; }
    public string DecisionSummary { get; set; } = "";     // The agent's own reasoning, for review
}
