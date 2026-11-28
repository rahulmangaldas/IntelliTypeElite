# IntelliType Elite

Keymapper tray app (WinForms, .NET 10, `net10.0-windows`) for a Microsoft Wireless Desktop Elite keyboard. This folder is the git repo root (public: github.com/rahulmangaldas/IntelliTypeElite). Ships framework-dependent (needs the .NET 10 runtime), not self-contained, to keep the release small.

## Rule: don't build
Don't run `dotnet build`/`publish`, stop/restart the running app, or regenerate the installed/autostart copy unless explicitly asked in that turn. Editing source/config files is fine.

## Device
- Receiver VID `0x045E`, PID `0x008A`; a composite HID device, so `HidListener` opens all enumerated collections with that VID/PID in parallel.
- Button/wheel reports: ID 4 (buttons), 6 (wheel). The mapping (byte offset + bit mask per button) is authoritative in `config.json`; it was found empirically with `support\HidDiscovery\` (git-ignored throwaway console tool, same target framework).
- Media keys (Mute, Stop, Play/Pause, Vol Down/Up, Prev/Next, Media) are report 4 byte 1, bits 0x01-0x80 in that order; they also still reach Windows as media keys, so an action here runs in addition. F-Lock sends no HID event (firmware-only).
- Microsoft's IntelliType 8.2 installer is kept in git-ignored `support\IntelliType Pro 8.20.469.0\` (not ours to redistribute) for `itypedevices.xml`/`commands.xml` (the latter has ~130 apps' per-app command overrides beyond what's in `config.json`). If missing, re-extract `support\IntelliType Pro 8.20.469.0 Setup.exe`, or find `ITPx64_1033_8.20.469.0.exe` on web.archive.org (the official download was pulled).

## config.json
- The **live** config is `%USERPROFILE%\.config\IntelliTypeElite\config.json` (`%XDG_CONFIG_HOME%` if set). Edit that, not the repo copy. It hot-reloads on save (`ConfigWatcher.cs`); only `device.vendorId`/`productId` changes need a restart.
- The repo's `config.json`/`config.schema.json` are the bundled default template, copied next to the exe; `Program.cs` seeds the live copy from it on first run. Dev build and installed copy share the one live config.
- Keep `config.schema.json` (referenced by `"$schema"`) in sync with `Config.cs`.
- Each button: default `action`, optional `appOverrides` (keyed by process name, case-insensitive but write lowercase) and `modifierOverrides` (Shift/Ctrl/Alt/Win via `GetAsyncKeyState`). Resolution: app match, then modifier within that scope, then plain default (nesting is app → mod). Packaged apps (Media Player, Calculator, Settings) use the real process behind the `ApplicationFrameHost` frame, e.g. `microsoft.media.player`.
- Action types: `None`, `Keystroke` (`SendInput`, `"ctrl+shift+t"`), `Launch` (`path`/`args`), `CloseWindow` (posts `WM_SYSCOMMAND`/`SC_CLOSE`; used instead of Alt+F4 because UWP apps ignore a synthetic Alt+F4), `ShowFavorites` (MyFavorites1-5 overlay), `Sequence` (`steps`: keystrokes, text, pauses; background task, one at a time). An unknown key token sends nothing.
- Logging is off unless launched with `/log` (writes `IntelliTypeElite.log`, shows tray "Open log").

## File unblocker (`FileUnblocker.cs`)
Strips `Zone.Identifier` from safe file types. Config `fileUnblocker` (hot-reloaded; template ships `enabled: false`, real folder list only in the live config).
- Only `extensions` are touched (default PDF, images, video, audio); executables, scripts, Office files and archives keep their mark.
- One `FileSystemWatcher` per folder, debounced by `settleMs` (browsers write, rename, then stamp); sharing violations retried 5× 2 s apart. A sweep runs at startup, on config change and every `sweepIntervalMinutes` (watcher buffers overflow, folders get recreated; `Error` triggers a sweep and each sweep first recreates dead watchers). Tray "Unblock files now" runs the same sweep; a request during a sweep loops once more.
- Normalized on load: `settleMs` 0..60000, `sweepIntervalMinutes` 0..10080, null list/section = defaults. If still unapplicable the feature stays off (logged with `/log`) and retries on next reload.
- Read-only files stay marked on purpose (clearing the flag changes metadata OneDrive syncs).
- Live config uses `%OneDriveCommercial%`/`%OneDriveConsumer%` (`%OneDrive%` is the *business* root here); `%USERPROFILE%` is `C:\Users\<name>` with no Documents/OneDrive. Folders are `%VAR%`-expanded with junctions resolved; junctions *inside* a watched folder aren't followed (double-processing); a folder nested in another watched folder is dropped.
- OneDrive cloud-only placeholders (`RECALL_ON_*`) are skipped. Removal is `DeleteFileW(path + ":Zone.Identifier")`; "file not found" means no mark (normal).

## Mac mode (ShareMouse)
When the Mac has the keyboard, `MacModeDetector` makes a button use `macAction` (not `action` or any override; no `macAction` = nothing). Only `Keystroke`, `Sequence`, `None` are honored there.
- Detection is stateless at press time and driven by top-level `layout` (omit to disable): ShareMouse running with an established TCP connection owned by a `ShareMouse` process to a LAN address (no hard-coded port; read via `GetExtendedTcpTable`, IPv4 + IPv6; cached ~2 s) AND the Windows cursor on a PC-screen edge bordering a `macos` monitor in `layout.monitors`. A `Sequence` started in Mac mode re-checks before every step and stops if the cursor returned. When the mouse crosses to the Mac, the Windows cursor freezes at the exit edge while raw mouse movement keeps arriving; the cursor-visible flag and ShareMouse windows/TCP/I-O counters don't change on crossing (the arrow image is blanked, see Cursor recovery; Mac mode doesn't use that).
- Layout: rows top to bottom, items left to right, e.g. `[["windows:3840x2160", "macos:3840x2160"], ["none:25%", "macos:1920x1080"]]`. `none:N%` is a gap, N% of the first monitor's width in row 1. Exactly one `windows` entry. Only relative proportions matter. Limits: items are top-aligned and a row starts below the tallest item above (centred/bottom-aligned Mac screens can't be described); `none:N%` needs a monitor in the first row.
- Keys: ShareMouse maps Win → Cmd (`cmd` aliases the Windows key). It forwards `SendInput` keystrokes but **not** the special keys (Back/Forward/Mail/Home/Calculator/Sleep), hence `macAction`s on those. Launching a Mac app = `Sequence`: `cmd+space`, type the name, Return (tune `delayMs` if Spotlight drops characters).
- Verified: on the Mac, ShareMouse swallows the Win key locally, and a physical Win+[ does the Mac's Cmd+[. Unknown: whether special keys also fire on the PC while on the Mac, and whether *injected* `[`/`]`/arrows (no scan code) reach the Mac like physical ones.

## Cursor recovery (`UacResync.cs`)
Config `cursorRecovery` (hot-reloaded): `enabled` (template ships `false`) and `keys` (ShareMouse's return shortcut, default `["esc","esc"]`). A UAC prompt while the Mac has the mouse leaves ShareMouse thinking the Mac is active and the PC arrow blank.
- Observed: ShareMouse blanks the system arrow *image* while on the Mac; handle and `GetCursorInfo` "showing" flag don't change, so only drawing `IDC_ARROW` and counting pixels detects it.
- Trigger: `EVENT_SYSTEM_DESKTOPSWITCH`, one check 1 s after the input desktop is `Default` again (`OpenInputDesktop` is denied on the secure desktop). No polling.
- Fix: ShareMouse's return shortcut, injected (with scan codes) while an invisible ~2x2 window has focus (`AttachThreadInput`); never sent without focus. `SPI_SETCURSORS` only if still blank afterwards (reload alone repaints the arrow but leaves ShareMouse stuck).
- ShareMouse runs as a SYSTEM service that starts a `-user` and a SYSTEM `-logon` instance.

## Autostart
Runs at login via `%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\IntelliTypeElite.lnk`, pointing at a stable published copy (not the dev `bin\`) in `%USERPROFILE%\.local\share\IntelliTypeElite\`. After any code change you want live at next login (only when asked to build):
```
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o %USERPROFILE%\.local\share\IntelliTypeElite
```
