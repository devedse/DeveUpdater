# DeveUpdater

A self-hosted updater for big game builds (Unreal, but any folder works). You copy a complete build into a folder on
the server; players run a small downloader with the game's own name and icon, which downloads **only the parts of
the new build they do not already have**, puts the new files together, checks them, and starts the game.

```
 your build machine                     DeveUpdater server (Docker)                         a player's PC
 ──────────────────                     ───────────────────────────                         ─────────────
 copy the whole build  ──────────────►  data/incoming/game1/                                 "Unreal Game 1 Downloader.exe"
                                          │ nothing changed for 60 s?                          │ 1. ask: which build is current?
                                          ▼                                                    │ 2. get its file list (signed)
                                        copy + hash every 64 KiB block ─► data/apps/game1/     │ 3. look at the files it has
                                        sign the file list                (the live build)     │ 4. download only missing blocks
                                          │                                     ▲               │ 5. build, check, swap, Play
                                        dashboard · player page · downloaders   └──────────────┘
```

- **Nothing to configure per game.** The folder name is the game's name; the program to start is the only `.exe` at
  the top of the build; the icon comes from that `.exe`.
- **Only what changed is downloaded**, even when content moved: an asset inserted in the middle of a pak shifts
  everything after it, and the downloader still finds every shifted block on the player's disk.
  Measured: 1 MB inserted into the middle of a 20 MB pak → **1.1 MB downloaded**, 19.9 MB reused.
- **Players are never left with a broken game**: every block is checked, files are swapped in only when all of them
  are complete, and an interrupted install is finished at the next start.
- **Copying a new build never interrupts players**: they keep getting the current build until the new one is ready.
  A player who is half-way through a download when a new build goes live starts over without losing what they
  already downloaded.

## Quick start

1. Run the server (see [docker-compose.yml](docker-compose.yml)):

   ```yaml
   services:
     deveupdater:
       image: ghcr.io/devedse/deveupdater:latest
       ports: ["8080:8080"]
       volumes: ["./data:/data"]
       environment:
         PUBLIC_BASE_URL: "http://192.168.1.10:8080/"   # the address players use
         ADMIN_PASSWORD: "change-me"                    # protects the dashboard
   ```

2. Create a folder per game: `data/incoming/game1/` (letters, digits, `.`, `-`, `_`).
3. Copy the complete build into it (for Unreal: the contents of the packaged `Windows` folder), however you like:
   Explorer, `robocopy /MIR`, `rsync`, a build script.
4. One minute after the copy has finished, the build is live. The dashboard (`http://server:8080/`) shows it.
5. Give players the page `http://server:8080/get/game1`: the game's icon and a download button per system.

To publish a new build, copy it into `data/incoming/game1/` again. To go back to an older build, copy that one.

## Publishing, in detail

- **When.** Every few seconds the server lists `incoming/<game>/` (names, sizes, last write times). When something
  differs from the live build and **nothing has changed for `SETTLE_SECONDS`** (60), the copy is taken to be
  finished. A copy over the network keeps changing at least one file (it grows), so a quiet minute means done.
- **How.** The server copies the folder to `apps/<game>/builds/…` and hashes it in the same pass (on all cores). Your
  folder is only read. If anything in it changes during that copy (the copy had only stalled), the copy is thrown
  away and the server waits again. Players keep getting the current build until the new one is complete.
- **Deterministic.** The same files give the same file list and the same **build id**, on any machine. Copying the
  identical build again changes nothing for players.
- **What players get is exactly the folder.** Files you remove from the folder are removed from players' installs
  (but only files the downloader itself installed; see below).

### Optional per-game settings

Put these in `data/apps/<game>/` (next to what the server keeps there):

| File | What |
|---|---|
| `icon.ico` | The icon of the downloader, the player page and the dashboard. Default: the icon of the game's `.exe`. |
| `settings.json` | Overrides, all optional: |

