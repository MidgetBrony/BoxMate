# BoxMate

BoxMate is a Windows and Linux/Steam Deck manager for BOXROOM mods and companion tools. The official [`MidgetBrony/BoxMate-Mods`](https://github.com/MidgetBrony/BoxMate-Mods) catalogue is built in, so generally available mods plus BR-QImport and Boxroom Studio appear on first launch without setup. Companion tools install separately in the current user's BoxMate data folder and do not require a BOXROOM folder. BoxMate checks their latest GitHub release on refresh, offers **Update** or **Repair** when needed, and provides an **Open** button after installation.

Each package has a **Release channel** choice, also available in **Settings**. Stable is the default. Beta accepts Stable and Beta releases; Alpha also accepts Alpha; Experimental accepts all published release channels. BoxMate chooses the newest compatible version allowed by that package's choice and falls back to Stable when no early release is available. Channels are saved per package in BoxMate's settings. The purple Experimental project warning is separate from the release channel: an experimental project can still publish a stable release.

Package publishers can offer early builds as GitHub prereleases with version tags such as `v2.0.0-beta.1`, `v2.0.0-alpha.1`, or `v2.0.0-experimental.1`. Other prerelease labels are treated as Experimental. Each release needs the assets and SHA-256 digest or checksum file required by its manifest. These choices select published releases; they do not build from Git branches.

Add `OWNER/REPOSITORY` or a repository link for anything outside the catalogue, choose the BOXROOM folder for mods, refresh, and install. BoxMate finds `manifest.json` at the repository root on `main` or `master`; required repositories are discovered and installed automatically. Existing raw manifest links remain supported for compatibility.

The main-window header has compact shortcuts for the selected game's `Mods` folder and `MelonLoader/Latest.log`, with tooltips explaining each action. The Mods folder is created when missing. The log shortcut becomes available after BOXROOM has launched through MelonLoader at least once. Folder selection and repository management live in **Settings**, leaving the main window focused on the package catalogue.

When a manifest requires MelonLoader and it is missing, BoxMate downloads the latest [official x64 archive from LavaGang](https://github.com/LavaGang/MelonLoader/releases/latest), verifies GitHub's SHA-256 digest, and installs it before the mod. This is also the correct archive for the Windows build of BOXROOM running through Wine/Proton. The MelonLoader header icon is muted when it is missing and highlighted when installed; click it to install or update MelonLoader. BOXROOM must be closed during this operation.

Every package card with a valid project repository includes a **README** button for documentation, controls, and setup notes. The header also links to the BOXROOM Modding Discord community.

If a BoxMate self-update fails or is interrupted, use **Copy update report** and paste it into the bug-report channel in BOXROOM Modding Discord. Nothing is posted automatically. The report contains updater stages and error codes, not account tokens, URLs, or folder paths. If BoxMate cannot reopen, find the latest `update-*.log` under `%LOCALAPPDATA%\BoxMate\Logs` on Windows or under the per-user local application-data directory (`BoxMate/Logs`) on Linux.

## Linux and Steam Deck

Download `BoxMate-linux-x64.tar.gz`, extract it, and run `BoxMate`. If necessary, make it executable first:

```bash
chmod +x BoxMate
./BoxMate
```

Choose BOXROOM's installation directory—the folder containing `BOXROOM.exe`. BoxMate installs MelonLoader and mods into that Windows game directory even though BoxMate itself runs natively on Linux.

MelonLoader's proxy DLL must be enabled in BOXROOM's Steam launch options. BoxMate displays a Linux setup card, copies the required value after installing MelonLoader, and writes `BoxMate-Linux-Setup.txt` beside `BOXROOM.exe`:

```text
WINEDLLOVERRIDES="version=n,b" %command%
```

Paste it into **Steam → BOXROOM → Properties → General → Launch Options**, then start BOXROOM once and allow MelonLoader's first-run setup to finish. BoxMate does not rewrite Steam's account configuration automatically.

## Optional GitHub sign-in

Anonymous use works without an account and is backed by BoxMate's persistent release cache. An OAuth-enabled build also offers **Sign in with GitHub**, raising GitHub release lookups from 60 per IP per hour to 5,000 per signed-in user per hour. The browser/device flow never asks users to paste a personal access token. Expiring access tokens are renewed automatically with their rotating refresh token. If GitHub revokes a credential and it cannot be renewed, BoxMate clears it, retries anonymously, and asks the user to sign in again instead of hiding the catalogue. On Windows the credential record is encrypted for the current user with DPAPI. On Linux it is stored in BoxMate's per-user data directory with user-only file permissions. **Sign out of GitHub** removes it.

Before distributing an OAuth-enabled build, register a GitHub OAuth App, enable its Device Flow setting, and publish with its public client ID:

```powershell
dotnet publish BoxMate.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:GitHubClientId=YOUR_PUBLIC_CLIENT_ID
```

The client ID is public application identity, not a secret. Never embed the OAuth client secret in BoxMate.

## Authoring a manifest

Copy `manifest.example.json` to the root of the mod repository and edit it. Users add the repository itself, for example:

```text
OWNER/REPOSITORY
```

`repository` must be the public GitHub repository. `release.asset` is the filename in its latest GitHub release and may use `*` or `?` wildcards. The pattern must match exactly one asset. Versions come from the latest release tag, so the manifest does not need updating for every release.

For future releases, prefer stable asset names such as `Boxroom-RadioStreams.zip`. They will allow BoxMate to progressively avoid API discovery through GitHub's `releases/latest/download` route.

Every download must have a SHA-256 value. BoxMate first uses the digest published by GitHub. If that release asset has no digest, publish a text asset such as `SHA256SUMS.txt` and set `release.checksumAsset`. Accepted checksum lines are:

```text
0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef  Boxroom-Plus.zip
```

Dependencies use raw manifest links:

```json
{
  "manifest": "https://raw.githubusercontent.com/OWNER/REQUIRED-MOD/main/manifest.json",
  "minimumVersion": "1.0.0",
  "required": true
}
```

## Release ZIP layout

ZIP paths are relative to the selected BOXROOM folder and must start with one of these folders:

```text
Mods/
Plugins/
UserLibs/
UserData/
```

Example:

```text
Boxroom-Plus.zip
├── Mods/BoxroomPlus.dll
└── UserData/BoxroomPlus/defaults.json
```

For a ZIP whose contents are already rooted at `Mods`, `Plugins`, `UserLibs`, or `UserData`, omit `release.destination`. Unity native playback packages may also target the narrowly scoped `BOXROOM_Data/Plugins/x86_64` runtime directory. Other `BOXROOM_Data` destinations remain rejected. If a ZIP contains a root-level DLL, set `release.destination` to `Mods` and BoxMate will prepend it to every ZIP entry. For a single non-ZIP release asset, use a full destination such as `Mods/MyMod.dll`.

BoxMate rejects absolute paths, traversal outside BOXROOM, unexpected root folders, invalid hashes, dependency cycles, duplicate package IDs, and unsupported release providers. Existing files are backed up, and a partially failed installation is rolled back.

Installed state is recorded in `UserData/BoxMate/installed.json`.

Installed mod cards include an **Uninstall** action. BoxMate removes only the files recorded for that package, preserves files shared with another installed package, and refuses to remove a dependency while another installed mod still requires it. MelonLoader is managed separately and is never removed as part of uninstalling a mod.

## Companion tool manifests

Set `type` to `tool` for a separately installed desktop program. Tool ZIPs are extracted into `%LOCALAPPDATA%/BoxMate/Tools/<id>` on Windows or the equivalent per-user local application-data directory on Linux. Their paths are never interpreted relative to BOXROOM. Provide platform-specific asset patterns and entry points when filenames differ:

```json
{
  "schemaVersion": 1,
  "type": "tool",
  "id": "my-boxroom-tool",
  "name": "My BOXROOM Tool",
  "author": "Author",
  "description": "A separately installed BOXROOM companion program.",
  "repository": "https://github.com/OWNER/REPOSITORY",
  "requirements": {},
  "dependencies": [],
  "release": {
    "provider": "github",
    "assetWindows": "MyTool-v*-win-x64.zip",
    "assetLinux": "MyTool-v*-linux-x64.zip",
    "entryPointWindows": "MyTool.exe",
    "entryPointLinux": "MyTool"
  }
}
```

BoxMate still requires GitHub's SHA-256 digest (or a declared checksum asset), stages files before replacement, rolls back a failed install, tracks each tool independently, and only removes files recorded for that tool. Close a running tool before updating or uninstalling it.

## BoxMate updates

BoxMate shows its current version in the native title bar and checks its latest GitHub release at startup. When a newer version is available, a download icon appears in the header's shortcut row with the target version in its tooltip. The updater downloads the correct complete Windows or Linux runtime archive, verifies its SHA-256 checksum, stages the replacement outside the application folder, restarts through the staged copy, and relaunches the updated installation.

## Collection manifests

A collection is a catalogue and has no downloadable release of its own. BoxMate expands each repository into a normal mod card and still resolves the mod's required dependencies:

```json
{
  "schemaVersion": 1,
  "type": "collection",
  "id": "my-mod-collection",
  "name": "My Mod Collection",
  "author": "Author",
  "description": "A curated set of BOXROOM mods.",
  "mods": [
    { "repository": "OWNER/FIRST-MOD", "recommended": true },
    { "repository": "OWNER/SECOND-MOD", "recommended": false }
  ],
  "deprecatedMods": [
    {
      "id": "old-mod-id",
      "name": "[Deprecated] Old Mod",
      "repository": "OWNER/OLD-MOD",
      "replacement": "OWNER/NEW-MOD",
      "reason": "The replacement now provides this feature."
    }
  ]
}
```

Deprecated mods are shown only when their ID remains in `installed.json`. Their cards are red, explain the replacement, and provide only **Uninstall**. They are never offered as new installations.

## Build

```powershell
dotnet restore
dotnet build BoxMate.csproj -c Release --no-restore
```

To make self-contained builds that do not require .NET to be installed:

```powershell
dotnet publish BoxMate.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
dotnet publish BoxMate.csproj -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true
```

### Experimental projects

Set `"experimental": true` in a mod or tool manifest, or on its entry in a collection's `mods` array. BoxMate displays a purple card, an EXPERIMENTAL badge, and a warning icon with: "May break or behave unexpectedly. Features can change between updates."

The flag defaults to false. A true flag from either the project manifest or a collection enables the warning, including when the project was already resolved as a dependency. Deprecated projects retain their red card and unsupported status.
