namespace Aegis.Web.Data.Entities;

// One AI agent participating in the simulation (Red, Blue, or Monitor).
public class Agent
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Role { get; set; } = "";       // "Red", "Blue", or "Monitor"
    public string Model { get; set; } = "";      // Which LLM powers this agent
    public string Status { get; set; } = "Idle"; // "Idle", "Active", "Stopped"
}
