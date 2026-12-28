# Privacy

Codex Quota Local is designed to keep quota reads local-first, non-persistent, and inspectable.

## Default / Follow-All mode

When launched without flags or via `Run-Follow-All.cmd`:

```powershell
.\CodexQuotaLocal.exe --follow-all --radar --balance
```

the app runs a single local tray process that watches for `ChatGPT` / `Codex` and `Antigravity` desktop windows:

- **Codex**:
  - Reads `~/.codex/logs_2.sqlite` in read-only mode and parses rate-limit headers already recorded by Codex.
  - If local quota data is missing, at least 60 seconds old, has an invalid timestamp, or has a passed reset time (or when `--balance` / `--live` is active), reads `~/.codex/auth.json` in memory and sends an authenticated GET request to `https://chatgpt.com/backend-api/wham/usage` with HTTP caching and automatic redirects disabled.
- **Antigravity**:
  - Reads `~/.gemini/antigravity/daemon/hub_*.json` to locate the active local `language_server` PID, port, and local CSRF token.
  - Sends a local-only POST request to `http://127.0.0.1:<port>/exa.language_server_pb.LanguageServerService/GetUserStatus` (or `https://127.0.0.1:<port>/...`), strictly restricted to `127.0.0.1` loopback with redirects and caching disabled.
  - Intentionally ignores personal identity fields in the response (`name`, `email`, `profilePictureUrl`) so they are neither stored in memory snapshots nor printed by CLI `--snapshot`.
- **Idle throttling**: When a target desktop app is not running, background polling for that target pauses automatically.
- Does not create telemetry, analytics, usage history files, settings files, services, registry keys, or startup entries.

## Offline-only mode

When launched with:

```powershell
.\CodexQuotaLocal.exe --offline-only
```

the app:

- Reads `~/.codex/logs_2.sqlite` in read-only mode for Codex.
- Does not read `~/.codex/auth.json`.
- Disables credit balance requests and makes zero external internet requests (Antigravity, if enabled, communicates exclusively over `127.0.0.1` local loopback IPC).

## Radar mode

When launched with `--radar`, the app sends unauthenticated GET requests (with redirects disabled) to:

```text
https://codex-reset.com/api/forecast
https://codexreset.app/api/signal
https://savemetibo.com/status.json
```

These requests never include Codex or Antigravity credentials, account ids, local logs, file paths, or user content.

## Credit balance mode

When launched with `--balance` (or enabled from the tray menu), the app reads the `credits` object from the existing Codex `wham/usage` response and any optional `availableCredits` amount from the local Antigravity `GetUserStatus` response. No extra external endpoint is contacted. `--offline-only` disables balance mode.

## Data retained & local paths

Quota percentages, reset times, credit balances, and radar probabilities exist only in process memory while the app is running. Diagnostic messages redact local filesystem paths.

Data directories are resolved from:

- Codex: `CODEX_QUOTA_DATA_DIR` -> `CODEX_HOME` -> `%USERPROFILE%\.codex`
- Antigravity: `ANTIGRAVITY_QUOTA_DATA_DIR` -> `%USERPROFILE%\.gemini\antigravity`

No personal path, email, username, token, or account id is embedded in the source or release package.
