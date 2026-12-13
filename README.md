# Muse for Windows — DIY port

A Windows host for Meta's Muse 16.1 macOS app, built by reusing the app's own
cross-platform web UI (`hatch/index.html`) inside a WebView2 shell and
reimplementing the native bridge the UI expects.

## Layout

- `Muse-16.1.dmg` — original macOS installer (input; do not redistribute)
- `extracted/Resources/` — contents extracted from the DMG (the `hatch/` web
  bundle is the part the port actually uses)
- `port/MusePort/` — the Windows host (C# WPF + WebView2, .NET 8)

## How it works

The macOS app is a native shell (WKWebView) around a 46 MB self-contained web
app. The web app already contains Windows branches (`__hatchWindowsApp`,
`HatchHostCapabilities` with `pc` / `windowsSettings` / `muse_windows`), and
talks to its host through:

- JS → host: `window.webkit.messageHandlers.endoHatch` fire-and-forget
  `{action: ...}` messages, plus request/reply handlers `endoRupload`,
  `endoDataExport`, `endoGeolocation`.
- Host → JS: a page-defined `window.endoHatch` object — `init(payload)` plus
  setters (`setTheme`, `setComposerInset`, `updateToken`, …) and `provide*`
  replies that settle pending JS requests (`requestVmToken`, `ttsRequest`, …).

`MusePort` reproduces that host contract on Windows:

1. Serves the extracted bundle locally on the `https://agent.meta.ai` origin
   (WebResourceRequested interception); everything else, notably `/api/*`, is
   proxied to the real backend with the WebView2 profile's cookies
   (`LocalServer.cs`).
2. Injects `__hatchWindowsApp/__hatchWindowsHost`, `__endoBoot={surface:'full-app'}`
   and a `window.webkit` shim before page scripts run (`BridgeScript.cs`).
3. On the page's `ready` action, bootstraps credentials with the profile
   cookies and calls `window.endoHatch.init(...)` with the Windows host
   capabilities (`SessionBootstrap.cs`):
   - Primary: the authenticated `muse.ai` page embeds its gateway bootstrap
     (`authToken`, `noiseNotaryToken`, `gatewayUrl`, `vmName`) in the SSR HTML
     — the host extracts the same fields the web client uses.
   - `/api/session?vm_state=live` supplies `vmId`/`vmState`.
   - `requestVmToken` / `refreshToken` actions re-run the same bootstrap
     (fresh SSR fetch on refresh); other `provide*` requests get a logged
     "unsupported" reply so the UI doesn't hang (`MainWindow.xaml.cs`).

## Build & run

```powershell
dotnet build port/MusePort -c Release
# exe: port/MusePort/bin/Release/net8.0-windows/MusePort.exe
```

Interactive flow (login happens in the app window; cookies persist in the
WebView2 profile under `%LOCALAPPDATA%\MusePort\WebView2`):

```powershell
# 1) Log in through the real Meta web flow
port/run-remote.cmd        # MusePort.exe --remote  → log in at muse.ai

# 2) Run the ported local bundle (session bootstrap reuses those cookies)
port/run-local.cmd         # MusePort.exe
```

Options: `--local|--remote`, `--no-embed` (skip init), `--no-proxy`,
`--open-links`, `--webroot=<path>`, `--init-json=<path>`,
`--user-data=<path>`, `--capture=<png> --delay=<ms>` (screenshot + exit, for
testing). Logs (bridge actions, proxy, session bootstrap — never token or
cookie values) go to `%LOCALAPPDATA%\MusePort\museport.log`.

## Status

Verified by running here (after a real login in remote mode):

- Local bundle renders in Chromium/WebView2; bridge handshake works
  (`ready` → `init` → root "rendered"); no embed crash.
- Remote mode renders and navigates the real `muse.ai` login flow.
- **Local mode connects**: SSR bootstrap yields gateway credentials, the
  Noise gateway handshake succeeds (`connectionState: connected`), and the
  full chat/tasks UI renders from the extracted macOS bundle.
- Without a login, bootstrap returns 302/401 and the shell shows its
  "Something went wrong" state (expected).

Notes: `POST /api/hatch/token` returns 403 to this client (page-side and
host-side), which is why the SSR-embedded bootstrap is the primary path.
One benign warning in logs: `shared_agents.capabilities` route-not-found
over the gateway transport.

Local file access (steps 1–2) is implemented:

- Grant ledger v2 (`%LOCALAPPDATA%\MusePort\grants.json`): profile-wide mode
  (`off|read|write|ask`), per-folder grants with their own mode, and a blocked
  list that always wins (`Grants.cs`, migrates v1 files). Every daemon file
  operation is appended to `file-access.log` (audit trail, shown in the dialog).
- The Hatch settings UI drives it via the bridge (`requestFileSystemAccessPermission`,
  `setFullDiskAccessEnabled`, `setFileSystemPhotoAccess`, `addBlockedFolder`,
  `removeBlockedFolder`, `refreshLocalConnectors`); the host pushes
  `setFileSystemAccessSettings` snapshots the UI renders, and a
  **Manage local file access…** dialog is also in the tray menu
  (`GrantsWindow`, `MainWindow` tray icon). Writes in `ask` folders prompt
  natively (`ApprovalWindow`, 25s auto-deny); there are also Explorer
  right-click entries (`Grant Muse access (read/write/ask)`, `Block Muse access`)
  backed by `--grant-folder`.
- Media upload (`endoRupload`) is real: bytes from the composer are POSTed to
  `rupload.meta.ai` with the SSR `accessToken` as the OAuth token and the
  returned `media_id` is handed back to the app (`Rupload.cs`); verified
  headlessly with `--test-upload=<file>`.

The local-connector daemon is also implemented (`port/MusePort/Daemon/`):
a second Noise gateway client (`Noise_XX_25519_AESGCM_SHA256`, mirroring the
bundle's transport) that registers as a linked node (stable persisted
identity in `node.json`), heartbeats, and executes
`files.list/search/read/grep/write/edit/mkdir/rename/copy/trash/delete`,
`system.run` (pwsh in a granted cwd) and `system.which` invokes from the
cloud VM under the grant ledger above. Results go back via
`nodes/invoke-ack` + `nodes/invoke-result`
(`{ok, payload, transfer:{mode:"full"}}` envelope). Verified end-to-end:
the agent lists `C:\Users\sagea\Projects`, greps contents, and runs shell
commands through the daemon. Test modes: `--test-daemon`,
`--test-daemon-e2e` (drives a chat prompt + screenshot).

`files.upload` copies a local file to the VM media store via rupload and
returns `{uploaded_path, media_id, size}` plus inline `content` for text
files ≤1 MB (the native chunked-transfer mode additionally requires a
pending datatype-bearing upload session that couldn't be elicited, so
`uploaded_path` is a reference, not a VM-filesystem path — verified
end-to-end via agent read-back of the inline content).

Not yet implemented: chunked invoke-result transfers for very large
payloads (full-mode covers everything our command caps produce), Windows
device control (UI Automation), dictation, voice/RTC calls, data export
(cancelled), notifications, and app updates.

Personal experimentation only — the extracted bundle is Meta's proprietary
code; don't redistribute modified copies.
