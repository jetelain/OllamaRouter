# User configuration (`config/config.json`)

OllamaRouter uses a **two-layer configuration model** to keep user settings safe across application updates:

1. **`appsettings.json`** (next to the executable) — *read-only factory defaults*, shipped with the app. It is never modified at runtime and must not be used for personal or fleet-specific values.
2. **`config/config.json`** (this directory, next to the executable) — the *optional user-owned layer*. All user-changeable settings belong here.

## Key facts

- **Optional.** The file does not exist on a fresh install. The router boots with factory defaults; the file is created lazily — either by the Setup API (dynamic fleet configuration) or manually. Absence is a normal, silent state.
- **Survives updates.** Because the file lives in `config/` beside the executable — not among the files a publish/upgrade replaces — deleting or updating the application never touches your settings.
- **Reloadable.** The provider is wired with `reloadOnChange: true`, so downstream `IOptionsMonitor` consumers observe file changes at runtime.
- **Read-tolerant, write-normalizing (JSONC).** `//` and `/* */` comments (outside string literals) and trailing commas are accepted when the file is read. A successful save (Setup API or app) re-serializes the file as clean, comment-free, strict JSON — values are preserved, comments are not.
- **Fail-open on corruption.** If `config/config.json` exists but contains invalid JSON, the router logs a prominent error at startup, **ignores the file, and continues booting with factory defaults** — a botched hand-edit or a truncated write can never brick the router. Fix or delete the file to apply user settings.

## Key format

Standard .NET configuration keys for the `OllamaRouter` section — the same JSONC shape as `appsettings.json` (comments and trailing commas are tolerated). Only include the keys you want to override; everything else falls through to the factory defaults. A successful save (Setup API or app) re-serializes the file as clean, comment-free, strict JSON — values are preserved, comments are not.

```jsonc
{
  "OllamaRouter": {
    // Overrides any factory default key, e.g.:
    "TokenEstimationOverheadFactor": 1.11,
    "MaxConsecutiveFailures": 3,
    "PreloadDefaultKeepAliveSeconds": 900, // last-resort preload retention for unclassifiable nodes (server/cloud = -1, desktop = 900 by convention)
    "Targets": [
      { "Name": "desktop", "Url": "http://127.0.0.1:11435", "SpeedFactor": 2.0 }, // fast local workstation hint (relative throughput; 1.0 = default)
      { "Name": "laptop", "Url": "http://192.168.1.20:11435" },
      { "Name": "server", "Url": "http://192.168.1.10:11434", "KeepAliveSeconds": -1 } // explicit per-node preload retention (-1 = resident indefinitely)
    ]
  }
}
```

## Preload keep-alive visibility

Both preload-keep-alive settings are surfaced live by the monitoring surfaces (task #45): `GET /api/router/fleet` reports the resolved policy per node as `preload.keepAliveSeconds` + `preload.keepAliveSource` (`"explicit"` for a per-node `KeepAliveSeconds`, `"class"` for the server/cloud = -1 / desktop = 900 convention, `"default"` for the `PreloadDefaultKeepAliveSeconds` fallback), and the web monitor / TUI render it in the Keep-Alive column (∞ for `-1`, `15m` for 900). The full resident model list per node (`residentModels`) and the daemon-observed `keep_alive` of the first resident model (`activeKeepAliveSeconds`) ride the same rows.

## Override precedence

Values later in the chain win:

```
appsettings.json  <  config/config.json  <  user secrets  <  environment variables  <  command-line arguments
```

So the user file overrides the factory defaults, while standard deployment/ops overrides (env vars, CLI args) still take precedence over the user file.

## Ollama Cloud per-model pricing

Two **optional** per-model pricing override files live in this directory (both fail-open — a missing or corrupt file never disrupts routing):

- **`config/ollama-cloud-pricing.json`** — a full override/extension of the embedded Ollama Cloud pricing baseline (same canonical JSON schema). It is hot-reloaded on change. Use this to override or add models, including tagged ones (e.g. `gpt-oss:20b`).
- **`config/config.json`** — per-model overrides under `OllamaRouter:Pricing:Models` (config-file-only; highest precedence for a field). NOTE: keys cannot contain a literal `:` (a `.NET` config limitation), so tagged models like `gpt-oss:20b` must be overridden via `ollama-cloud-pricing.json` instead.

See [docs/configuration.md — Ollama Cloud model pricing](../docs/configuration.md#ollama-cloud-model-pricing) for the precedence order, name normalization, and the `scripts/scrape_ollama_cloud_pricing.py` scraper.
