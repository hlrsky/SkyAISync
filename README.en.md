# SkyAISync

[简体中文](README.md) · **English** · [Design and validation](DESIGN.en.md)

SkyAISync is a standalone Windows x64 application for syncing AI conversations between two PCs running T3 Code, Codex, Antigravity or DeepSeek Harness. **No plugin is required. Bring your own storage.** Manage project files and uncommitted changes separately with Git or your usual tools.

[Download the v0.4.3 installer](https://github.com/hlrsky/SkyAISync/releases/download/v0.4.3/SkyAISync-0.4.3-win-x64-Setup.exe) · [Releases and SHA-256 checksums](https://github.com/hlrsky/SkyAISync/releases/tag/v0.4.3)

No GitHub sign-in required. The unsigned per-user installer includes .NET 11. Before upgrading, right-click the tray icon and select **Exit SkyAISync**. Upgrades and uninstall preserve settings and backups.

## [Set sync password](README.md#首次设置)

1. Prepare each local checkout and open it in the appropriate AI client on both PCs. Configure the same self-hosted HTTPS service or private OSS bucket and prefix. SkyAISync provides no storage. **Saved** confirms local settings only.
2. Review detected Git projects. A common Git `origin` matches checkouts in different folders. Detected projects, including future matches, are selected by default. Uncheck any to exclude them. Chats transfer only for matching projects selected on both PCs.
3. **Set sync password** → **Personal sync password** (8–128) → **Connect and enable**
   - **No sync password was found here** → **Confirm sync password** → **Create and enable**
   - [v0.4.2 → v0.4.3](README.md#从旧版升级) · **Manage sync** → **Switch to sync password**
   - **Use the same folder and password on both PCs. The PCs can connect at different times.**
4. **Include all eligible past chats** is on by default. Initial sync uploads readable completed conversations for matching projects. Allow for bandwidth and storage use. Turning this off limits local uploads to new and updated chats, including prior context. Existing uploads remain.

**Missing a project?** Open its root in the client and rescan, or use **Add folder**. For a project without Git or a remote, copy the project code from the first PC and enter it on the other when adding the folder. Choose a checkout manually if several share one remote. A project code cannot decrypt chats.

## Switching PCs

The 0.4.4 source build shows downloads and imports separately. While the target client is busy, SkyAISync can cache up to 512 MiB of verified ciphertext. Quit the listed clients and leave SkyAISync running in the tray. The next cycle checks the remote catalog and packets again before import. Large initial imports may take several cycles. Reopen the client after import.

If the tray reports expired Alibaba Cloud CLI authorization, repeat [OAuth sign-in](https://help.aliyun.com/en/cli/oauth-credentials) with the same profile and configuration directory, then select **Sync now**. Signing into the console alone does not authorize the CLI. Keep the existing pairing and sync password.

After turn 12 on A, wait for a successful check and verified upload before shutting down. Tray sync checks every minute. Use **Sync now** to check immediately. B can receive updates while A is offline. Fully quit the target AI client so the next cycle can back up and import the chat. Reopen the same conversation for turn 13. Repeat when switching back. Historical messages are never automatically sent or executed.

- Repeat sync preserves native IDs and skips duplicates. Only changed conversations get new full snapshots. Diverging histories stay separate. Deletion and archiving do not propagate.
- Match the same client and entry point on both PCs. Antigravity desktop and CLI have separate indexes. Live models resumed chats both ways in native service or command-line tests for all four clients. Desktop sidebar flows still need verification. See [versions and limits](DESIGN.en.md).
- Use **Manage sync** to pause, resume or **Disconnect this PC**. Closing with × keeps the tray app running. Look under **Show hidden icons** and double-click to reopen. Sign-in startup is enabled by default and can be disabled in Settings.
- **Resume chat** still supports manual, individual transfers. After confirming upload, use the separate 64-character transfer code on the other PC to download, verify and confirm offline import. Automatic sync handles this step for you.

## Storage and safety

- **Self-hosted HTTPS** must support PUT and GET of the original binary object at `skyaisync/v1/<key-digest>.sky` under your API root. Set `SKYAISYNC_RELAY_TOKEN` for optional Bearer authentication. Restrict read and write access. Automatic sync expects HTTP 404 for missing objects and support for `If-None-Match: *` on initial creation.
- **Alibaba Cloud OSS** requires your own regional HTTPS endpoint and private bucket. A blank prefix uses `skyaisync/v1/` in the bucket. The prefix `team` uses `team/skyaisync/v1/`. Check the full folder on both PCs before pairing. Limit access to the sync folder (`GetObject`, `PutObject`, [`AppendObject`](https://help.aliyun.com/zh/oss/developer-reference/appendobject)).
- **OSS credentials** are selected independently on each PC. An authorization failure never switches to another source. The installer contains no accounts, bucket names, credentials or CLI.
  - **AccessKey**. Enter a RAM user's AccessKey ID and AccessKey Secret directly, without installing a CLI. Temporary credentials also require the STS token and manual renewal on expiry. Windows DPAPI protects the saved credentials for the current user and storage location. They are never shown again. Leave all fields blank to keep them at the same location or enter the full set to replace them.
  - **Environment**. Set `OSS_ACCESS_KEY_ID`, `OSS_ACCESS_KEY_SECRET` and optionally `OSS_SESSION_TOKEN` for the app process. Exit from the tray and restart the app after changes.
  - **CLI OAuth**. Optional. Place the [Alibaba Cloud CLI](https://help.aliyun.com/en/cli/install-update-alibaba-cloud-cli) executable `aliyun.exe` in `%LOCALAPPDATA%\SkyAISync\Tools`, sign in with [OAuth](https://help.aliyun.com/en/cli/oauth-credentials) and select the correct profile.
- Each upload is a full encrypted package up to 64 MiB. The destination appends missing history. Automatic mode retries after an outage. Retry manual transfers yourself. Shutting down before upload leaves only the last successful transfer available. On conflict keep the remote package and code alongside your local history. Clean up remote objects, old versions and clipboard contents yourself.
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

**Check for updates** queries this repository's GitHub Releases only when clicked. The panel shows the current version, check result and retry action. Press Esc to close it. It compares stable versions tagged `vMAJOR.MINOR.PATCH`. Release checks and downloads work without signing in. To update, download the release, quit the old app and run the new installer. Update checks do not send storage settings, project paths or conversations.

The portable build extracts its runtime on first launch. This compatibility setting triggers [NETSDK1244](https://github.com/dotnet/sdk/issues/57465) and allows mixed-mode WPF components to load on .NET 11.
