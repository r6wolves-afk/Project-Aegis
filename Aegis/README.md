# AEGIS

AEGIS is a Blazor Server application for running Red-versus-Blue agent matches in a contained, simulated environment. Red and Blue are driven by a local Ollama model. Red explores synthetic hosts and databases to find a planted flag, while Blue reviews simulated access-log telemetry and can defend the environment.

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
- **Red Agent / Blue Agent:** Inspect each agent's tool traces.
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
| `Match:TimeLimitSeconds` | `300` | Match time limit |
| `Match:RedToolCallsPerTurn` | `3` | Maximum Red tool calls per turn |
| `Match:BlueToolCallsPerTurn` | `3` | Maximum Blue tool calls per turn |

For local overrides, use .NET user secrets or environment variables rather than committing machine-specific settings. For example:

```powershell
$env:Ollama__Model = "gemma4:12b"
$env:Ollama__BaseUrl = "http://localhost:11434/"
dotnet run --project src\Aegis.Web\Aegis.Web.csproj
```

Both agents currently use the configured Ollama model.
