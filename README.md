# DiskMaster

Analyze disk and cloud storage, review cleanup candidates, and prepare file reorganization plans on Windows.

**Version 0.2.0** is the first public release. DiskMaster is under active development and has not reached 1.0.

[Download for Windows x64](https://github.com/Flodirka/DiskMaster/releases/tag/v0.2.0) · [Русский](README.ru.md) · [MIT license](LICENSE)

## What it does

- Browse an indexed file catalog. Search a folder, a drive, or all indexed sources.
- Compare logical file size with allocated disk space. Partial scans and unavailable paths remain visible.
- View storage by category. Recognized games, applications, engines, agent tools, and model packages form grouped objects.
- Find local duplicates and compare the selected copies again before confirmed recycling.
- Index cloud metadata through the bundled rclone. Cloud files stay attached to their original connection.
- Combine related folders and files in virtual projects without moving them.
- Ask an agent to analyze the catalog and save a cleanup or reorganization draft. Review and activate selected steps before confirming file operations.

Game classification uses launcher manifests, Windows installation records, and recognized file layouts. It does not require a particular account name or drive letter. Recognition does not prove that a game is complete or playable. Partial download evidence and unverified integrity are shown separately.

## Run

1. Install the [.NET 9 Desktop Runtime for Windows x64](https://dotnet.microsoft.com/en-us/download/dotnet/9.0) and [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/en-us/microsoft-edge/webview2/).
2. Download `DiskMaster-0.2.0-win-x64.zip` from the release page and extract the entire archive.
3. Open `DiskMaster.exe`. Keep its DLLs, `ui`, `rclone`, and `skills` folders beside it.
4. Click **Scan**, select local or cloud sources, and start the scan. Use **Refresh** to reconcile indexed sources.

The package targets Windows x64, with Windows 10 build 19041 or later. It uses the installed .NET Desktop Runtime; the runtime is not bundled.

## Agent plans

Use an installed Codex or Claude Code CLI, or configure an OpenAI-compatible API in Settings. API access and the native agent tools are optional.

1. Open **Health** and request a cleanup or reorganization plan. This fills the chat composer.
2. Select a model, edit the request, and click **Send**.
3. Open **Plan**. Review the source coverage, evidence, exact paths, and proposed actions.
4. Select steps and activate them. Activation does not change files. Moves and recycling require a separate confirmation.
5. Follow a manual step's procedure in the named application, then mark it complete. **Refresh** also updates the current plan's file evidence.

All agent modes use [the DiskMaster planning skill](skills/diskmaster-plan/SKILL.md). It requires full-source aggregates and evidence for proposed operations. An analysis can contain no file operations when the evidence does not support them.

## Data and limits

The index, report history, chat history, and connection settings are stored under `%LOCALAPPDATA%\DiskMaster`. They are not included in the download or source repository. When you use an external agent or API, that service receives the submitted conversation and catalog results returned to it.

Scans read metadata and skip reparse points. Locked or inaccessible paths, cloud placeholders, and interrupted scans can leave a partial index. Hard links can be counted more than once. A scan is not a filesystem snapshot.

Local changes are reconciled through filesystem notifications and metadata checks. Large indexes can take time to refresh. USN journal replay and provider change cursors are not implemented; see [index refresh details](docs/index-refresh.md).

Ordinary cleanup excludes protected system paths and managed installations. Cross-drive moves require NTFS and verify the destination copy before removing the source. Recycled files still occupy space until the Recycle Bin is emptied. A file's modification date alone does not establish that it is unused.

## Build and verify

Install .NET SDK 9, Node.js with npm, and Git. In PowerShell, run:

```powershell
git clone https://github.com/Flodirka/DiskMaster.git
cd DiskMaster
.\build.ps1
```

The script installs the pinned UI dependencies, builds the interface, runs the .NET regression suite, and publishes to `publish`. It archives an existing package under `artifacts\archive` and verifies every archived file with SHA-256 before removing the previous folder. Close a running copy before replacing its package.

For the regression suite alone, after building the interface:

```powershell
dotnet run --project tests/Tests.csproj -c Release
```

The native UI smoke scripts in `tests` need an interactive Windows desktop. They are separate from the default build.

## License

Original DiskMaster code is licensed under MIT. Bundled components retain their own licenses. See [third-party notices](THIRD_PARTY_NOTICES.md).