```jsonc
{
  "displayName": "Unreal Game 1",                                  // default: the folder name
  "launch": "UnrealGame1/Binaries/Win64/UnrealGame1-Win64-Shipping.exe", // default: the only .exe at the top
  "arguments": "-log"
}
```

Changing `launch` or `arguments` takes effect immediately, without hashing the build again.

### Server settings (environment variables)

| Variable | Default | What |
|---|---|---|
| `DATA_DIR` | `/data` | Holds `incoming/`, `apps/` and `server/` (signing key, built downloaders). |
| `PUBLIC_BASE_URL` | the request's address | The address players use. It is built into every downloader. With it set, downloaders are built in the background right after each publish. |
| `SETTLE_SECONDS` | `60` | How long `incoming/<game>` must be unchanged before it is published. |
| `SCAN_INTERVAL_SECONDS` | `5` | How often `incoming/` is looked at. |
| `BLOCK_SIZE` | `64KiB` | Block size of new builds. Smaller finds smaller changes but makes a larger file list (~24 bytes per block: 3 MB for 8 GB). |
| `ADMIN_PASSWORD` / `ADMIN_PASSWORD_FILE` | none | Protects the dashboard (HTTP basic auth, any user name). Downloads stay public. |
| `DOWNLOADER_RIDS` | `win-x64,linux-x64` | The systems the server builds downloaders for. |
| `SIGNING_KEY_FILE` | `server/signing-key.pem` | The key that signs every build. Created on first start. **Back it up**: downloaders only trust builds signed with it. |

## What players get

The downloader (`Unreal Game 1 Downloader.exe`) is built by the server for each game, with the game's name, icon, the
server's address and the server's public key inside it. It is a single program (about 35 MB), no installation, no
administrator rights.

- **Install**: into `%LOCALAPPDATA%\Programs\<game>` by default (the player can choose another folder; if the game
  is already there, for example copied from a USB stick, it is used and only the difference is downloaded).
- **Update**: when the player opens it and a new build exists, the update starts by itself. The window shows the step
  (1 of 5), a bar, the amount, the speed and the time left. Cancel keeps what was downloaded.
- **Play**: starts the game and closes the downloader. Offline, the installed version can still be played.
- **Check all files**: reads every file and repairs what is damaged (normally files whose size and time did not
  change since they were installed are trusted without reading them, so the check is instant).
- **Never touches the player's own files**: only files of an earlier build that the downloader installed are ever
  deleted; saves, logs and mods in the game folder are left alone.
- **Updates itself** when the server has a newer downloader (a new server version or icon), with a staged hand-over:
  the old copy starts the new one and exits, the new one puts itself in place and restarts.

Screenshots of the downloader are made by the headless UI checks (`DeveUpdater.Client.Tests`, uploaded by CI).

## How the downloader saves bandwidth

Every file of a build is cut into blocks of 64 KiB. The file list has two hashes per block: a CRC-64 that can "roll"
one byte at a time, and the first 16 bytes of its BLAKE3.

1. **Unchanged files** (same size and time as right after the last install, and the same hash in the new build) are
   skipped without reading them.
2. **Moved or renamed files** are copied from where they are now (same hash).
3. **Changed files**: the old version of each changed file, the files that the new build no longer has, and any
   interrupted download are searched by sliding the CRC over every byte; a hit is confirmed with BLAKE3. A block is
   found wherever it is: shifted by an insert, or in another file.

   ```
   old Game.pak   [A][B][C][D][E]
   new Game.pak   [A][B][x][C][D][E][F]       x inserted, F appended
                   =  =  ↓  ←  ←  ←  ↓        = in place   ← found shifted   ↓ downloaded
   ```

4. **The rest is downloaded** with plain HTTP Range requests (each distinct block once), 8 at a time.

### Tips for Unreal builds

Compressed or encrypted `.pak` / IoStore containers can make every build look completely different, which defeats
any block matching. Package with patch padding (`-patchpaddingalign=1048576`), keep the encryption keys the same
between builds, and split content over several paks so that a change touches one of them. Measure with a real build:
the dashboard's session log shows for every update how much was downloaded and how much came from the player's disk.

