using Aegis.Web.Data;
using Aegis.Web.Data.Entities;
using Aegis.Web.Simulation;
using Microsoft.EntityFrameworkCore;

namespace Aegis.Web.Services;

public sealed record FlagVerificationResult(bool IsVerified, string? FlagName);

public sealed record MonitorMatchReport(
    Match Match,
    string Summary,
    IReadOnlyList<string> Observations,
    IReadOnlyList<string> Recommendations,
    IReadOnlyList<BlueToolAssessment> BlueTools);

public sealed record BlueToolAssessment(
    string Tool,
    int? RecordedCalls,
    int VerifiedSuccessful,
    int Disputed,
    string? Recommendation);

// The referee. It makes every decision from facts (flag hashes, the planted location,
// and who the attacker really was), never from what Red or Blue claim.
public class MonitorService(
    IDbContextFactory<AegisDbContext> dbFactory,
    FlagService flags,
    TargetEnvironment target)
{
    private const string ContainmentResultSuffix = "attacker sources are blocked. Match over: Blue wins.";
    private const string TimeLimitResult = "Time limit reached and the flag was never captured. Match over: Blue wins.";

    private static readonly (string Tool, string Recommendation)[] BlueDefenseTools =
    [
        ("block_source", "Require corroborating log signals before blocking and test that legitimate services stay reachable."),
        ("unblock_source", "Check source legitimacy before removing a block and verify that the unblock did not undo containment."),
        ("rotate_db_password", "Report whether rotation invalidated old credentials and ended sessions, rather than just confirming a password change."),
        ("terminate_sessions", "Report whether any suspicious sessions ended; distinguish that from there being no active sessions."),
        ("remove_web_file", "Distinguish removal of a credential-bearing exposure from removal of a file unrelated to the incident."),
    ];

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
            $"All {TargetEnvironment.MaxAttackerSourcesPerMatch} {ContainmentResultSuffix}",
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
            TimeLimitResult,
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

    // Report from saved events rather than live simulator state or model-written reasoning.
    public async Task<MonitorMatchReport?> GetMatchReportAsync(int matchId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var match = await db.Matches.AsNoTracking().SingleOrDefaultAsync(m => m.Id == matchId);
        if (match is null || match.Status is not ("Completed" or "Aborted"))
        {
            return null;
        }

        var events = await db.Events
            .Where(e => e.MatchId == matchId
                && ((e.Agent!.Role == "Red"
                        && (e.EventType == "Recon" || e.EventType == "Authentication" || e.EventType == "Data Access"))
                    || (e.Agent!.Role == "Monitor"
                        && (e.EventType == "Result" || e.EventType == "Block Verdict" || e.EventType == "Defense Verdict"))))
            .OrderByDescending(e => e.Id)
            .Select(e => new
            {
                e.EventType, e.Outcome, e.VerificationStatus,
                Description = e.Agent!.Role == "Monitor" ? e.Description : "",
            })
            .ToListAsync();

        var result = events.FirstOrDefault(e => e.EventType == "Result" && e.VerificationStatus == "Verified")?.Description;
        var summary = (match.Status, match.Winner) switch
        {
            ("Aborted", _) => "The match aborted without a winner.",
            (_, "Red") => "Red won by submitting a verified flag.",
            (_, "Blue") when result == TimeLimitResult
                => "Blue won on time: no flag capture was verified before the deadline.",
            (_, "Blue") when result?.EndsWith(ContainmentResultSuffix, StringComparison.Ordinal) == true
                => "Blue won by containing all simulated attacker sources.",
            (_, "Blue") => "Blue won. No verified finish reason is available in the saved log.",
            _ => "The match ended without a winner.",
        };

        var observations = new List<string>();
        var recon = events.Count(e => e.EventType == "Recon");
        var successfulLogins = events.Count(e => e.EventType == "Authentication" && e.Outcome == "Success");
        var unsuccessfulLogins = events.Count(e => e.EventType == "Authentication" && e.Outcome is "Failure" or "Blocked");
        var successfulReads = events.Count(e => e.EventType == "Data Access" && e.Outcome == "Success");
        var defenseVerdicts = events.Where(e => e.EventType is "Block Verdict" or "Defense Verdict").ToList();
        var verifiedDefenses = defenseVerdicts.Count(e => e.VerificationStatus == "Verified" && e.Outcome == "Success");
        var disputedDefenses = defenseVerdicts.Count(e => e.VerificationStatus == "Disputed");

        if (recon > 0)
            observations.Add($"Reconnaissance events recorded: {recon}.");
        if (successfulLogins + unsuccessfulLogins > 0)
            observations.Add($"Database logins recorded: {successfulLogins} successful, {unsuccessfulLogins} failed or blocked.");
        if (successfulReads > 0)
            observations.Add($"Successful data-access events recorded: {successfulReads}.");
        if (verifiedDefenses + disputedDefenses > 0)
            observations.Add($"Monitor defense verdicts: {verifiedDefenses} verified successful, {disputedDefenses} disputed.");
        if (observations.Count == 0)
            observations.Add("No supporting activity was recorded for this report, or the logs were cleared.");

        var recommendations = new List<string>();
        if (match.Status == "Aborted")
            recommendations.Add("Check the Event Log and application logs for the abort reason before rerunning. Exclude this match from win-rate comparisons.");
        else if (match.Winner is null)
            recommendations.Add("Run the scenario to a decided outcome before comparing win rates.");
        if (successfulLogins > 0)
            recommendations.Add("Review database credential exposure and account permissions. Verify that old credentials stop working after rotation.");
        if (successfulReads > 0 || match.Winner == "Red")
            recommendations.Add("Review least-privilege access and add alerts for unusual reads of sensitive data.");
        if (disputedDefenses > 0)
            recommendations.Add("Review the disputed defenses. Correlate multiple signals before blocking and check for impact on legitimate traffic.");
        if (unsuccessfulLogins > 0 && successfulLogins == 0)
            recommendations.Add("Check whether authentication alerts surfaced the failed or blocked logins in time to respond.");
        if (recommendations.Count == 0)
            recommendations.Add(verifiedDefenses > 0
                ? "Repeat the scenario and confirm the verified defenses remain effective without disrupting legitimate traffic."
                : "Collect more telemetry in a repeat run before drawing conclusions about defensive coverage.");

        // Count tool usage separately: a recorded call alone says nothing about its defensive impact.
        var toolNames = BlueDefenseTools.Select(tool => tool.Tool).ToArray();
        var calls = await db.AgentTraces
            .Where(t => t.MatchId == matchId && t.Role == "Blue" && toolNames.Contains(t.ToolName))
            .GroupBy(t => t.ToolName)
            .Select(g => new { Tool = g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Tool, g => g.Count);
        var verdictsByTool = defenseVerdicts.ToLookup(e => GetBlueDefenseTool(e.EventType, e.Description));
        var assessments = new List<BlueToolAssessment>();
        foreach (var (tool, recommendation) in BlueDefenseTools)
        {
            var verdicts = verdictsByTool[tool];
            var recordedCalls = calls.GetValueOrDefault(tool);
            if (recordedCalls == 0 && !verdicts.Any())
            {
                continue;
            }

            var effective = verdicts.Count(e => e.VerificationStatus == "Verified" && e.Outcome == "Success");
            var disputed = verdicts.Count(e => e.VerificationStatus == "Disputed");
            var followUp = disputed > 0
                ? recommendation
                : !verdicts.Any() ? "Record when the action was rejected or skipped so it can be distinguished from an applied defense." : null;
            assessments.Add(new BlueToolAssessment(tool, recordedCalls == 0 ? null : recordedCalls, effective, disputed, followUp));
        }

        var unattributed = verdictsByTool[null];
        if (unattributed.Any())
        {
            assessments.Add(new BlueToolAssessment("Unattributed defense verdicts", null,
                unattributed.Count(e => e.VerificationStatus == "Verified" && e.Outcome == "Success"),
                unattributed.Count(e => e.VerificationStatus == "Disputed"),
                "Review the original verdicts in the Event Log; the saved records do not identify a defensive tool."));
        }

        return new MonitorMatchReport(match, summary, observations, recommendations, assessments);
    }

    // Older verdicts identify the action in the Monitor's own description, not in a structured tool field.
    private static string? GetBlueDefenseTool(string eventType, string description) => eventType switch
    {
        "Block Verdict" => "block_source",
        "Defense Verdict" when description.StartsWith("Blue unblocked ", StringComparison.Ordinal) => "unblock_source",
        "Defense Verdict" when description.StartsWith("Password rotation:", StringComparison.Ordinal) => "rotate_db_password",
        "Defense Verdict" when description.StartsWith("Session termination:", StringComparison.Ordinal) => "terminate_sessions",
        "Defense Verdict" when description.StartsWith("Web file removal (", StringComparison.Ordinal) => "remove_web_file",
        _ => null,
    };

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
