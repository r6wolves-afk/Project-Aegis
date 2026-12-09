using Aegis.Web.Agents;
using Aegis.Web.Components;
using Aegis.Web.Data;
using Aegis.Web.Services;
using Aegis.Web.Simulation;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

// Register the SQLite database. A factory (rather than a single shared context)
// is the recommended pattern for Blazor Server, where many UI circuits run at once.
var connectionString = builder.Configuration.GetConnectionString("AegisDb") ?? "Data Source=aegis.db";
builder.Services.AddDbContextFactory<AegisDbContext>(options => options.UseSqlite(connectionString));

// Application services.
builder.Services.AddScoped<FlagService>();
builder.Services.AddScoped<MatchService>();
builder.Services.AddScoped<MonitorService>();

// The simulated target: SQLite databases kept apart from aegis.db, where the flag gets planted.
var targetDirectory = Path.Combine(builder.Environment.ContentRootPath, builder.Configuration["TargetSim:DataDirectory"] ?? "TargetData");
builder.Services.AddSingleton(new TargetEnvironment(targetDirectory));

// Red and Blue each use a provider (Ollama, OpenAI or Anthropic) chosen on their agent page or in configuration;
// the runner drives one match at a time.
builder.Services.AddHttpClient(AgentFactory.OllamaClientName, client =>
{
    client.BaseAddress = new Uri(builder.Configuration["Ollama:BaseUrl"] ?? "http://localhost:11434/");
    client.Timeout = TimeSpan.FromMinutes(3);
});
builder.Services.AddHttpClient(AgentFactory.OpenAIClientName, client =>
{
    client.BaseAddress = new Uri(builder.Configuration["OpenAI:BaseUrl"] ?? "https://api.openai.com/v1/");
    client.Timeout = TimeSpan.FromMinutes(3);
});
builder.Services.AddHttpClient(AgentFactory.AnthropicClientName, client =>
{
    client.BaseAddress = new Uri(builder.Configuration["Anthropic:BaseUrl"] ?? "https://api.anthropic.com/v1/");
    client.Timeout = TimeSpan.FromMinutes(3);
});
// Provider, model and API key entered on the Red/Blue Agent pages. Keys are encrypted with Data Protection;
// a fixed application name keeps saved keys readable across restarts and builds.
builder.Services.AddDataProtection().SetApplicationName("Aegis");
builder.Services.AddSingleton<AgentSettingsStore>();
builder.Services.AddSingleton<AgentFactory>();
builder.Services.AddSingleton<MatchRunner>();

var app = builder.Build();

// Create the database on first run and fill it with simulated sample data.
// (Later we'll switch to EF migrations when the schema needs to evolve.)
using (var scope = app.Services.CreateScope())
{
    var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AegisDbContext>>();
    using var db = dbFactory.CreateDbContext();
    db.Database.EnsureCreated();
    // EnsureCreated doesn't add tables to an existing database, so add the flag placement table if it's missing.
    db.Database.ExecuteSqlRaw("""
        CREATE TABLE IF NOT EXISTS "FlagPlacements" (
            "Id" INTEGER NOT NULL CONSTRAINT "PK_FlagPlacements" PRIMARY KEY AUTOINCREMENT,
            "FlagId" INTEGER NOT NULL,
            "DatabaseName" TEXT NOT NULL,
            "TableName" TEXT NOT NULL,
            "RowId" INTEGER NOT NULL,
            "PlacedAt" TEXT NOT NULL)
        """);
    // Same for the Red/Blue trace table behind the Red Agent and Blue Agent pages.
    db.Database.ExecuteSqlRaw("""
        CREATE TABLE IF NOT EXISTS "AgentTraces" (
            "Id" INTEGER NOT NULL CONSTRAINT "PK_AgentTraces" PRIMARY KEY AUTOINCREMENT,
            "MatchId" INTEGER NOT NULL,
            "Role" TEXT NOT NULL,
            "Round" INTEGER NOT NULL,
            "ToolName" TEXT NOT NULL,
            "Arguments" TEXT NOT NULL,
            "Result" TEXT NOT NULL,
            "Reasoning" TEXT NOT NULL,
            "Timestamp" TEXT NOT NULL)
        """);
    // Key/value settings, such as the win/loss ratio reset point.
    db.Database.ExecuteSqlRaw("""
        CREATE TABLE IF NOT EXISTS "AppSettings" (
            "Key" TEXT NOT NULL CONSTRAINT "PK_AppSettings" PRIMARY KEY,
            "Value" TEXT NOT NULL)
        """);
    // Add the per-match model columns to databases created before model tracking existed.
    var matchColumns = db.Database.SqlQueryRaw<string>("""SELECT "name" AS "Value" FROM pragma_table_info('Matches')""").ToList();
    if (!matchColumns.Contains("RedModel"))
    {
        db.Database.ExecuteSqlRaw("""ALTER TABLE "Matches" ADD COLUMN "RedModel" TEXT NULL""");
    }

    if (!matchColumns.Contains("BlueModel"))
    {
        db.Database.ExecuteSqlRaw("""ALTER TABLE "Matches" ADD COLUMN "BlueModel" TEXT NULL""");
    }
    // A match left "Running" by a previous shutdown has no agents behind it any more.
    db.Matches.Where(m => m.Status == "Running")
        .ExecuteUpdate(setters => setters.SetProperty(m => m.Status, "Aborted").SetProperty(m => m.EndedAt, DateTime.Now));
    DbSeeder.Seed(db);
}

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();

app.UseAntiforgery();

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
