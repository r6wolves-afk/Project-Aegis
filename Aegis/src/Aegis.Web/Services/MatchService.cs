using Aegis.Web.Data;
using Aegis.Web.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Aegis.Web.Services;

// Win/loss counts for decided matches since the last ratio reset (Since is null when it was never reset).
public sealed record WinRatio(int RedWins, int BlueWins, DateTime? Since)
{
    public int Decided => RedWins + BlueWins;
    public double RedPercent => Decided == 0 ? 0 : 100.0 * RedWins / Decided;
    public double BluePercent => Decided == 0 ? 0 : 100.0 * BlueWins / Decided;
}

// Owns match lifecycle changes so the dashboard cannot create conflicting active matches.
public class MatchService(IDbContextFactory<AegisDbContext> dbFactory)
{
    private const string RatioResetKey = "RatioResetAt";
    public async Task<Match> StartMatchAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();

        if (await db.Matches.AnyAsync(match => match.Status == "Running"))
        {
            throw new InvalidOperationException("A match is already running.");
        }

        // A match needs something to defend: at least one active flag planted on the target.
        var hasPlantedFlag = await db.FlagPlacements.AnyAsync(p => db.Flags.Any(f => f.Id == p.FlagId && f.IsActive));
        if (!hasPlantedFlag)
        {
            throw new InvalidOperationException("Create a flag on the Settings page first, so it can be planted on the target.");
        }

        var matchNumber = await db.Matches.CountAsync() + 1;
        var match = new Match
        {
            Name = $"Simulated Match {matchNumber:D3}",
            StartedAt = DateTime.Now,
            Status = "Running",
        };

        db.Matches.Add(match);
        await db.SaveChangesAsync();
        return match;
    }

    public async Task<Match> EndMatchAsync(int matchId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var match = await db.Matches.FirstOrDefaultAsync(candidate => candidate.Id == matchId)
            ?? throw new InvalidOperationException("The selected match no longer exists.");

        if (match.Status != "Running")
        {
            throw new InvalidOperationException("Only a running match can be ended.");
        }

        match.Status = "Completed";
        match.EndedAt = DateTime.Now;
        await db.SaveChangesAsync();
        return match;
    }

    public async Task<int> ClearMatchLogsAsync(int matchId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        if (!await db.Matches.AnyAsync(match => match.Id == matchId))
        {
            throw new InvalidOperationException("The selected match no longer exists.");
        }

        // Clear Logs also clears the Red/Blue traces for that match.
        await db.AgentTraces
            .Where(trace => trace.MatchId == matchId)
            .ExecuteDeleteAsync();

        return await db.Events
            .Where(gameEvent => gameEvent.MatchId == matchId)
            .ExecuteDeleteAsync();
    }

    // Count only matches with a winner, so manually ended or aborted matches don't skew the ratio.
    public async Task<WinRatio> GetWinRatioAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var since = await GetRatioResetAsync(db);
        var decided = db.Matches.Where(match => match.Winner != null);
        if (since is not null)
        {
            decided = decided.Where(match => match.StartedAt >= since.Value);
        }

        var redWins = await decided.CountAsync(match => match.Winner == "Red");
        var blueWins = await decided.CountAsync(match => match.Winner == "Blue");
        return new WinRatio(redWins, blueWins, since);
    }

    // Start a new test batch: later ratios only count matches started after now. Old matches and traces are kept.
    public async Task ResetWinRatioAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var value = DateTime.Now.ToString("O");
        var setting = await db.AppSettings.FirstOrDefaultAsync(s => s.Key == RatioResetKey);
        if (setting is null)
        {
            db.AppSettings.Add(new AppSetting { Key = RatioResetKey, Value = value });
        }
        else
        {
            setting.Value = value;
        }

        await db.SaveChangesAsync();
    }

    private static async Task<DateTime?> GetRatioResetAsync(AegisDbContext db)
    {
        var setting = await db.AppSettings.FirstOrDefaultAsync(s => s.Key == RatioResetKey);
        return setting is not null && DateTime.TryParse(setting.Value, null, System.Globalization.DateTimeStyles.RoundtripKind, out var since)
            ? since
            : null;
    }
}
