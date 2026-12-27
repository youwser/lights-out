# Lights Out

A small Windows app that shuts your PC down after a set time, at an exact time, or when Claude has finished a job.

![The three ways to schedule a shutdown](docs/preview.png)

## Set up

1. Download [LightsOut.exe](download/LightsOut.exe) and [LightsOut.mcpb](download/LightsOut.mcpb): open each link and click the download button.
2. Put `LightsOut.exe` anywhere you like and double-click it. The app isn't signed, so Windows may show "Windows protected your PC". Click **More info**, then **Run anyway**.
3. To let Claude shut the PC down, double-click `LightsOut.mcpb` and install it in the Claude desktop app. If that does not work, use **Install Extension** under Advanced settings on the Extensions page in Claude. The **After Claude** tab then says "Connected".

## Use

- **Timer**: shut down after a length of time.
- **Exact time**: shut down at a time, once or every day.
- **After Claude**: pick the latest time, press **Wait for Claude**, and end your request to Claude with "When everything is done, shut down my PC with Lights Out."

You can close the window after scheduling. A warning appears one minute before, where you can cancel, wait 10 minutes or shut down now.

If the PC is asleep at the scheduled time, the shutdown is skipped.

## How it works

- The schedule is a task in Windows Task Scheduler, so nothing runs in the background.
- The task uses a copy of the app in `%USERPROFILE%\.lightsout`.
- `LightsOut.exe --mcp` is a local [MCP](https://modelcontextprotocol.io) server with three tools: `shut_down_when_done`, `shutdown_status` and `cancel_shutdown`.

## Build

Run `build.cmd`. It uses the C# compiler that comes with Windows.

To package the Claude extension, put `manifest.json`, `icon.png` and `server/LightsOut.exe` in one folder and run `npx @anthropic-ai/mcpb pack <folder> LightsOut.mcpb`.

## Uninstall

Cancel any scheduled shutdown in the app, remove the extension in Claude, then delete `LightsOut.exe` and `%USERPROFILE%\.lightsout`.
