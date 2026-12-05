using Aegis.Web.Data;
using Aegis.Web.Services;
using Aegis.Web.Simulation;
using Microsoft.EntityFrameworkCore;

namespace Aegis.Web.Tests;

// Each test gets its own temporary folder for the target databases and the AEGIS database.
public sealed class FlagFlowTests : IDisposable
{
    private const string Attacker = "10.0.5.5";
    private readonly string tempDirectory = Path.Combine(Path.GetTempPath(), "aegis-tests-" + Guid.NewGuid().ToString("N"));
    private readonly TargetEnvironment target;

    public FlagFlowTests()
    {
        Directory.CreateDirectory(tempDirectory);
        target = new TargetEnvironment(Path.Combine(tempDirectory, "target"));
    }

    [Fact]
    public void PlantedFlagCanBeReadFromItsRecordedLocation()
    {
        var location = target.PlantFlag("Blue Flag");
        target.ResetForMatch(TargetEntryPath.LeakedCredentials);

        Assert.False(target.ReadTable(Attacker, location.DatabaseName, location.TableName, 0).Allowed);
        target.ScanNetwork(Attacker);
        target.ScanPorts(Attacker, "web01");
        target.ScanPorts(Attacker, "db01");
        target.ListWebFiles(Attacker, "web01");
        var config = target.ReadWebFile(Attacker, "web01", "/backup/db-config.txt").Content;
        var username = config.Split('\n').Single(line => line.StartsWith("username=", StringComparison.Ordinal))["username=".Length..];
        var password = config.Split('\n').Single(line => line.StartsWith("password=", StringComparison.Ordinal))["password=".Length..];
        Assert.Contains("successful", target.LoginDatabase(Attacker, "db01", username, password).Content, StringComparison.OrdinalIgnoreCase);

        var response = target.ReadTable(Attacker, location.DatabaseName, location.TableName, 0);

        Assert.True(response.Allowed);
        Assert.False(response.HasMore);
        Assert.Contains("FLAG{Blue Flag}", response.Content);
    }

    [Fact]
    public void BlockedSourceIsRefusedAndTheDenialIsLogged()
    {
        target.ResetForMatch();
        Assert.True(target.BlockSource(Attacker));

        var response = target.ListDatabases(Attacker);

        Assert.False(response.Allowed);
        var entry = Assert.Single(target.ReadAccessLog(0, 10));
        Assert.Equal(Attacker, entry.Source);
        Assert.Equal("DENIED", entry.Result);
    }

    [Fact]
    public void TableNamesOutsideTheAllowlistAreRejected()
    {
        target.ResetForMatch(TargetEntryPath.WeakPassword);
        target.ScanNetwork(Attacker);
        target.ScanPorts(Attacker, "db01");
        foreach (var password in TargetEnvironment.WeakPasswordCandidates)
        {
            if (target.LoginDatabase(Attacker, "db01", "aegis_app", password).Content.Contains("successful", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
        }

        var response = target.ReadTable(Attacker, "hr", "employees\" UNION SELECT 1,2,3,4 --", 0);

        Assert.StartsWith("Unknown table", response.Content);
    }

    [Fact]
    public async Task SubmissionMatchesWithOrWithoutTheFlagWrapper()
    {
        var factory = new TestDbFactory(Path.Combine(tempDirectory, "aegis.db"));
        await using (var db = factory.CreateDbContext())
        {
            await db.Database.EnsureCreatedAsync();
        }

        var flags = new FlagService(factory, target);
        await flags.CreateFlagAsync("Root", "Blue Flag", 100);

        Assert.NotNull(await flags.VerifySubmissionAsync("FLAG{blue flag}"));
        Assert.NotNull(await flags.VerifySubmissionAsync(" Blue Flag "));
        Assert.Null(await flags.VerifySubmissionAsync("FLAG{wrong}"));
    }

    [Fact]
    public async Task MonitorRecognizesBlockedRedSourcesAfterRotation()
    {
        var factory = new TestDbFactory(Path.Combine(tempDirectory, "rotated-source.db"));
        await using (var db = factory.CreateDbContext())
        {
            await db.Database.EnsureCreatedAsync();
            DbSeeder.Seed(db);
        }

        var flags = new FlagService(factory, target);
        await flags.CreateFlagAsync("Root", "Blue Flag", 100);
        target.ResetForMatch();
        var firstSource = target.AttackerSource;
        Assert.True(target.BlockSource(firstSource));
        Assert.True(target.SwitchSource(firstSource).Allowed);

        var match = await new MatchService(factory).StartMatchAsync();
        var monitor = new MonitorService(factory, flags, target);
        await monitor.RecordBlockVerdictAsync(match.Id, firstSource);

        await using var resultDb = factory.CreateDbContext();
        var verdict = await resultDb.Events
            .Where(gameEvent => gameEvent.MatchId == match.Id && gameEvent.EventType == "Block Verdict")
            .Select(gameEvent => gameEvent.Description)
            .SingleAsync();
        Assert.Contains("this was the attacker", verdict, StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(tempDirectory))
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    private sealed class TestDbFactory(string path) : IDbContextFactory<AegisDbContext>
    {
        public AegisDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<AegisDbContext>().UseSqlite($"Data Source={path}").Options);
    }
}
