# clowl

A Claude Code plugin with two parts:

- **Night Owl Dark**: a deep-navy dark theme for the Claude desktop and mobile apps.
- **clowl** (Windows only): a small owl that stays on top of every app. It shows whether Claude
  is working, done or idle across all your running sessions. Click it for a list of today's
  tasks. Press and hold it for a radial menu of the running sessions, and pick one to open it in
  the Claude desktop app, or start a new one.

| Owl | Means |
| --- | --- |
| Eyes shut, floating "z"s | every session is idle |
| Looking around, `>_` on its belly | a session is working |
| Happy eyes, sparkles | a session just finished |

## Install

At the prompt of a Claude Code session:

```
/plugin install clowl --marketplace faiqsyhmi/clowl
```

Or from a shell:

```powershell
claude plugin marketplace add faiqsyhmi/clowl
claude plugin install clowl@clowl --scope user
```

Start a new session afterwards. The theme applies straight away; on Windows the owl appears in
the bottom-right corner the first time.

Remove it with `claude plugin uninstall clowl@clowl`.

## Using the owl

- **Click** the owl to open or close today's task list (see below).
- **Hold** the owl for a moment to open the session menu. Move toward a session and let go to
  open it, or let go on the owl and click one. Esc or a click elsewhere closes the menu.
- **Drag** to move it; it remembers where you leave it.
- **Right-click** for "Move to corner" or "Hide owl".
- After "Hide owl" it comes back with the next new session, or start it yourself:

```powershell
Start-Process "$env:LOCALAPPDATA\clowl\clowl.exe" "`"$env:LOCALAPPDATA\clowl\sessions`""
```

## The task list

Every session you used today, in four groups: needs you, working now, ready to check, and done
today. Sessions whose titles start with the same ticket number (`PAT-1234`, `#27082`) share a card.

- Click a card to open its session in the Claude desktop app.
- Tick a card off when you are done with it. New activity in the session brings it back.
- Drag the top to move the list, or an edge to resize it. It opens beside the owl each time.
- "On top" keeps it above other windows. Esc, ✕ or another click on the owl closes it.

## How it works

- `hooks/register.tsx`: the plugin. It sets the theme, starts the owl when a session starts, and
  writes that session's state to `%LOCALAPPDATA%\clowl\sessions\<session id>.txt`.
- `overlay/launch.ps1`: builds `overlay/clowl.cs` and `overlay/tasks.cs` into
  `%LOCALAPPDATA%\clowl\clowl.exe` with the .NET Framework compiler that ships with Windows
  (nothing to install), starts it, and tells the plugin where to write.
- `overlay/clowl.cs`: the owl window and radial menu, one per Windows login. It uses about
  5–20 MB of memory and almost no CPU.
- `overlay/tasks.cs`: the task list. It reads the desktop app's session files, never changes them,
  and keeps its size and your ticks in `%LOCALAPPDATA%\clowl\tasks.json`.

The plugin makes no model calls and adds nothing to the prompt, so it costs no tokens.

Opening a session uses the desktop app's `claude://code/continue?session=<id>` link, which is
not a documented API, and neither are the session files the task list reads; a Claude app update
could change them.

## Credits

- The theme's colors are inspired by [Night Owl](https://github.com/sdras/night-owl-vscode-theme)
  by Sarah Drasner (MIT).
- `hooks/make-colors.js` and `hooks/make-colors.d.ts` come from Claude Code's plugin-authoring
  tools and are not covered by this repository's license.

## License

MIT, see [LICENSE](LICENSE), except the files named above.
