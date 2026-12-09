using Aegis.Web.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Aegis.Web.Data;

// EF Core's gateway to the SQLite database: each DbSet becomes a table.
public class AegisDbContext(DbContextOptions<AegisDbContext> options) : DbContext(options)
{
    public DbSet<Agent> Agents => Set<Agent>();
    public DbSet<Match> Matches => Set<Match>();
    public DbSet<GameEvent> Events => Set<GameEvent>();
    public DbSet<Flag> Flags => Set<Flag>();
    public DbSet<FlagPlacement> FlagPlacements => Set<FlagPlacement>();
    public DbSet<AgentTrace> AgentTraces => Set<AgentTrace>();
    public DbSet<AppSetting> AppSettings => Set<AppSetting>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<AppSetting>().HasKey(setting => setting.Key);
}
