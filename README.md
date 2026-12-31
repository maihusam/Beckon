# Beckon

A tiny status island for Claude Code on Windows. It tells you when Claude needs you.

I kept giving Claude Code a task, moving on to something else, and coming back much later to find it had been waiting for permission the whole time. Beckon sits at the top of the screen so that doesn't happen.

![Beckon showing four sessions](docs/screenshot.png)

| On the right | What it means |
|---|---|
| a timer | working |
| Allow? / Question / Review plan / Input | waiting for you |
| Done / Error | finished |

- One line per session, with a sound when one needs you or finishes
- Folds into a thin line in the session colors, and opens when you hover it
- Click a row to jump to its terminal, hover to see the task
- Drag it anywhere, right-click to mute or quit
- A session that is only waiting for your next prompt is hidden, and so is the island when there's nothing to show
- One small exe, nothing else to install

## Install

Download `Beckon.exe` from the [latest release](../../releases/latest) and run it. The exe isn't signed, so Windows may warn you the first time. Choose **More info**, then **Run anyway**.

It copies itself to `%LOCALAPPDATA%\Beckon`, starts with Windows and adds its hooks to `~/.claude/settings.json`. Your other settings stay as they are, and the old file is saved as `settings.json.beckon.bak`.

You need Windows 10 or 11 and Claude Code 2.1.335 or newer. I've tested it on Windows 11.

To remove it, run this in PowerShell:

```powershell
& "$env:LOCALAPPDATA\Beckon\Beckon.exe" --uninstall
```

## Build

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

This uses the C# compiler that already comes with Windows. The exe is written to `release\`.

## How it works

Claude Code runs `Beckon.exe hook` on events like a new prompt, a tool call or a permission request. That writes a small file for the session, and the island reads those files. Nothing leaves your computer.

## Known limits

- After you approve a permission, the row can stay on "Allow?" until that command finishes, because no hook fires at the moment you approve.
- Clicking a row brings up the terminal window, not the exact tab.
- Each hook takes about 0.1 to 0.2 seconds.

## License

[MIT](LICENSE)
