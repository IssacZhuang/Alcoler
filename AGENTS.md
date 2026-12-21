# Alcoler

Alcoler is a from-scratch coding agent harness, built kernel-first. This file is the single source of truth for agent instructions and the only document maintained in this repository.

## Code Style

- Comments appear only where code cannot be self-explanatory, and state constraints — never what the next line does; no large explanation blocks. This applies to every language in the repo.
- All comments, API docs, and documentation in English, regardless of language.
- No emoji.

## Workflow

- Report every test failure; you may suspect a failure is unrelated to your change, but you must verify before concluding so.
- Never commit unless explicitly asked; when asked, never add yourself as co-author.

## Browser Backends

The Browser tool is engine-agnostic: `src/Alcoler.Browser` (BrowserTool, BrowserController, CdpBrowserAutomation) drives any `IBrowserHost`/`IBrowserPage` implementation. Two backends ship:

- `src/Alcoler/Browser` — embedded WebView2, selected by the Windows "embedded browser view" setting. In-app pane embedding; native download/dialog interception.
- `src/Alcoler.Browser.Chromium` — headless Chromium-family browser process over loopback CDP WebSocket, the default everywhere except Windows-embedded. Never launches with `--no-sandbox`; one process per browser session with a persisted per-session profile; there is no visible browser window (window control actions report unsupported).

Selection: `browser.embeddedView` in `~/.alcoler/config.json` (Windows-only meaning; default true there, false elsewhere) picks WebView2 vs Chromium. `browser.headless: false` is a diagnostics escape hatch to run Chromium headed. Binary resolution for chromium: `browser.executablePath` → `ALCOLER_BROWSER_EXECUTABLE` → installed Chrome/Chromium/Edge → Chrome-for-Testing download into `~/.alcoler`. Browser sessions close automatically after `browser.idleCloseMinutes` (default 15, `0` disables) without browser activity: the timer resets on Browser commands and download progress, an active agent turn defers closure, and deleting a session closes its browser immediately. Closing the last tab tears down the per-session Chromium process while its profile stays on disk; embedded pages are disposed. Verification: `tests/Alcoler.Browser.Tests` + `tests/Alcoler.Browser.Chromium.Tests` (unit, no browser), `tests/Alcoler.Browser.IntegrationTests` (WebView2, Windows) and `tests/Alcoler.Browser.Chromium.IntegrationTests` (real browser, any OS).

## Remote Access

`remote.enabled` / `remote.port` in `~/.alcoler/config.json` (default disabled, port 8757) gate an in-process Kestrel gateway from `src/Alcoler.Remote` that shares the desktop AgentRuntime: sessions, commands, and approvals flow over HTTP+WS, and a mobile PWA is served from `/`. The PWA exposes the desktop message actions: rewinding a user message sends a `rewind_conversation` command, and forking from a completed assistant message calls `POST /api/sessions/{sessionId}/fork`. Transport is compressed for bandwidth-constrained tailnet links: HTTP responses (shell assets and API JSON, fonts served as `font/ttf`) negotiate Brotli/gzip via response compression, and session streams negotiate permessage-deflate when the client offers it. Session-set mutations through the gateway (create, fork, archive, delete) raise `IAgentRuntime.SessionListChanged`, which the desktop sidebar listens to for an immediate coalesced refresh. Wiring lives in `Composition` behind `RemoteAccessViewModel` (lazy gateway; a standalone remote-control dialog opens from the icon beside Preferences). Its toggle starts/stops the service immediately, configuration is saved automatically, and port/code edits are locked while enabled; the sidebar icon is green only while the service is running. Pairing uses the editable `remote.connectionCode` (8–64 ASCII letters/digits, `-` or `_`) as a reusable, non-expiring code while configured; gateways without a code retain generated ten-minute, single-use QR tokens. Accepted devices become hashed device tokens in `~/.alcoler/remote/devices.json`, with an audit log in `~/.alcoler/remote/audit.jsonl`. LAN-only by default: non-private source addresses are rejected (`AllowNonPrivateClients` exists but stays false); the RFC 6598 CGNAT range (100.64.0.0/10, used by Tailscale tailnets) counts as private, and the pairing QR/URL list leads with the machine's tailnet address because that origin stays reachable off-LAN. Full PWA install/service-worker needs a secure context, so over plain-HTTP LAN the web UI works in-browser but add-to-homescreen and the offline shell do not; use an HTTPS reverse proxy or a tailnet for those. Verification: `tests/Alcoler.Remote.Tests`.

## Memory Budget

Baseline from the kernel memory probe (`tests/Alcoler.Kernel.Tests/EndToEnd/MemorySpikeProbe.cs`): 10 resident sessions holding 850 scripted turns cost 7 MB managed / +21 MB working set over the process floor; the desktop process floor is Avalonia-dominated (~135 MB). No fixed working-set cap is enforced: memory and performance must be weighed together, with session residency and event retention kept bounded.

Bounded retention is enforced at four points: `SessionEventStore` caps resident transient events (2048, halved on overflow) so a turn that never seals cannot accumulate streaming events without end; a one-shot timer re-armed at each turn end sweeps the sealed-turn grace tail once a session idles; `AgentRuntime.UnloadIdleSessionsAsync` disposes sessions fully idle past 1 hour (never with an active turn, queued input, pending interaction, running job, running subagent, or a resident parent), driven by the desktop app's 5-minute maintenance tick, with durable state reloading on the next resume; and the desktop app compacts the large object heap once after a session stays busy 10+ minutes and then goes idle (30-minute cooldown). Browser resources are bounded separately by the idle-close timer described under Browser Backends.

## CLI

`src/Alcoler.Host` holds UI-independent runtime composition for the desktop workbench and `src/Alcoler.Cli`. The CLI uses `SessionService` for workspace and session lookup and `ModelResolver` for model selection. It runs `AgentRuntime` in-process with headless Chromium and supports an ANSI REPL, single prompts (`-p` or piped stdin, `--output-format text|json|jsonl`), and `sessions`, `models`, and `auth` commands. A custom `--data-dir` scopes configuration, credentials, storage, logging, user instructions, skills, and browser data. Workspace instructions and skills still apply.

Single turns use `ITurnExecutionRuntime.ExecuteTurnAsync`. A bounded feed waits for slow consumers and completion includes the submitted command's result. The CLI rejects busy sessions and held input queues. Non-interactive runs decline permission requests without sending feedback and leave interactive questions unanswered. Resuming with `--reasoning` keeps the saved model. Use `-m` to replace an unavailable model.

SQLite-backed runtimes acquire an exclusive per-session file handle before recovery and release it on unload or process exit. Other processes can list sessions and work on different sessions. Switching REPL sessions unloads idle sessions. `sessions purge-archived` deletes archived sessions and their descendants in the current workspace or the one selected with `-C`. Global deletion requires `--all`. Verify with `tests/Alcoler.Cli.Tests`, `TurnExecutionTests`, and `SharedSessionTests`.

## Changelog

No CHANGELOG and no standalone documents are maintained; this file is the only long-term maintained document.
