# OpenStreamMS — custom fork (`riyazalsodie/OpenStreamMultiSeat`)

Based on the OpenStreamMS **v2.4.2** release (`84dc513`) with the customizations below.
MIT-licensed, same as upstream. The `upstream` remote points to `OpenstreamCo/OpenStreamMultiSeat`
so newer releases can be merged later.

## 1. Control tab — block websites and apps on this PC

New tab **Control** in the dashboard (right after *Extensions*), backed by `/api/block/*`.

### Block websites
- Adds the domains to the Windows hosts file (`C:\Windows\System32\drivers\etc\hosts`) inside a
  managed section:
  ```
  # >>> OpenStreamMS site blocklist (managed) >>>
  0.0.0.0 example.com
  0.0.0.0 www.example.com
  # <<< OpenStreamMS site blocklist (managed) <<<
  ```
- Accepts a bare domain or a full URL (`https://www.youtube.com/watch?v=…` → `youtube.com`);
  always blocks both the apex and `www.` host. DNS cache is flushed after every change.
- Master switch to pause/resume blocking without deleting the list.
- Applies to the whole PC (main desktop and every seat) through the system resolver.
  (Browsers with their own Secure DNS / DoH server may bypass the hosts file.)

### Block apps
- Blocks programs by executable name (`chrome.exe`, `msedge.exe`, `discord.exe`, …) so they
  cannot start from the Start menu, desktop, Win+R, shortcuts or another program.
- Implemented with `HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\<exe>`
  → `Debugger = C:\ProgramData\OpenStreamMS\OsmsBlock.exe`.
- `OsmsBlock.exe` (4.6 KB stub in `tools/`, compiled with the .NET Framework `csc`, embedded in
  `OpenStreamMS.dll`) shows a short "Blocked by OpenStreamMS" notice and exits.
- Unblocking removes the IFEO value/key. Core Windows processes (explorer, winlogon, …) are
  rejected. State is persisted in `C:\ProgramData\OpenStreamMS\block-state.json` and re-applied
  when the service starts.

**Files:** `Services/Blocking/ContentBlocker.cs`, `Core/Api/BlockEndpoints.cs`, `Tools/OsmsBlock.cs` (+ `.exe`),
`Core/wwwroot/control.js`, plus small hooks in `Program.cs`, `Core/wwwroot/index.html`,
`Core/wwwroot/seats.js`, `Core/wwwroot/style.css`, `OpenStreamMS.csproj`.

**API:**
- `GET /api/block/status` → `{ sitesEnabled, domains, apps, hostsPath, blockerPath }`
- `PUT /api/block/sites` `{ enabled, domains: [...] }`
- `PUT /api/block/apps` `{ apps: [...] }`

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

```powershell
dotnet publish OpenStreamMS.csproj -c Release -r win-x64 --self-contained true -o publish
```

The blocker stub is already compiled (`tools/OsmsBlock.exe`); rebuild it with:

```powershell
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:winexe /optimize+ /out:tools\OsmsBlock.exe tools\OsmsBlock.cs
```
