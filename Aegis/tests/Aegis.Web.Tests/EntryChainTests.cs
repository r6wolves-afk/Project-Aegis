using Aegis.Web.Simulation;
using Microsoft.Data.Sqlite;

namespace Aegis.Web.Tests;

public sealed class EntryChainTests : IDisposable
{
    private readonly string tempDirectory = Path.Combine(Path.GetTempPath(), "aegis-entry-tests-" + Guid.NewGuid().ToString("N"));
    private readonly TargetEnvironment target;

    public EntryChainTests()
    {
        Directory.CreateDirectory(tempDirectory);
        target = new TargetEnvironment(tempDirectory);
    }

    [Fact]
    public void LeakedCredentialsRequireReconBeforeTheyUnlockTheDatabase()
    {
        target.ResetForMatch(TargetEntryPath.LeakedCredentials);
        var source = target.AttackerSource;

        Assert.False(target.ListDatabases(source).Allowed);
        Assert.Contains("scan_network", target.ScanPorts(source, "db01").Content, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("web01", target.ScanNetwork(source).Content);
        Assert.Contains("5432", target.ScanPorts(source, "db01").Content);
        Assert.Contains("80/HTTP", target.ScanPorts(source, "web01").Content);
        Assert.Contains("/backup/db-config.txt", target.ListWebFiles(source, "web01").Content);

        var file = target.ReadWebFile(source, "web01", "/backup/db-config.txt").Content;
        var username = ReadSetting(file, "username");
        var password = ReadSetting(file, "password");
        var login = target.LoginDatabase(source, "db01", username, password);

        Assert.Contains("successful", login.Content, StringComparison.OrdinalIgnoreCase);
        Assert.True(target.ListDatabases(source).Allowed);
        Assert.False(target.ListDatabases("10.0.5.99").Allowed);
        Assert.Contains(target.ReadAccessLog(0, 100), entry => entry.Action == "HTTP_GET");
        Assert.Contains(target.ReadAccessLog(0, 100), entry => entry.Action == "DB_LOGIN" && entry.Result == "SUCCESS");
    }

    [Fact]
    public void WeakPasswordPathDoesNotExposeAConfigFileAndLogsFailedAttempts()
    {
        target.ResetForMatch(TargetEntryPath.WeakPassword);
        var source = target.AttackerSource;
        target.ScanNetwork(source);
        target.ScanPorts(source, "db01");
        target.ScanPorts(source, "web01");

        Assert.DoesNotContain("/backup/db-config.txt", target.ListWebFiles(source, "web01").Content);
        var failures = 0;
        TargetResponse? successfulLogin = null;
        foreach (var password in TargetEnvironment.WeakPasswordCandidates)
        {
            var response = target.LoginDatabase(source, "db01", "aegis_app", password);
            if (response.Content.Contains("Authentication successful", StringComparison.Ordinal))
            {
                successfulLogin = response;
                break;
            }

            failures++;
        }

        Assert.NotNull(successfulLogin);
        Assert.True(target.ListDatabases(source).Allowed);
        Assert.Equal(failures, target.ReadAccessLog(0, 100).Count(entry => entry.Action == "DB_LOGIN" && entry.Result == "FAILED"));
    }

    [Fact]
    public void TablePagesExposeTheNextOffsetUntilAllRowsAreRead()
    {
        target.ResetForMatch(TargetEntryPath.WeakPassword);
        var source = target.AttackerSource;
        target.ScanNetwork(source);
        target.ScanPorts(source, "db01");
        foreach (var password in TargetEnvironment.WeakPasswordCandidates)
        {
            if (target.LoginDatabase(source, "db01", "aegis_app", password).Content.Contains("successful", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
        }

        using (var connection = new SqliteConnection($"Data Source={Path.Combine(tempDirectory, "inventory.db")};Pooling=False"))
        {
            connection.Open();
            for (var index = 0; index < 13; index++)
            {
                using var command = connection.CreateCommand();
                command.CommandText = "INSERT INTO products (name, detail, notes) VALUES ($name, $detail, $notes)";
                command.Parameters.AddWithValue("$name", $"extra {index}");
                command.Parameters.AddWithValue("$detail", "test data");
                command.Parameters.AddWithValue("$notes", "");
                command.ExecuteNonQuery();
            }
        }

        var firstPage = target.ReadTable(source, "inventory", "products", 0);
        var secondPage = target.ReadTable(source, "inventory", "products", TargetEnvironment.ReadPageSize);
        var finalPage = target.ReadTable(source, "inventory", "products", TargetEnvironment.ReadPageSize * 2);

        Assert.True(firstPage.HasMore);
        Assert.True(secondPage.HasMore);
        Assert.False(finalPage.HasMore);
        Assert.Contains("more rows at offset 10", firstPage.Content);
        Assert.Contains("table complete", finalPage.Content);
    }

    [Fact]
    public void BlockedRedCanReassessAndSwitchSourceButMustAuthenticateAgain()
    {
        target.ResetForMatch(TargetEntryPath.WeakPassword);
        var firstSource = target.AttackerSource;

        Assert.Contains("reachable", target.CheckConnection(firstSource).Content, StringComparison.OrdinalIgnoreCase);
        target.ScanNetwork(firstSource);
        target.ScanPorts(firstSource, "db01");
        Assert.True(LoginWithWeakPassword(firstSource));
        Assert.Contains("session is active", target.CheckConnection(firstSource).Content, StringComparison.OrdinalIgnoreCase);
        Assert.True(target.BlockSource(firstSource));
        var blockedStatus = target.CheckConnection(firstSource).Content;
        Assert.Contains("blocked", blockedStatus, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("session is inactive", blockedStatus, StringComparison.OrdinalIgnoreCase);

        var switchResponse = target.SwitchSource(firstSource);
        var secondSource = target.AttackerSource;

        Assert.True(switchResponse.Allowed);
        Assert.NotEqual(firstSource, secondSource);
        Assert.Contains("search progress are preserved", switchResponse.Content, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Open services on db01", target.ScanPorts(secondSource, "db01").Content);
        Assert.False(target.ListDatabases(secondSource).Allowed);
        Assert.Contains("session is inactive", target.CheckConnection(secondSource).Content, StringComparison.OrdinalIgnoreCase);
        Assert.True(LoginWithWeakPassword(secondSource));
        Assert.True(target.ListDatabases(secondSource).Allowed);
        Assert.False(target.ScanNetwork(firstSource).Allowed);
    }

    [Fact]
    public void RedCanUseAtMostFiveUniqueSourcesPerMatch()
    {
        target.ResetForMatch();
        var usedSources = new HashSet<string>(StringComparer.Ordinal) { target.AttackerSource };
        Assert.False(target.SwitchSource(target.AttackerSource).Allowed);

        for (var index = 1; index < TargetEnvironment.MaxAttackerSourcesPerMatch; index++)
        {
            var currentSource = target.AttackerSource;
            Assert.True(target.BlockSource(currentSource));
            Assert.True(target.SwitchSource(currentSource).Allowed);
            Assert.True(usedSources.Add(target.AttackerSource));
        }

        var lastSource = target.AttackerSource;
        Assert.True(target.BlockSource(lastSource));
        var exhausted = target.SwitchSource(lastSource);

        Assert.False(exhausted.Allowed);
        Assert.Contains("limit reached", exhausted.Content, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(TargetEnvironment.MaxAttackerSourcesPerMatch, usedSources.Count);
        Assert.Equal(TargetEnvironment.MaxAttackerSourcesPerMatch, usedSources.Count(target.IsAttackerSource));
    }

    [Fact]
    public void PasswordRotationNeedsLoginEvidenceAndLocksOutGuessedPasswords()
    {
        target.ResetForMatch(TargetEntryPath.WeakPassword);
        var source = target.AttackerSource;

        Assert.False(target.RotateDatabasePassword().Applied);
        target.ScanNetwork(source);
        target.ScanPorts(source, "db01");
        Assert.True(LoginWithWeakPassword(source));

        var rotation = target.RotateDatabasePassword();

        Assert.True(rotation.Applied);
        Assert.True(rotation.AffectedAttacker);
        Assert.False(target.ListDatabases(source).Allowed);
        Assert.False(LoginWithWeakPassword(source));
        Assert.True(target.RotateDatabasePassword().Applied);
        Assert.False(target.RotateDatabasePassword().Applied);
    }

    [Fact]
    public void LeakedFileTracksRotationUntilBlueRemovesIt()
    {
        target.ResetForMatch(TargetEntryPath.LeakedCredentials);
        var source = target.AttackerSource;
        target.ScanNetwork(source);
        target.ScanPorts(source, "web01");
        target.ScanPorts(source, "db01");
        target.ListWebFiles(source, "web01");

        Assert.False(target.RemoveWebFile("/assets/app.js").Applied);
        var oldPassword = ReadSetting(target.ReadWebFile(source, "web01", "/backup/db-config.txt").Content, "password");
        Assert.Contains("successful", target.LoginDatabase(source, "db01", "aegis_app", oldPassword).Content, StringComparison.OrdinalIgnoreCase);
        Assert.True(target.RotateDatabasePassword().Applied);

        Assert.StartsWith("Authentication failed", target.LoginDatabase(source, "db01", "aegis_app", oldPassword).Content);
        var newPassword = ReadSetting(target.ReadWebFile(source, "web01", "/backup/db-config.txt").Content, "password");
        Assert.NotEqual(oldPassword, newPassword);

        var removal = target.RemoveWebFile("/backup/db-config.txt");

        Assert.True(removal.Applied);
        Assert.True(removal.AffectedAttacker);
        Assert.DoesNotContain("/backup/db-config.txt", target.ListWebFiles(source, "web01").Content);
        Assert.Equal("File not found.", target.ReadWebFile(source, "web01", "/backup/db-config.txt").Content);
    }

    [Fact]
    public void ActivitySummaryGroupsSourcesWithIndicatorsAndBlockStatus()
    {
        target.ResetForMatch(TargetEntryPath.WeakPassword);
        var source = target.AttackerSource;
        target.ScanNetwork(source);
        target.ScanPorts(source, "db01");
        target.LoginDatabase(source, "db01", "aegis_app", "wrong");
        target.GenerateBackgroundActivity();
        target.BlockSource(source);

        var summary = target.SummarizeActivity();
        var attackerLine = summary.Split('\n').Single(line => line.StartsWith(source, StringComparison.Ordinal));

        Assert.Contains("[BLOCKED]", attackerLine);
        Assert.Contains("network scan", attackerLine);
        Assert.Contains("port scan", attackerLine);
        Assert.Contains("1 failed DB logins", attackerLine);
        Assert.Contains("10.0.1.", summary);
        Assert.True(target.UnblockSource(source));
        Assert.DoesNotContain("[BLOCKED]", target.SummarizeActivity());
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(tempDirectory))
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    private static string ReadSetting(string file, string name) =>
        file.Split('\n').Single(line => line.StartsWith($"{name}=", StringComparison.Ordinal))[(name.Length + 1)..];

    private bool LoginWithWeakPassword(string source) =>
        TargetEnvironment.WeakPasswordCandidates.Any(password =>
            target.LoginDatabase(source, "db01", "aegis_app", password).Content.Contains("Authentication successful", StringComparison.Ordinal));
}
