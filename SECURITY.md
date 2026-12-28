# Security

## Reporting

Please do not open a public issue containing:

- Codex access tokens or Antigravity local CSRF tokens
- account ids or email addresses
- `auth.json` or `hub_*.json`
- `logs_2.sqlite`
- unredacted diagnostics containing private paths or request ids

Open a private security advisory or share only redacted reproduction steps.

## Endpoint allowlist

The source intentionally hardcodes and enforces strict host allowlists for every HTTP request:

- Codex live fallback / `--live` / `--balance`: `https://chatgpt.com/backend-api/wham/usage` (HTTPS only, redirects disabled, no-store cache policy)
- `--radar`:
  - `https://codex-reset.com/api/forecast`
  - `https://codexreset.app/api/signal`
  - `https://savemetibo.com/status.json`
- Antigravity local quota: `http://127.0.0.1:<port>/exa.language_server_pb.LanguageServerService/GetUserStatus` or `https://127.0.0.1:<port>/...` (strictly `127.0.0.1` loopback only, redirects disabled, local PID verified alive before connecting)

`--offline-only` makes zero external network requests and never reads `auth.json`.

`--follow-all`, `--follow-codex`, and `--follow-antigravity` add only local process/window checks for `ChatGPT`, `Codex`, and `Antigravity`.

## Release hygiene

Before publishing a release, run:

```powershell
.\test.ps1
.\build.ps1
```

Then scan the source and portable package in `dist/` to verify zero private paths, user names, emails, tokens, or account ids are present.
