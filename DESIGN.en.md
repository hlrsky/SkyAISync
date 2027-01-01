# SkyAISync design and validation

[简体中文](DESIGN.md) · **English** · [User guide](README.en.md)

## Pending imports and compatibility in 0.4.4

- After uploads, automatic sync prefetches blocked imports for projects selected on both PCs. Only verified ciphertext is cached under `%LOCALAPPDATA%\SkyAISync\Pending`, named by object digest. Each cycle removes unneeded packets. Import still requires the latest online catalog, target and content checks. Corrupt packets are downloaded again. Prefetch does not acknowledge import.
- Consecutive automatic additions to the same T3 or Codex index share a verified backup within one cycle. External changes trigger a fresh backup. Manual undo remains separate. If Codex leaves WAL and shared memory files, SQLite can checkpoint on close after exclusive file checks. Busy indexes stay protected.
- T3 Code `0.1.19-nightly.20270101.7111` passed writes and native projection reads on a fresh copy of the installed schema. Active runs are deferred. Interrupted progress updates no longer block subsequent complete replies.
- The bundled service in Codex `26.1218.14179.0` passed paginated append, resume and simulated continuation. New paginated messages use `item_completed`. History views may refresh on first resume. DeepSeek Harness `0.4.0-rc.2` passed two-way append, cold reads and lock checks with the JSONL v4 storage module. These checks used synthetic chats and did not cover desktop sidebars or live model replies.

## Codex paginated logs in 0.4.1

Codex log filenames can include a second GUID. SkyAISync checks the indexed conversation ID against the filename and log header, verifies the project directory and page ordinals, and appends to the original file. If a matching log exists without an index entry, import stops to avoid creating a duplicate.

## Automatic sync in 0.4.0

- A single tray job checks every minute. Discovery uses registered project paths and DSH session headers. Only unique Git roots on fixed local disks are auto-matched. Explicit mappings take precedence. Ambiguous, unselected and unmatched projects stay out of automatic transfers.
- A random pair secret is protected locally by Windows DPAPI for the current user and storage location. Each PC writes its own authenticated, encrypted catalog. The catalogs contain project identifiers, native IDs, content digests and packet keys. No bucket listing is required.
- Initial sync includes eligible history by default. Each upload is read back before publication. Local file length and modification time or native timestamps help skip unchanged records. A changed conversation creates a new full snapshot. Imports compare the common prefix and extend the original ID. Old encrypted objects are retained. Avoid deleting active catalogs or referenced snapshots.
- The existing version, backup and idle checks apply to automatic imports. Manual imports suspend the background task. Connectivity and busy-client failures retry. Diverging histories remain separate. Unpairing deletes the local key only. It cannot revoke another device’s key or remove previously transferred data.

## Live model tests in 0.3.1

Two Windows PCs used separate local credentials to access the same private OSS prefix. Each client ran with an isolated test profile. The two empty project roots had different paths and shared a pairing code. The test harness called the SkyAISync transfer and offline import code. A temporary encrypted connection carried the tools and transfer codes. Both PCs stayed powered on.

A created a real chat with a random token. B imported it and asked for that token while adding its own. A imported the return and asked for B’s token. Neither question included the expected answer. All four clients kept the original ID, returned matching answer hashes in both directions and ignored repeat imports. Both project folders stayed empty.

| Client | Verified entry point and scope |
| --- | --- |
| T3 Code | Native services 0.1.18 and 0.1.19-nightly.20261227.6872 with Codex. The earlier .6859 build is still supported |
| Codex | CLI 0.180.0 with desktop 26.1218.6710.0 installed. Returning chats continue local paginated log ordinals. Gaps block writes |
| Antigravity | agy 1.6.4 with desktop 2.43.1 installed. New trajectory databases use version 1. CLI workspace metadata is rebuilt locally. Desktop and CLI packages are separate |
| DeepSeek Harness | Bundled headless entry point from desktop 0.3.0-rc.5, resumed by original session ID |

The test did not import into everyday profiles or exercise each desktop sidebar. It covered text replies only. Tool state, attachments and multi-workspace relocation are outside this check. Regular imports still require closing affected clients and confirming the backup.

## Synthetic sessions in 0.2.0

The standalone app transfers one selected conversation between installations of the same client. Upload and import are manual. No plugins, worktrees or code transfers are required. The following results cover local isolation tests and transfers between two Windows PCs. The 0.2.0 tests used synthetic chats. Writes are restricted to the desktop versions shown. Unknown or updated versions block imports.

