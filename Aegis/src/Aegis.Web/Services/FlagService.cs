using System.Security.Cryptography;
using System.Text;
using Aegis.Web.Data;
using Aegis.Web.Data.Entities;
using Aegis.Web.Simulation;
using Microsoft.EntityFrameworkCore;

namespace Aegis.Web.Services;

// Stores and verifies CTF flags. AEGIS's own database keeps only a SHA-256 hash,
// so the platform can answer "does this submission match?" without revealing the phrase.
// The readable phrase is planted on the simulated target, where Red has to find it.
// (SHA-256 suits flags; real user passwords would need a slow hash like bcrypt.)
public class FlagService(IDbContextFactory<AegisDbContext> dbFactory, TargetEnvironment target)
{
    public async Task<List<Flag>> GetFlagsAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Flags.OrderByDescending(f => f.CreatedAt).ToListAsync();
    }

    // Monitor/operator view: where each flag was planted, keyed by flag ID.
    public async Task<Dictionary<int, FlagPlacement>> GetPlacementsAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.FlagPlacements.ToDictionaryAsync(p => p.FlagId);
    }

    // Plant the phrase in a random target database, then save the hash and its location.
    public async Task<FlagPlacement> CreateFlagAsync(string name, string secretPhrase, int pointValue)
    {
        var location = target.PlantFlag(secretPhrase);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            var flag = new Flag
            {
                Name = name,
                PhraseHash = HashPhrase(secretPhrase),
                PointValue = pointValue,
                IsActive = true,
                CreatedAt = DateTime.Now,
            };
            db.Flags.Add(flag);
            await db.SaveChangesAsync();

            var placement = new FlagPlacement
            {
                FlagId = flag.Id,
                DatabaseName = location.DatabaseName,
                TableName = location.TableName,
                RowId = location.RowId,
                PlacedAt = DateTime.Now,
            };
            db.FlagPlacements.Add(placement);
            await db.SaveChangesAsync();
            return placement;
        }
        catch
        {
            // Don't leave an orphaned flag on the target if AEGIS couldn't record it.
            target.RemoveFlag(location);
            throw;
        }
    }

    // Check a submitted phrase against every active flag.
    // Red may submit either "phrase" or "FLAG{phrase}"; both count.
    public async Task<Flag?> VerifySubmissionAsync(string submittedPhrase)
    {
        var submittedHash = HashPhrase(UnwrapFlag(submittedPhrase));
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Flags.FirstOrDefaultAsync(f => f.IsActive && f.PhraseHash == submittedHash);
    }

    // Remove the flag from the target as well as from AEGIS.
    public async Task DeleteFlagAsync(int id)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var placement = await db.FlagPlacements.FirstOrDefaultAsync(p => p.FlagId == id);
        if (placement is not null)
        {
            target.RemoveFlag(new FlagLocation(placement.DatabaseName, placement.TableName, placement.RowId));
            db.FlagPlacements.Remove(placement);
            await db.SaveChangesAsync();
        }

        await db.Flags.Where(f => f.Id == id).ExecuteDeleteAsync();
    }

    private static string UnwrapFlag(string phrase)
    {
        var trimmed = phrase.Trim();
        return trimmed.StartsWith("FLAG{", StringComparison.OrdinalIgnoreCase) && trimmed.EndsWith('}')
            ? trimmed[5..^1]
            : trimmed;
    }

    // Normalize then hash, so " My Phrase " and "my phrase" count as the same flag.
    private static string HashPhrase(string phrase)
    {
        var normalized = phrase.Trim().ToLowerInvariant();
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(hashBytes);
    }
}
