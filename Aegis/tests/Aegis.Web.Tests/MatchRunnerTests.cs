using System.Net;
using System.Text;
using Aegis.Web.Agents;
using Aegis.Web.Data;
using Aegis.Web.Services;
using Aegis.Web.Simulation;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aegis.Web.Tests;

public sealed class MatchRunnerTests : IDisposable
{
    private readonly string tempDirectory = Path.Combine(Path.GetTempPath(), "aegis-match-tests-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("Legacy configuration password=secret123", "Legacy configuration password=[redacted]")]
    [InlineData("{\"password\":\"secret123\"}", "{\"password\":\"[redacted]\"}")]
    [InlineData("Captured FLAG{secret} and password=secret123", "Captured FLAG{[redacted]} and password=[redacted]")]
    public void TraceRedactionHidesFlagsAndCredentials(string input, string expected) =>
        Assert.Equal(expected, MatchRunner.Redact(input));

    [Fact]
    public async Task KeysSavedOnAgentPagesAreEncryptedAndOverrideConfiguration()
    {
        Directory.CreateDirectory(tempDirectory);
        var factory = new TestDbFactory(Path.Combine(tempDirectory, "aegis.db"));
        await using (var db = factory.CreateDbContext())
        {
            await db.Database.EnsureCreatedAsync();
        }

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["OPENAI_API_KEY"] = "config-key" })
            .Build();
        var store = new AgentSettingsStore(factory, new EphemeralDataProtectionProvider());
        var agents = new AgentFactory(new TestHttpClientFactory(new HttpClient()), configuration, store);

        await store.SaveAsync("Red", "openai", "gpt-x", "sk-page-key");
        await store.SaveAsync("Blue", "anthropic", "claude-x", null);

        var red = agents.Resolve("Red");
        Assert.Equal(("openai", "gpt-x", "sk-page-key"), (red.Provider, red.Model, red.ApiKey));
        Assert.Contains("Red Agent page", red.KeySource);
        // Blue has no key on its page and none configured for Anthropic, so the match must not start.
        var error = Assert.Throws<InvalidOperationException>(() => agents.Validate("Red", "Blue"));
        Assert.Contains("Blue Agent page", error.Message);

        // Saving again with a blank key keeps the stored key; the database only ever holds the encrypted value.
        await store.SaveAsync("Red", "openai", "gpt-y", "");
        Assert.Equal("sk-page-key", agents.Resolve("Red").ApiKey);
        await using (var db = factory.CreateDbContext())
        {
            var stored = await db.AppSettings.SingleAsync(s => s.Key == "Agents:Red:ApiKey");
            Assert.DoesNotContain("sk-page-key", stored.Value);
        }

        // Removing the page key falls back to configuration.
        await store.RemoveApiKeyAsync("Red");
        Assert.Equal("config-key", agents.Resolve("Red").ApiKey);
    }

    [Fact]
    public async Task AgentsRunConcurrentlyAndTimeLimitAwardsBlueTheWin()
    {
        Directory.CreateDirectory(tempDirectory);
        var target = new TargetEnvironment(Path.Combine(tempDirectory, "target"));
        var factory = new TestDbFactory(Path.Combine(tempDirectory, "aegis.db"));
        await using (var db = factory.CreateDbContext())
        {
            await db.Database.EnsureCreatedAsync();
            DbSeeder.Seed(db);
        }

        var flags = new FlagService(factory, target);
        await flags.CreateFlagAsync("Test Flag", "test phrase", 100);
        var matches = new MatchService(factory);
        var match = await matches.StartMatchAsync();
        var handler = new ConcurrentChatHandler();
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:11434/") };
        using var services = new ServiceCollection()
            .AddScoped(_ => new MonitorService(factory, flags, target))
            .BuildServiceProvider();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Match:TimeLimitSeconds"] = "2",
                ["Ollama:Model"] = "test-model",
            })
            .Build();
        var testHttpFactory = new TestHttpClientFactory(httpClient);
        var agentFactory = new AgentFactory(testHttpFactory, configuration,
            new AgentSettingsStore(factory, new EphemeralDataProtectionProvider()));
        var runner = new MatchRunner(factory, services.GetRequiredService<IServiceScopeFactory>(),
            target, configuration, agentFactory, NullLogger<MatchRunner>.Instance);

        runner.Start(match.Id);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        var finished = false;
        while (DateTime.UtcNow < deadline && !finished)
        {
            await using var db = factory.CreateDbContext();
            var current = await db.Matches.SingleAsync(candidate => candidate.Id == match.Id);
            var activeAgents = await db.Agents.CountAsync(agent => agent.Status == "Active");
            finished = current.Status == "Completed" && activeAgents == 0;
            if (!finished)
            {
                await Task.Delay(25);
            }
        }

        await using (var db = factory.CreateDbContext())
        {
            var completed = await db.Matches.SingleAsync(candidate => candidate.Id == match.Id);
            Assert.True(finished, "The timed match did not finish.");
            Assert.Equal("Blue", completed.Winner);
            Assert.True(handler.MaxConcurrentRequests >= 2, "Red and Blue did not issue overlapping Ollama requests.");
            var traceRoles = await db.AgentTraces.Select(trace => trace.Role).Distinct().ToListAsync();
            Assert.Contains("Red", traceRoles);
            Assert.Contains("Blue", traceRoles);
        }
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

    private sealed class TestHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class ConcurrentChatHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource bothAgentsArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int activeRequests;
        private int requestCount;
        private int maxConcurrentRequests;

        public int MaxConcurrentRequests => Volatile.Read(ref maxConcurrentRequests);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var active = Interlocked.Increment(ref activeRequests);
            UpdateMaximum(active);
            try
            {
                if (Interlocked.Increment(ref requestCount) <= 2)
                {
                    if (active >= 2)
                    {
                        bothAgentsArrived.TrySetResult();
                    }

                    await bothAgentsArrived.Task.WaitAsync(cancellationToken);
                }

                await Task.Delay(50, cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"message":{"role":"assistant","content":"Continuing."}}""",
                        Encoding.UTF8, "application/json"),
                };
            }
            finally
            {
                Interlocked.Decrement(ref activeRequests);
            }
        }

        private void UpdateMaximum(int active)
        {
            var current = Volatile.Read(ref maxConcurrentRequests);
            while (active > current)
            {
                var previous = Interlocked.CompareExchange(ref maxConcurrentRequests, active, current);
                if (previous == current)
                {
                    return;
                }

                current = previous;
            }
        }
    }
}