| Client | Native evidence | Limits |
| --- | --- | --- |
| [T3 Code](https://t3.codes/docs/remote-access) 0.1.18 and 0.1.19-nightly.20261227.6859 | Beta and Nightly servers on separate PCs resumed the original ID via local Codex. A mock model received each earlier message once | Register the project first. Worktrees are excluded. T3 handles history for a newly imported thread. Existing runs require a strong, idle local Codex link with a matching last exchange. The workspace handoff is never called |
| [Codex](https://developers.openai.com/codex/app-server) desktop 26.1218.6710.0, CLI 0.180.0 | The native CLI on both PCs resumed the original ID. The mock model saw the expected context exactly once | Requires an initialized index. Archived chats are excluded. New imports default to a read-only sandbox with on-request approvals. The app can request [opening the thread](https://learn.chatgpt.com/docs/app/commands) |
| [Antigravity](https://antigravity.google/docs/cli/conversations/) 2.43.1, agy 1.6.4 | Native CLI listings recognized the synthetic ID and title on both PCs. Tests cover duplicate, extended and conflicting synthetic steps. Real body decoding, signed-in replies and embedded path relocation are unverified | Idle, single-workspace top-level chats only. No subtrajectories or battles. The target requires one existing project mapping. Select the chat manually in the sidebar |
| [DeepSeek Harness](https://github.com/deepseek-ai/deepseek-harness/blob/master/apps/desktop/README.zh.md) 0.3.0-rc.5 | Bundled persistence and session validators accepted a v4 log. Both PCs reconstructed the history and reopened the appended synthetic exchanges. Model replies remain unverified | Writes use v4 Zstandard logs with native folder encoding and the Windows session lock. Select the chat in the sidebar |

**Uploaded** means a read-back matched the ciphertext. **Downloaded and verified** means the authenticated package is in memory. **Imported locally** means the files were updated. Native acceptance requires opening the original chat, using earlier context and resuming after a restart. SkyAISync does not send prompts, silently create replacement chats or mark an import as a successful reply.

## Two-PC results

On 2026-12-27, the two machines used separate temporary folders with SSH and HTTPS forms of the same synthetic Git remote. The test harness called the 0.2.0 transfer, decryption and import code directly. A hosted a temporary HTTPS relay. Only the test client pinned its certificate. For this synthetic test only, a separate route on the in-memory service carried the transfer codes. In normal use keep the codes separate from storage.

- A uploaded 12 turns. B downloaded twice, continued to turn 13 and returned the chat. A received it twice and continued to turn 14. B then resumed the existing native session for turn 15. For both T3 and Codex, the three mock requests contained 25, 27 and 29 expected markers respectively, each exactly once. DSH used its bundled persistence module. The harness extended Antigravity to step 14 without a model reply.
- The original ID and each machine's distinct project marker were preserved. A rejected all four packages when given the wrong project code. Writes were isolated from real profiles. Production version checks passed on both PCs. The process guard blocked writes for running T3 and Codex clients.
- An interruption on the harness's transfer-code channel required a manual retry. Both PCs stayed powered on. The test did not cover signed-in desktop UI replies from live models.

## Identity and data

- The local Git query reads only the root's `origin`. Common SSH and HTTPS forms omit credentials and a trailing `.git`, preserving nonstandard ports and path case. The first 16 SHA-256 bytes of the normalized remote identify the project. A manual code works without Git. Project codes and local folders map one-to-one. Dashboard counts may include records ineligible for transfer.
- T3, Codex and DSH transfer completed visible exchanges, skipping tool logs, commands, permissions, system prompts and attachments. Antigravity uses selected trajectory fields, excluding the permissions column and raw summary. Binary payloads may contain sensitive text. The project tree and local backup files are never uploaded.
- Each transfer uses a random 32-byte key and [AES-GCM](https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.aesgcm) with the project code as authenticated data. The package contains a 12-byte nonce, a 16-byte tag and ciphertext. The object name uses the uppercase hexadecimal SHA-256 digest of the key. IDs, titles and messages are encrypted. Object size and timing remain visible.
- The HTTPS transport reads the object after PUT and rejects redirects. The [OSS SDK](https://github.com/aliyun/alibabacloud-oss-csharp-sdk-v2) uses OSS environment credentials or temporary credentials from an explicitly selected local Alibaba Cloud CLI OAuth login. Standard regional and internal endpoints are supported. Users control storage and keep their own transfer codes. Mock HTTP tests include a false success page. The four-client trial used a live LAN HTTPS relay.

## Offline import and recovery

1. Validate version, client, project, ID, state and common history. A duplicate or older package leaves files untouched. Text history compares roles and content. Trajectories compare IDs and steps. Divergence preserves the local copy and the remote package. Deletions do not propagate.
2. Block when client processes, busy files or [SQLite sidecars](https://sqlite.org/wal.html) are present. Fully quit the target client. If a crash left journals behind, reopen and cleanly close the original client. Never delete journals to force an import.
3. Back up existing affected files, verify hashes and edit separate copies. Read the results back, check SQLite integrity and recheck processes and file hashes before replacement. Recoverable errors trigger an attempt to revert completed replacements. A power loss can interrupt a multi-file change.
4. Undo applies only to the latest successful import in the open dialog. It rechecks locks and hashes to protect newer local changes. Closing the dialog leaves local backups on disk. Full indexes can contain other chats. Restrict access and clean up when recovery is no longer needed.

## Remaining acceptance tests

Repeat the turn 12 shutdown, turn 13 on B and turn 14 on A for each desktop client with an independent HTTPS relay and OSS. Require a single sidebar entry, correct context after restart and unchanged project files. Exercise concurrent edits, duplicates, wrong keys, quotas, disconnection and crash recovery. Further work includes incremental object transfers, device receipts, retention, S3-compatible storage and signed releases.
