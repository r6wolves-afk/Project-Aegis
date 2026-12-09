namespace Aegis.Web.Data.Entities;

// One Red-vs-Blue simulation match with its scores and outcome.
public class Match
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    // DateTime (not DateTimeOffset) because SQLite cannot sort DateTimeOffset columns.
    public DateTime StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }          // Null while the match is running
    public string Status { get; set; } = "Pending"; // "Pending", "Running", "Completed"
    public int RedScore { get; set; }
    public int BlueScore { get; set; }
    public string? Winner { get; set; }             // Null until the match is decided
    public string? RedModel { get; set; }           // e.g. "openai/gpt-..." or "ollama/qwen2.5:7b"
    public string? BlueModel { get; set; }

    // One match has many events (EF Core navigation property).
    public List<GameEvent> Events { get; set; } = [];
}
