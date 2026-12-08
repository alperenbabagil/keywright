# Keywright for Windows

An early port of [Keywright](../README.md) to Windows 10 and 11: a tray app and MCP server that
lets AI agents (Claude Code, Codex, Cursor, …) click, type, take screenshots, read the UI and use
the clipboard on your PC, **only while you have it unlocked**, and only for programs you approved.

**Download:** `Keywright-0.1.0-windows-x64.zip` from the
[Windows release](https://github.com/alperenbabagil/keywright/releases/tag/windows-v0.1.0). Unzip
it and run `Keywright.exe` (no .NET needed). It isn't code-signed yet, so the first time
SmartScreen warns: choose **More info › Run anyway**.

## How it differs from the Mac app

macOS keeps screen recording and input control behind per-app permissions, so on the Mac
Keywright's main job is to hold those permissions so your terminal doesn't have to. **Windows has
no such permissions:** any program you run can already read your screen and send input. So on
Windows Keywright can't take powers away from your terminal. What it gives you is:

- **One switch.** Agents get a single MCP endpoint that does nothing until you unlock it with
  Windows Hello (or your Windows password when Hello isn't set up), locks itself after 15 idle
  minutes and at most 4 hours, and stops a running call the moment you lock.
- **You approve each program.** The first time a program (say `claude` in Windows Terminal)
  calls a tool, you confirm with Windows Hello or your password. The approval lasts until you quit
  Keywright or choose *Forget approved agents*.
- **A record.** Every call, approval and lock goes to
  `%LOCALAPPDATA%\Keywright\Logs\keywright.log`.
- **An agent told to use it.** The server's instructions ask agents to use Keywright and not
  SendKeys, AutoHotkey or pyautogui, which would skip the lock.

Keywright runs **without administrator rights** on purpose: Windows (UIPI) then stops it from
driving elevated windows and the UAC prompt.

The token is stored encrypted for your Windows user (DPAPI), so any program running as you can
read it. It keeps out other users, other machines and web pages; your lock and the per-program
approval are what keep out local programs.

## Build and run

Needs the .NET 8 SDK. `build.ps1` runs the tests and makes a self-contained zip (no .NET needed
on the PC that runs it) in `windows\dist`:

```powershell
cd windows
.\build.ps1
.\dist\Keywright\Keywright.exe
```

The exe isn't code-signed yet, so SmartScreen warns the first time (More info › Run anyway).

Keywright shows a tray icon (gray while locked) and asks you to unlock. Right-click it for the menu:
Unlock / Lock, Pause (`Ctrl+Alt+Win+Esc`), approved agents, auto-lock, *Copy Claude Code
command…* and *Copy MCP JSON config…* (both ask for Hello or your password, because they hold the
token), *Start at sign-in*, and the log.

## Connect an agent

Use *Copy Claude Code command…* from the tray menu and run it in your terminal. It looks like this:

```
claude mcp add --transport http keywright http://127.0.0.1:47615/mcp --header "Authorization: Bearer <token>"
```

## Tools

Same names and arguments as on the Mac where the feature exists on both:

| Group | Tools |
|---|---|
| Info | `status`, `displays`, `cursor`, `sleep`, `say` |
| Mouse | `warp`, `move`, `move_to`, `drag`, `push_edge`, `click`, `down`, `up`, `scroll` |
| Keyboard | `key`, `type_text`, `hold`, `chord`, `release_all` |
| Screen | `screenshot`, `wait_screen_stable`, `wait_for_screen_change` |
| Windows and apps | `list_windows`, `running_apps`, `activate_app`, `launch_app`, `quit_app`, `open_url`, `open_file`, `wait_for_window` |
| UI Automation | `ax_tree`, `ax_find`, `ax_press`, `ax_set_value`, `ax_focus`, `wait_for_ax` |
| Clipboard | `clipboard_get`, `clipboard_set`, `clipboard_change_count` |
| Menus and tray | `menu` (menu bar, or `popup: true` for an open context menu), `status_items`, `click_status_item`, `menu_extra` |
| Focus | `watch_focus` (start / read / stop, with bounces) |
| Microphone and camera | `list_media_devices`, `record_audio` (.wav), `capture_camera_frame` |

Differences from the Mac:

- **Coordinates are physical pixels** on the virtual desktop (origin top-left of the primary
  display). Keywright is per-monitor DPI aware, so screenshots, `list_windows`, `ax_tree` frames
  and `click` all use the same numbers.
- **Modifiers are `ctrl`, `alt`, `shift`, `win`.** `cmd` is refused with a hint to use `ctrl`.
  `key` also takes a whole shortcut such as `ctrl+shift+t`.
- **`scroll` counts notches** by default (`unit: notch`, also `line` and `raw` wheel units).
- The `ax_*` tools use UI Automation: `role` is the control type (`Button`, `Edit`, `MenuItem`…),
  `identifier` is the AutomationId.
- Key tools refuse while a terminal or editor is the active app (Windows Terminal, PowerShell,
  cmd, VS Code, Cursor…), as on the Mac.

- Tray icons are found by name (their tooltip), not by process: Windows doesn't say which
  program owns a tray icon.
- `record_audio` writes .wav (the Mac writes .m4a). Windows asks desktop programs no question for
  the microphone or camera: the switches in Settings › Privacy decide, and a tool that is blocked
  says so.

Not ported yet: `record` (screen video), `record_events`, `watch_events`, `event_taps`,
`selftest`, `force_click` (no Windows equivalent), `chrome_profiles`, `open_chrome`, the `watch` /
`when` options on input tools, and `keywright-run`. `keywright-check` has no Windows version
because there are no permissions to check.

## Settings

Read once at launch from `HKCU\Software\Kuarasoft\Keywright` (DWORD values): `port` (default
47615), `humanQuietMs`, `autoLockIdleMinutes`, `autoLockMaxHours`; `refuseKeysTo` (multi-string)
replaces the list of apps key tools refuse to type into.
