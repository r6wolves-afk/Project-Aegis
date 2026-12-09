using System.Security.Cryptography;
using Aegis.Web.Data;
using Aegis.Web.Data.Entities;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Aegis.Web.Agents;

// What the Red Agent / Blue Agent pages saved for one side. Empty values mean "use appsettings / user secrets".
public sealed record SavedAgentSettings(string? Provider, string? Model, string? ApiKey, bool KeyUnreadable = false);

// Stores the provider, model and API key entered on the Red Agent and Blue Agent pages in the AppSettings table.
// API keys are encrypted with ASP.NET Core Data Protection before they are written, so aegis.db never holds a key
// in plain text, and the pages never display a saved key again (only its last 4 characters).
public class AgentSettingsStore(IDbContextFactory<AegisDbContext> dbFactory, IDataProtectionProvider protectionProvider)
{
    private readonly IDataProtector protector = protectionProvider.CreateProtector("Aegis.AgentApiKeys");
    private readonly object gate = new();
    private Dictionary<string, string>? cache;

    public SavedAgentSettings Get(string role)
    {
        var values = Load();
        string? apiKey = null;
        var unreadable = false;
        if (values.TryGetValue(Key(role, "ApiKey"), out var encrypted))
        {
            try
            {
                apiKey = protector.Unprotect(encrypted);
            }
            catch (CryptographicException)
            {
                // The encryption keys changed (e.g. the database was moved to another machine); the key must be re-entered.
                unreadable = true;
            }
        }

        return new SavedAgentSettings(values.GetValueOrDefault(Key(role, "Provider")), values.GetValueOrDefault(Key(role, "Model")),
            apiKey, unreadable);
    }

    // Save the provider and model. A null or blank newApiKey keeps the existing key, so it never has to be shown again.
    public async Task SaveAsync(string role, string provider, string model, string? newApiKey)
    {
        await SetAsync(Key(role, "Provider"), provider);
        await SetAsync(Key(role, "Model"), model.Trim());
        if (!string.IsNullOrWhiteSpace(newApiKey))
        {
            await SetAsync(Key(role, "ApiKey"), protector.Protect(newApiKey.Trim()));
        }
    }

    public Task RemoveApiKeyAsync(string role) => SetAsync(Key(role, "ApiKey"), null);

    private static string Key(string role, string name) => $"Agents:{role}:{name}";

    // Read every saved agent setting once and keep it in memory; callers get a copy so saves can't collide with reads.
    private Dictionary<string, string> Load()
    {
        lock (gate)
        {
            if (cache is null)
            {
                using var db = dbFactory.CreateDbContext();
                cache = db.AppSettings.Where(s => s.Key.StartsWith("Agents:")).ToDictionary(s => s.Key, s => s.Value);
            }

            return new Dictionary<string, string>(cache);
        }
    }

    // Write one value; null or blank deletes it so the configuration fallback applies again.
    private async Task SetAsync(string key, string? value)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var setting = await db.AppSettings.FirstOrDefaultAsync(s => s.Key == key);
        if (string.IsNullOrWhiteSpace(value))
        {
            if (setting is not null)
            {
                db.AppSettings.Remove(setting);
            }
        }
        else if (setting is null)
        {
            db.AppSettings.Add(new AppSetting { Key = key, Value = value });
        }
        else
        {
            setting.Value = value;
        }

        await db.SaveChangesAsync();
        Load();
        lock (gate)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                cache!.Remove(key);
            }
            else
            {
                cache![key] = value;
            }
        }
    }
}
