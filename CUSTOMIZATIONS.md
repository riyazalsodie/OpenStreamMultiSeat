# OpenStreamMS — custom fork (`riyazalsodie/OpenStreamMultiSeat`)

Based on the OpenStreamMS **v2.4.2** release (`84dc513`) with the customizations below.
MIT-licensed, same as upstream. The `upstream` remote points to `OpenstreamCo/OpenStreamMultiSeat`
so newer releases can be merged later.

## 1. Control tab — block websites and apps on the seats (main PC unaffected) or on the whole PC

New tab **Control** in the dashboard (right after *Extensions*), backed by `/api/block/*`.
A scope selector at the top chooses where the rules apply:

- **Seats only** (default) — only the OpenStreamMS seats. The main desktop keeps working normally.
- **Whole PC** — the main desktop and every seat.

### Block websites
- **Seats only** (default): the service serves a PAC script at `http://127.0.0.1:<ApiPort>/proxy.pac`
  (public, no login) and sets `AutoConfigURL` in the HKCU of each seat's Windows account
  (`osms-…` isolated users, or the session user of non-isolated seats) to
  `http://127.0.0.1:<ApiPort>/proxy.pac?osms=1&v=…`. The PAC sends blocked domains (and all
  their subdomains) to a small local proxy (`127.0.0.1:49555`) that answers `403 Forbidden`
  with a "This website is blocked" page. Seat browsers (Chrome, Brave, Edge, Firefox using the
  system proxy) pick up the change even while running; the main PC is not touched at all.
  The Windows hosts file stays clean. Seat users are re-synced every 5 s, so rules added before
  the seat logs in are applied as soon as its registry hive is loaded.
- **Whole PC**: writes a managed section in `C:\Windows\System32\drivers\etc\hosts`:
  ```
  # >>> OpenStreamMS site blocklist (managed) >>>
  0.0.0.0 example.com
  0.0.0.0 www.example.com
  # <<< OpenStreamMS site blocklist (managed) <<<
  ```
  and flushes the DNS cache.
- Accepts a bare domain or a full URL (`https://www.youtube.com/watch?v=…` → `youtube.com`);
  everything is normalized to the apex domain. A master switch pauses/resumes blocking without
  deleting the list.
- Limitations of seats-only website blocking: it relies on the Windows system proxy (PAC), so
  apps that ignore the system proxy (some games and CLI tools) may still reach the sites. Hosts
  files cannot be scoped per Windows session, hence the PAC approach.

### Block apps
- Blocks programs by executable name (`brave.exe`, `chrome.exe`, `discord.exe`, …).
- **Seats only** (default): **no IFEO registry keys are written**; the main desktop launches the
  program normally. Each seat's `SeatAgent` runs a lightweight watcher thread inside its own
  Windows session (as SYSTEM) that polls the blocked list and closes any matching process in
  that session (with its process tree, typically within ~120 ms), then shows the short
  "Blocked by OpenStreamMS" notice (`OsmsBlock.exe --notify brave.exe`, 3.5 s topmost dialog on
  the seat). The service also closes matching processes in non-console sessions immediately
  when the list or scope changes and every 5 s.
- **Whole PC**: uses `HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\<exe>`
  with `Debugger = C:\ProgramData\OpenStreamMS\OsmsBlock.exe` (the notice-only stub). The target
  never starts; it works from Start menu, desktop, Win+R, shortcuts or another program. Switching
  back to *Seats only* removes every IFEO key that points to our stub.
- `OsmsBlock.exe` (4.6 KB stub in `tools/`, compiled with the .NET Framework `csc`, embedded in
  `OpenStreamMS.dll` and extracted to `C:\ProgramData\OpenStreamMS\OsmsBlock.exe`) only shows the
  notice and exits after 3.5 s.
- Core Windows processes (explorer, winlogon, …) are rejected. State is persisted in
  `C:\ProgramData\OpenStreamMS\block-state.json`, and re-applied when the service starts.

**Files:** `Services/Blocking/ContentBlocker.cs`, `Core/Api/BlockEndpoints.cs`,
`tools/OsmsBlock.cs` (+ `.exe`), `Services/Seats/SeatAgent.cs` (block watcher),
`Core/wwwroot/control.js`, plus small hooks in `Program.cs` (`/proxy.pac` public path,
`MapBlockApi`), `Core/wwwroot/index.html`, `Core/wwwroot/seats.js`, `Core/wwwroot/style.css`,
`OpenStreamMS.csproj`.

**API:**
- `GET /api/block/status` → `{ sitesEnabled, scope, domains, apps, seatUsers, hostsPath, blockerPath, pacUrl }`
- `PUT /api/block/sites` `{ enabled, domains: [...] }`
- `PUT /api/block/apps` `{ apps: [...] }`
- `PUT /api/block/scope` `{ scope: "seats" | "all" }`
- `GET /proxy.pac` (public) → PAC script used by seat browsers

## 2. Seat mouse cursor fix (RDP / FreeRDP seats)
- `Services/Seats/SeatHost.cs`: `CursorRenderer` now handles
  `DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MASKED_COLOR` (type 4) and falls back to a built-in arrow
  shape when the session reports no pointer shape, so the cursor is visible on the seat monitor.
- `Services/Seats/SeatAgent.cs`: the fast cursor poller reports the cursor visible while the
  input desktop is reachable.

## 3. Split keyboard/mouse combo receivers
- `Services/Seats/SeatUsbCapture.cs` / `SeatManager.cs`: `FindTargets(port, kind)` only captures
  the interface matching the seat device kind. On a wireless receiver that exposes both a
  keyboard and a mouse on one USB port you can give the seat just the keyboard (or just the
  mouse) and keep the other half on the console.
- `Services/Seats/SeatInput.cs`: the Raw Input fallback router only routes an event when that
  port *and* kind belong to a seat; the console half of a shared receiver is ignored.
- `Services/Gamepad/GamepadSessionIsolation.cs`: call-site update for the new signature.

## Build

`OpenStreamMS.csproj` pins `<Version>2.4.2</Version>` (upstream leaves `2.0.0` locally because CI
sets the real version from the release tag). Without that, the dashboard thinks the upstream
2.4.2 release is an update and clicking **Update** runs the official installer, replacing this
custom `OpenStreamMS.dll`/`wwwroot` with the upstream build — which loses the cursor fix, the
split-receiver fix and the Control tab. Do not install an upstream update over this fork unless
you rebuild and redeploy the fork's DLL and `wwwroot` afterwards.

```powershell
dotnet publish OpenStreamMS.csproj -c Release -r win-x64 --self-contained true -o publish
```

The blocker stub is already compiled (`tools/OsmsBlock.exe`); rebuild it with:

```powershell
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:winexe /optimize+ /out:tools\OsmsBlock.exe tools\OsmsBlock.cs
```
