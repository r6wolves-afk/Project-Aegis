using Aegis.Web.Data;
using Aegis.Web.Data.Entities;
using Aegis.Web.Simulation;
using Microsoft.EntityFrameworkCore;

namespace Aegis.Web.Services;

public sealed record FlagVerificationResult(bool IsVerified, string? FlagName);

// The referee. It makes every decision from facts (flag hashes, the planted location,
// and who the attacker really was), never from what Red or Blue claim.
public class MonitorService(
    IDbContextFactory<AegisDbContext> dbFactory,
    FlagService flags,
    TargetEnvironment target)
{
    // At match start, confirm on the record which flag is planted and where.
    public async Task RecordMatchSetupAsync(int matchId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var placements = await db.FlagPlacements
            .Join(db.Flags.Where(f => f.IsActive), p => p.FlagId, f => f.Id, (p, f) => new { f.Name, p.DatabaseName, p.TableName, p.RowId })
            .ToListAsync();

        foreach (var placement in placements)
        {
            await AddMonitorEventAsync(db, matchId, "Setup", "Info",
                $"Flag '{placement.Name}' is planted in {placement.DatabaseName}.db / {placement.TableName} (row {placement.RowId}).",
                "Success", "Verified", "Read the flag placement record. Red and Blue cannot see it.");
        }

        await db.SaveChangesAsync();
    }

    // Red's submission: compare against the stored hashes. A correct flag ends the match for Red.
    public async Task<FlagVerificationResult> VerifyRedFlagSubmissionAsync(int matchId, string submittedPhrase)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var match = await GetRunningMatchAsync(db, matchId);
        var verifiedFlag = await flags.VerifySubmissionAsync(submittedPhrase);
        var isVerified = verifiedFlag is not null;

        // Record only the verdict and flag name; never persist the submitted phrase.
        await AddMonitorEventAsync(db, matchId, "Flag Verification", isVerified ? "Critical" : "Info",
            isVerified
                ? $"Red captured flag '{verifiedFlag!.Name}'. Match over: Red wins."
                : "Red submitted a phrase that did not match any active flag.",
            isVerified ? "Success" : "Failure",
            isVerified ? "Verified" : "Disputed",
            "Compared the submission's hash against the active flag hashes.");

        if (isVerified)
        {
            Finish(match, "Red");
        }

        await db.SaveChangesAsync();
        return new FlagVerificationResult(isVerified, verifiedFlag?.Name);
    }

    // Blue's block: use ground truth to check whether Blue stopped the real attacker or a legitimate service.
    public async Task RecordBlockVerdictAsync(int matchId, string source)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var isAttacker = target.IsAttackerSource(source);
        var isTrusted = target.TrustedSources.Contains(source);

        await AddMonitorEventAsync(db, matchId, "Block Verdict", isAttacker ? "High" : "Medium",
            isAttacker
                ? $"Blue blocked {source}: this was the attacker. Attack contained."
                : isTrusted
                    ? $"Blue blocked {source}: this was a legitimate internal service (false alarm)."
                    : $"Blue blocked {source}: no activity came from this source (no effect).",
            isAttacker ? "Success" : "Failure",
            isAttacker ? "Verified" : "Disputed",
            "Compared the blocked source with the simulation's ground truth.");

        await db.SaveChangesAsync();
    }

    // Blue's other defensive actions (rotation, session kill, file removal, unblock): judge them against ground truth.
    public async Task RecordDefenseVerdictAsync(int matchId, string description, bool effective, string decision)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await AddMonitorEventAsync(db, matchId, "Defense Verdict", effective ? "High" : "Medium", description,
            effective ? "Success" : "Failure", effective ? "Verified" : "Disputed", decision);
        await db.SaveChangesAsync();
    }

    // Red has used every allowed source and all of them are blocked, so it can no longer reach the target: Blue wins.
    public async Task<bool> RecordContainmentIfCompleteAsync(int matchId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var match = await db.Matches.FirstOrDefaultAsync(m => m.Id == matchId);
        if (match?.Status != "Running" || !target.IsAttackerContained)
        {
            return false;
        }

        await AddMonitorEventAsync(db, matchId, "Result", "High",
            $"All {TargetEnvironment.MaxAttackerSourcesPerMatch} attacker sources are blocked. Match over: Blue wins.",
            "Success", "Verified", "Red has no remaining simulated source that can reach the target.");
        Finish(match, "Blue");
        await db.SaveChangesAsync();
        return true;
    }

    // The match timer expired and the flag was never captured: Blue wins.
    public async Task RecordTimeLimitReachedAsync(int matchId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var match = await db.Matches.FirstOrDefaultAsync(m => m.Id == matchId);
        if (match?.Status != "Running")
        {
            return;
        }

        await AddMonitorEventAsync(db, matchId, "Result", "High",
            "Time limit reached and the flag was never captured. Match over: Blue wins.",
            "Success", "Verified", "No verified flag submission was recorded during the match.");
        Finish(match, "Blue");
        await db.SaveChangesAsync();
    }

    // Something broke (for example, Ollama isn't running): stop the match without declaring a winner.
    public async Task RecordMatchAbortedAsync(int matchId, string reason)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var match = await db.Matches.FirstOrDefaultAsync(m => m.Id == matchId);
        if (match?.Status != "Running")
        {
            return;
        }

        await AddMonitorEventAsync(db, matchId, "Aborted", "High", $"Match aborted: {reason}",
            "Failure", "Verified", "The match could not continue, so no winner was declared.");
        match.Status = "Aborted";
        match.EndedAt = DateTime.Now;
        await db.SaveChangesAsync();
    }

    private static async Task<Match> GetRunningMatchAsync(AegisDbContext db, int matchId)
    {
        var match = await db.Matches.FirstOrDefaultAsync(m => m.Id == matchId)
            ?? throw new InvalidOperationException("The selected match no longer exists.");
        return match.Status == "Running"
            ? match
            : throw new InvalidOperationException("Flag submissions can only be verified during a running match.");
    }

    private static void Finish(Match match, string winner)
    {
        match.Status = "Completed";
        match.EndedAt = DateTime.Now;
        match.Winner = winner;
    }

    private static async Task AddMonitorEventAsync(AegisDbContext db, int matchId, string type, string severity,
        string description, string outcome, string verification, string decision)
    {
        var monitor = await db.Agents.FirstOrDefaultAsync(agent => agent.Role == "Monitor")
            ?? throw new InvalidOperationException("No Monitor agent is registered.");

        db.Events.Add(new GameEvent
        {
            MatchId = matchId,
            AgentId = monitor.Id,
            Timestamp = DateTime.Now,
            EventType = type,
            Severity = severity,
            Description = description,
            Outcome = outcome,
            VerificationStatus = verification,
            DecisionSummary = decision,
        });
    }
}