## Safety

- **Signed builds.** The server signs every file list (ECDSA P-256) with its own key; each downloader has the public
  key built in and refuses a file list that is not signed with it, so it only ever installs builds from your server.
- **Checked blocks.** Every block is checked against its hash as it is written, whether it was downloaded or copied
  from the player's disk; a local block that no longer matches is downloaded instead.
- **Safe paths.** Paths in a file list cannot point outside the install folder.
- **All or nothing.** New files are built in `.deveupdater/staging` next to the game and renamed into place only when
  all of them are complete; a list of the moves is written first, so an interrupted install is completed at the next
  start. A file that is in use (the game is running) stops the install before anything changes.
- **Nothing personal is sent.** Session reports contain only numbers about the update (sizes, blocks, durations).

## Server API

| Request | |
|---|---|
| `GET /api/apps` · `GET /api/apps/{app}` | The apps; one app: current build id, size, file count, what the server is doing. |
| `GET /api/apps/{app}/builds/{build}/index` · `…/index.sig` | The file list with block hashes, and its signature. |
| `GET /api/apps/{app}/builds/{build}/files/{path}` | A file of the build, with `Range` support. Cacheable forever; `410 Gone` once the build is no longer current. |
| `POST /api/apps/{app}/sessions/{id}` | A downloader's progress report. |
| `GET /api/apps/{app}/downloader/{rid}/info` · `GET /download/{app}/{rid}` | The newest downloader (signed size and SHA-256) and the downloader itself. |
| `GET /get/{app}` · `GET /icon/{app}` | The player page and the game's icon. |
| `GET /` · `GET /api/dashboard` · `GET /api/dashboard/{app}/sessions.csv` | The dashboard, its data, and the session log as CSV. |
| `GET /api/key` | The server's public key (base64), for the CLI. |

## Command line

```bash
deveupdater check  --server http://server:8080 --app game1 --dir ./game1     # exit code 3: an update is available
deveupdater update --server http://server:8080 --app game1 --dir ./game1 [--check-all-files]
deveupdater play   --dir ./game1
```

Without `--key`, the CLI asks the server for its key (fine on your own network; the branded downloader has it built in).

## Building and testing

The shared hashing and block search come from [DeveParTools](https://github.com/devedse/DeveParTools) as a git
submodule: clone with `--recurse-submodules` (or run `git submodule update --init`).

```bash
dotnet build DeveUpdater.slnx
dotnet test --project DeveUpdater.Core.Tests      # index, publishing, the update engine end to end
dotnet test --project DeveUpdater.Server.Tests    # the real server in memory, with the engine against it
dotnet run --project DeveUpdater.Client.Tests -- artifacts/ui-tests   # headless downloader checks + screenshots

# The server locally (builds downloaders with your SDK):
DATA_DIR=./data DOWNLOADER_PROJECT=$PWD/DeveUpdater.Client/DeveUpdater.Client.csproj dotnet run --project DeveUpdater.Server
# A development downloader against it:
dotnet run --project DeveUpdater.Client -- --server http://localhost:5000 --app game1
```

| Project | What |
|---|---|
| `DeveUpdater.Core` | Build index format, signing, publishing (watching, copy + hash), and the client engine (plan, download, build, install). |
| `DeveUpdater.Server` | ASP.NET Core: watcher, API, dashboard, downloader builds. |
| `DeveUpdater.Client` | The downloader (Avalonia). |
| `DeveUpdater.Cli` | `deveupdater` on the command line. |

## Not included (yet)

- **Code signing** of the downloaders: Windows SmartScreen warns about an unsigned program the first time
  ("More info → Run anyway"). Signing needs a certificate.
- **macOS** downloaders and app bundles.
- **Serving builds from a CDN or plain static hosting**: the URLs are already immutable and use only Range
  requests, so this is mostly a matter of exporting a build.
- **Multiple branches per game** (stable / playtest): one build per game folder for now; use two folders.
