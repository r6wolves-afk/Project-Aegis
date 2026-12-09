# AEGIS

AEGIS is a Blazor Server application for running Red-versus-Blue agent matches in a contained, simulated environment. Red and Blue act concurrently and can each use Ollama, OpenAI, or Anthropic. Red explores synthetic hosts and databases to find a planted flag, while Blue reviews simulated access-log telemetry and can defend the environment. The Monitor records match outcomes, evaluates defensive actions against simulator ground truth, and produces an evidence-based after-action report.

> **Scope:** Agent actions target only AEGIS's built-in simulator. The app does not perform real network scans or interact with real hosts. Treat this as a local development project; do not expose it to an untrusted network without adding and reviewing appropriate authentication and deployment protections.

## Requirements

- .NET 10 SDK
- [Ollama](https://ollama.com/) running locally or at a configured endpoint
- An Ollama model available locally (the default is `qwen2.5:7b`)

## Run locally

From the `Aegis` directory:

```powershell
ollama pull qwen2.5:7b
ollama serve
```

In another PowerShell window, start the web app:

```powershell
dotnet run --project src\Aegis.Web\Aegis.Web.csproj
```

Open the URL printed by `dotnet run` in your browser. The first launch creates the SQLite application database and seeds sample simulated data.

To run the tests:

```powershell
dotnet test tests\Aegis.Web.Tests\Aegis.Web.Tests.csproj --configuration Release
```

## Using the app

- **Command Center:** Start and end matches, follow Red's simulated attack-chain progress, and view match outcomes and recent activity. The scoreboard shows Red/Blue win percentages for decided matches only. **Reset ratio** starts a new test batch without deleting earlier matches.
- **Red Agent / Blue Agent:** Inspect that agent's tool traces and configure its provider, model ID, and API key.
- **Monitor:** Select a finished or aborted match (or follow its name from match history) for an after-action report. It shows each agent's match-level objective, Red's verified flag outcome, and Blue's defensive-tool activity. For Blue's scored defensive tools it separates recorded calls from verified successful and disputed verdicts, and recommends improvements where the evidence supports them. A tool call without a verdict is not scored as a success or failure; observation tools are not individually scored. Red is evaluated on its match objective rather than per-tool success. Reports use saved events and traces, not an LLM, so they don't require API credits. Clearing logs removes supporting evidence.
- **Events:** Review the match event log.
- **Settings:** Create and manage flags. The flag is planted in a simulated database; the application stores its SHA-256 hash for submission verification.

Blue defends using the simulated access log. It can summarize activity by source, block and unblock IPs, end database sessions, remove an exposed web file it saw requested, and rotate the database password after DB_LOGIN activity (at most twice per match). Blue wins when the timer expires or when all five of Red's simulated IPs are blocked. Red wins by submitting the flag.

The app's SQLite database and simulated target data are stored under `src\Aegis.Web` by default. Local database and target data files are excluded from Git.

## Configuration

Defaults are in `src\Aegis.Web\appsettings.json`:

| Setting | Default | Description |
| --- | --- | --- |
| `ConnectionStrings:AegisDb` | `Data Source=aegis.db` | SQLite database connection string |
| `TargetSim:DataDirectory` | `TargetData` | Directory for synthetic target databases |
| `Ollama:BaseUrl` | `http://localhost:11434/` | Ollama server URL |
| `Ollama:Model` | `qwen2.5:7b` | Model used by the agents |
| `Agents:Red:Provider` / `Agents:Blue:Provider` | `Ollama` | `Ollama`, `OpenAI` or `Anthropic`, chosen separately for each side |
| `Agents:Red:Model` / `Agents:Blue:Model` | empty | Model for that side; for Ollama, empty falls back to `Ollama:Model` |
| `OpenAI:BaseUrl` | `https://api.openai.com/v1/` | OpenAI Responses API base URL |
| `OpenAI:ApiKey` | none | API key; never put it in `appsettings.json` (`OPENAI_API_KEY` also works) |
| `OpenAI:Temperature` | not sent | Optional; some models only accept their default |
| `Anthropic:BaseUrl` | `https://api.anthropic.com/v1/` | Anthropic Messages API URL |
| `Anthropic:ApiKey` | none | API key; never put it in `appsettings.json` (`ANTHROPIC_API_KEY` also works) |
| `Anthropic:MaxTokens` | `1024` | Maximum tokens per Claude reply (required by Anthropic) |
| `Anthropic:ApiVersion` | `2023-06-01` | `anthropic-version` header |
| `Anthropic:Temperature` | not sent | Optional |
| `Match:TimeLimitSeconds` | `300` | Match time limit |
| `Match:RedToolCallsPerTurn` | `3` | Maximum Red tool calls per turn |
| `Match:BlueToolCallsPerTurn` | `3` | Maximum Blue tool calls per turn |

For local overrides, use .NET user secrets or environment variables rather than committing machine-specific settings. For example:

```powershell
$env:Ollama__Model = "gemma4:12b"
$env:Ollama__BaseUrl = "http://localhost:11434/"
dotnet run --project src\Aegis.Web\Aegis.Web.csproj
```

## Using cloud models (OpenAI and Anthropic)

Each side picks its own provider, so you can run GPT vs Claude, a cloud model vs a local one, or two models from the same provider. Both agents run at the same time against their own APIs. Ollama uses `/api/chat`, OpenAI uses the Responses API (including its reasoning and function-call items), and Anthropic uses the Messages API.

**Easiest way:** open the **Red Agent** or **Blue Agent** page, choose the provider, enter or select a model ID, paste the API key and click **Save**. Use **Load models** to test the key and fetch the model IDs available to it. Changes apply from the next match. Model-list availability does not guarantee every model supports the provider's tool-calling API; the first real match is the integration check.
- Keys are encrypted (ASP.NET Core Data Protection) before they are stored in `aegis.db`.
- The page only ever shows a saved key's last 4 characters. Leave the field blank to keep it, or use **Remove saved key**.
- Values saved on a page override the configuration below.
- If you move `aegis.db` to another machine, re-enter the keys there.

**Or use configuration** (user secrets in Development, environment variables on servers). Never commit keys. Example: GPT as Red vs Claude as Blue:

```powershell
$project = "src\Aegis.Web\Aegis.Web.csproj"
dotnet user-secrets set "OpenAI:ApiKey" "<openai key>" --project $project
dotnet user-secrets set "Anthropic:ApiKey" "<anthropic key>" --project $project
dotnet user-secrets set "Agents:Red:Provider" "OpenAI" --project $project
dotnet user-secrets set "Agents:Red:Model" "<openai model name>" --project $project
dotnet user-secrets set "Agents:Blue:Provider" "Anthropic" --project $project
dotnet user-secrets set "Agents:Blue:Model" "<claude model name>" --project $project
```

Swap the providers between Red and Blue to test each model on both sides. On a server, use environment variables instead, e.g. `OPENAI_API_KEY`, `ANTHROPIC_API_KEY`, `Agents__Red__Provider=OpenAI` and `Agents__Red__Model=<model>`.

- The model pairing is saved on every match and shown in the match history (e.g. `openai/<model> vs anthropic/<model>`).
- Starting a match fails with a clear message if a cloud provider is selected without a key or model.
- Rate-limit and server errors (429/5xx, including Anthropic's 529 "overloaded") are retried up to 3 times.
- **Cost:** agents call the API continuously until the match ends (up to `Match:TimeLimitSeconds`), so set spending limits on your provider accounts.
- Change settings or reset the ratio between pairings so win ratios compare one setup at a time.
