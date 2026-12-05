using Aegis.Web.Data;
using Aegis.Web.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Aegis.Web.Services;

// Owns match lifecycle changes so the dashboard cannot create conflicting active matches.
public class MatchService(IDbContextFactory<AegisDbContext> dbFactory)
{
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
}
