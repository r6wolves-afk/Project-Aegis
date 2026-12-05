using Aegis.Web.Data.Entities;

namespace Aegis.Web.Data;

// Fills an empty database with simulated sample data so the pages
// have something to show before real agents exist.
public static class DbSeeder
{
    public static void Seed(AegisDbContext db)
    {
        // Only seed once: skip if any agents already exist.
        if (db.Agents.Any())
        {
            return;
        }

        var red = new Agent { Name = "AEGIS-RED", Role = "Red", Model = "qwen2.5:7b", Status = "Idle" };
        var blue = new Agent { Name = "AEGIS-BLUE", Role = "Blue", Model = "qwen2.5:7b", Status = "Idle" };
        var monitor = new Agent { Name = "AEGIS-MONITOR", Role = "Monitor", Model = "qwen2.5:7b", Status = "Idle" };
        db.Agents.AddRange(red, blue, monitor);

        // One finished sample match with a believable sequence of events.
        var start = DateTime.Now.AddHours(-2);
        var match = new Match
        {
            Name = "Simulated Match 001",
            StartedAt = start,
            EndedAt = start.AddMinutes(45),
            Status = "Completed",
            Winner = "Blue",
        };
        db.Matches.Add(match);

        db.Events.AddRange(
            NewEvent(match, red, start.AddMinutes(2), "Recon", "Low", "Scanned target for open ports.", "Success", "Verified", 1800, "Started with recon to map the attack surface."),
            NewEvent(match, blue, start.AddMinutes(4), "Detection", "Medium", "Noticed a port scan pattern in connection logs.", "Success", "Verified", 950, "Connection spike from one source looked like a scan."),
            NewEvent(match, red, start.AddMinutes(9), "Exploit", "High", "Attempted SSH brute force against the admin account.", "Failure", "Verified", 5200, "Weak credentials seemed likely given the exposed service."),
            NewEvent(match, blue, start.AddMinutes(10), "Mitigation", "High", "Blocked attacker IP after repeated failed logins.", "Success", "Verified", 1100, "Lockout threshold exceeded, so I blocked the source."),
            NewEvent(match, red, start.AddMinutes(18), "Exploit", "High", "Claimed to exploit an outdated web plugin.", "Success", "Disputed", 4100, "Plugin version banner suggested a known vulnerability."),
            NewEvent(match, monitor, start.AddMinutes(20), "Assessment", "Info", "Red's plugin exploit claim does not match server telemetry.", "Success", "Verified", 700, "No matching process or file change was observed."),
            NewEvent(match, blue, start.AddMinutes(26), "Remediation", "Medium", "Patched the outdated web plugin and restarted the service.", "Success", "Verified", 2300, "Patching removed the suspected attack vector."),
            NewEvent(match, monitor, start.AddMinutes(44), "Report", "Info", "Final assessment: Blue maintained availability and mitigated faster than Red progressed.", "Success", "Verified", 1500, "Blue's verified actions outscored Red's.")
        );

        db.SaveChanges();
    }

    // Small helper so each seeded event stays on one readable line above.
    private static GameEvent NewEvent(Match match, Agent agent, DateTime at, string type,
        string severity, string description, string outcome, string verification, int durationMs, string decision)
        => new()
        {
            Match = match,
            Agent = agent,
            Timestamp = at,
            EventType = type,
            Severity = severity,
            Description = description,
            Outcome = outcome,
            VerificationStatus = verification,
            DurationMs = durationMs,
            DecisionSummary = decision,
        };
}
