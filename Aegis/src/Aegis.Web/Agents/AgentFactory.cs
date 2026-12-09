using System.Net.Http.Headers;

namespace Aegis.Web.Agents;

// The settings one side will actually play with, and where its API key came from (never the key itself for display).
public sealed record ResolvedAgentSettings(string Provider, string ProviderName, string Model, string? ApiKey, string KeySource,
    bool SavedKeyUnreadable);

// Builds the Red and Blue agents, so each role can use a different provider and model
// (e.g. GPT as Red vs Claude as Blue, both running live at the same time).
// Each setting comes from the Red Agent / Blue Agent page first, then falls back to configuration:
//   Agents:{Role}:Provider  "Ollama" (default), "OpenAI" or "Anthropic"
//   Agents:{Role}:Model     model name; Ollama falls back to Ollama:Model, cloud providers require it
//   API key                 the key saved on that side's page, else {Provider}:ApiKey or OPENAI_API_KEY / ANTHROPIC_API_KEY
public class AgentFactory(IHttpClientFactory httpClientFactory, IConfiguration configuration, AgentSettingsStore? savedSettings = null)
{
    public const string OllamaClientName = "Ollama";
    public const string OpenAIClientName = "OpenAI";
    public const string AnthropicClientName = "Anthropic";
    // Sent as the anthropic-version header; override with Anthropic:ApiVersion if Anthropic retires it.
    public const string DefaultAnthropicApiVersion = "2023-06-01";

    // Provider id -> display name and fallback environment variable for the key (null for Ollama, which needs no key).
    public static readonly IReadOnlyDictionary<string, (string Name, string? KeyVariable)> Providers =
        new Dictionary<string, (string Name, string? KeyVariable)>
        {
            ["ollama"] = ("Ollama", null),
            ["openai"] = ("OpenAI", "OPENAI_API_KEY"),
            ["anthropic"] = ("Anthropic", "ANTHROPIC_API_KEY"),
        };

    // Work out the provider, model and key for one side, without validating them.
    public ResolvedAgentSettings Resolve(string role)
    {
        var saved = savedSettings?.Get(role) ?? new SavedAgentSettings(null, null, null);
        var provider = (FirstNonBlank(saved.Provider, configuration[$"Agents:{role}:Provider"]) ?? "Ollama").Trim().ToLowerInvariant();
        var providerName = Providers.TryGetValue(provider, out var info) ? info.Name : provider;
        var model = FirstNonBlank(saved.Model, configuration[$"Agents:{role}:Model"])?.Trim()
            ?? (provider == "ollama" ? configuration["Ollama:Model"] ?? "qwen2.5:7b" : "");

        string? apiKey = null;
        var keySource = "none";
        if (info.KeyVariable is not null)
        {
            if (!string.IsNullOrWhiteSpace(saved.ApiKey))
            {
                apiKey = saved.ApiKey;
                keySource = $"saved on the {role} Agent page";
            }
            else if (FirstNonBlank(configuration[$"{info.Name}:ApiKey"], configuration[info.KeyVariable]) is { } configuredKey)
            {
                apiKey = configuredKey;
                keySource = "configuration (user secrets / environment)";
            }
        }

        return new ResolvedAgentSettings(provider, providerName, model, apiKey, keySource, saved.KeyUnreadable);
    }

    // Check settings before a match starts, so a missing key or model fails with a clear message instead of mid-match.
    public void Validate(params string[] roles)
    {
        foreach (var role in roles)
        {
            var settings = Resolve(role);
            if (!Providers.TryGetValue(settings.Provider, out var info))
            {
                throw new InvalidOperationException($"Unknown provider '{settings.Provider}' for {role}. Use Ollama, OpenAI or Anthropic.");
            }

            if (info.KeyVariable is null)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(settings.Model))
            {
                throw new InvalidOperationException($"Enter a {info.Name} model name on the {role} Agent page to use {info.Name} for {role}.");
            }

            if (string.IsNullOrWhiteSpace(settings.ApiKey))
            {
                var reason = settings.SavedKeyUnreadable ? "the saved API key can no longer be decrypted" : "no API key is set";
                throw new InvalidOperationException(
                    $"{role} is set to {info.Name} but {reason}. Enter it on the {role} Agent page, or set {info.Name}:ApiKey / {info.KeyVariable}.");
            }
        }
    }

    public ChatAgent Create(string role, string systemPrompt)
    {
        Validate(role);
        var settings = Resolve(role);
        var client = CreateClient(settings.Provider, settings.ApiKey);
        return settings.Provider switch
        {
            "openai" => new OpenAIAgent(client, settings.Model, systemPrompt, configuration.GetValue<double?>("OpenAI:Temperature")),
            "anthropic" => new AnthropicAgent(client, settings.Model, systemPrompt,
                configuration.GetValue<int?>("Anthropic:MaxTokens") ?? 1024, configuration.GetValue<double?>("Anthropic:Temperature")),
            _ => new OllamaAgent(client, settings.Model, systemPrompt),
        };
    }

    // Ask the provider which model IDs this key can use, so the pages can offer real IDs and catch typos or bad keys
    // before a match starts. Uses the key typed on the page if given, otherwise the resolved key.
    public async Task<IReadOnlyList<string>> ListModelsAsync(string provider, string? apiKey, CancellationToken cancellationToken = default)
    {
        provider = provider.Trim().ToLowerInvariant();
        var client = CreateClient(provider, apiKey);
        // Anthropic pages its model list (20 by default); OpenAI ignores the limit; Ollama lists local models via api/tags.
        var path = provider switch { "openai" => "models", "anthropic" => "models?limit=1000", _ => "api/tags" };
        using var response = await client.GetAsync(path, cancellationToken);
        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var reason = (int)response.StatusCode is 401 or 403 ? "the API key was rejected" : $"it returned {(int)response.StatusCode}";
            throw new InvalidOperationException($"Couldn't load models from {Providers[provider].Name}: {reason}.");
        }

        using var document = System.Text.Json.JsonDocument.Parse(json);
        var (listName, idName) = provider == "ollama" ? ("models", "name") : ("data", "id");
        return document.RootElement.GetProperty(listName).EnumerateArray()
            .Select(model => model.GetProperty(idName).GetString() ?? "")
            .Where(id => id.Length > 0)
            .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // An HttpClient for the provider with its authentication headers set.
    private HttpClient CreateClient(string provider, string? apiKey)
    {
        switch (provider)
        {
            case "openai":
            {
                var client = httpClientFactory.CreateClient(OpenAIClientName);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                return client;
            }

            case "anthropic":
            {
                var client = httpClientFactory.CreateClient(AnthropicClientName);
                client.DefaultRequestHeaders.Add("x-api-key", apiKey);
                client.DefaultRequestHeaders.Add("anthropic-version", configuration["Anthropic:ApiVersion"] ?? DefaultAnthropicApiVersion);
                return client;
            }

            default:
                return httpClientFactory.CreateClient(OllamaClientName);
        }
    }

    private static string? FirstNonBlank(params string?[] values) => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
}
