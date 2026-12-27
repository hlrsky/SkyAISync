# SkyAISync

[简体中文](README.md) · **English** · [Design and validation](DESIGN.en.md)

SkyAISync is a standalone .NET 11 Windows app for moving selected AI conversations between your own PCs. It keeps the original conversation ID in the same client. **No plugin is required. You must provide storage.** Use Git or your usual tools to manage project files and uncommitted work.

**0.3.1 is experimental.** Two Windows PCs exchanged encrypted chats through user-configured OSS. T3 Code, Codex, Antigravity CLI and DeepSeek Harness kept the original conversation ID. Live models recalled a random token from the other PC in both directions. These checks used isolated profiles and native services or command-line interfaces. Desktop sidebar flows remain unverified. Try a disposable chat first.

## Install

[Download the Windows x64 installer for v0.3.1](https://github.com/hlrsky/SkyAISync/releases/download/v0.3.1/SkyAISync-0.3.1-win-x64-Setup.exe) · [Releases and SHA-256 checksums](https://github.com/hlrsky/SkyAISync/releases)

Sign in to GitHub with access to the private repository. The installer includes .NET and installs for the current user with a Start menu shortcut and Windows uninstall support. Quit the tray app before upgrading. Updates and uninstall preserve local settings and backups. The installer is unsigned.

## Dark interface and startup

The main window shows linked projects and local clients. Open **Details** to see what has been tested. **Saved** confirms the local settings were stored. Transfers verify storage access.

**Start with Windows** is selected by default during installation. At sign-in, the app starts quietly in the tray and waits until you open the window to scan local indexes. Closing the window with × leaves the app running in the notification area. Look under **Show hidden icons** if needed. Double-click the icon or launch the app again to reopen the window. Right-click the icon and select **Exit SkyAISync** to quit. The startup switch in **Settings** applies immediately and survives upgrades. Startup never uploads or imports conversations or checks for updates.

## Continue on another PC

1. Prepare the project separately on each PC. Launch `SkyAISync.exe` and configure the same storage location, bucket and prefix on both. Saving checks the format only. Switch between English and Simplified Chinese in the top bar.
2. Link each local project root. A shared Git `origin` matches across different paths. Without a remote or Git, copy the **project pairing code** from A when linking B. Only exact roots match. Initialize local data in the destination client. Register the folder in T3 first. Antigravity needs an existing unambiguous project record.
3. After turn 12 on A, choose **Resume chat**, pick the client and chat, review it and confirm upload. Wait for verified read-back. Save the **64-character transfer code** securely before shutdown. It is the decryption key. Switching clients or closing the dialog clears it. A project pairing code cannot decrypt a chat.
4. In the same project and client on B, paste the transfer code and download for verification. The chat stays in memory at this point. Quit the target client fully and confirm offline import. A busy client, unsupported version or divergent history blocks the write. Leave database journals intact.
5. Open the client. T3 Code, Codex and Antigravity CLI request the original ID. Antigravity desktop and CLI use separate indexes. Choose the same one on both PCs. For Antigravity desktop and DSH, select the chat in the sidebar. Check the context and type turn 13 yourself. Upload from B and import on A using the new code for turn 14. SkyAISync never sends or executes historical messages automatically.

## Storage and safety

- **Self-hosted HTTPS** must support PUT and GET of the original binary object at `skyaisync/v1/<key-digest>.sky` under your API root. Set `SKYAISYNC_RELAY_TOKEN` for optional Bearer authentication. Restrict read and write access.
- **Alibaba Cloud OSS** needs a regional HTTPS endpoint, private bucket and optional prefix. Supply `OSS_ACCESS_KEY_ID`, `OSS_ACCESS_KEY_SECRET` and, for temporary credentials, `OSS_SESSION_TOKEN` in the process environment. Scope read and write access to your prefix. Keep secrets out of URLs.
- **Optional OAuth login**. Place the [Alibaba Cloud CLI](https://help.aliyun.com/en/cli/install-update-alibaba-cloud-cli) executable `aliyun.exe` in `%LOCALAPPDATA%\SkyAISync\Tools`, sign in with [OAuth](https://help.aliyun.com/en/cli/oauth-credentials) and select the desired profile. Enable **Use the local Alibaba Cloud CLI OAuth login** in OSS settings. The CLI refreshes short-lived credentials. Sign in again if refresh fails. The installer excludes the CLI and account configuration.
- Each upload is a full encrypted package up to 64 MiB. The destination appends missing history. Retry manually after an outage. Shutting down before upload leaves only the last successful transfer available. On conflict keep the remote package and code alongside your local history. Clean up remote objects, old versions and clipboard contents yourself.
- Messages may contain sensitive text. Antigravity stores binary steps that may also include tool results, paths or code. Check them in the source client because no text preview is available. Only import packages you created.
- Settings live in `%LOCALAPPDATA%\SkyAISync\storage.json`. The adjacent `Backups` directory holds local plaintext backups that can include other conversations and indexes. Backups are never uploaded. Undo the last import in the same dialog while the client is closed and files remain unchanged. Remove old backups when no longer needed.
- Returning to a T3 thread with local runs requires a verified local Codex link. Close both clients. The importer backs up and extends that thread's associated Codex log as well.

See [tested versions, results and acceptance criteria](DESIGN.en.md).

## Build and update

Install the .NET 11 SDK on Windows. From the repository root, run the following commands. The portable executable in `artifacts\win-x64` includes the runtime.

```powershell
dotnet build SkyAISync.slnx -c Release
dotnet test --solution SkyAISync.slnx -c Release
dotnet publish src/SkyAISync/SkyAISync.csproj -c Release -r win-x64 --self-contained true -p:PublishProfile=Portable -o artifacts/win-x64
```

Compile `packaging\SkyAISync.iss` with Inno Setup 7 to create the installer in `artifacts\release`. The installer includes only the published single-file app.

**Check for updates** queries this repository's GitHub Releases only when clicked. The panel shows the current version, check result and retry action. Press Esc to close it. It compares stable versions tagged `vMAJOR.MINOR.PATCH`. For a private repository, sign in to GitHub to view releases or supply the process with `SKYAISYNC_GITHUB_TOKEN` limited to read-only Contents access for this repository. The app does not save that token. To update, download the release, quit the old app and run the new installer. Update checks do not send storage settings, project paths or conversations.

The portable build extracts its runtime on first launch. This compatibility setting triggers [NETSDK1244](https://github.com/dotnet/sdk/issues/57465) and allows mixed-mode WPF components to load on .NET 11.
