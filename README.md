<p align="center"><img src="Assets/icon.png" width="128" alt="DeveUpdater"></p>

# DeveUpdater

A self-hosted updater for big game builds. Copy a complete build into a folder on the server; players run Dampf, one
app with every game of the server, which downloads **only the parts they don't have yet**, checks everything, and
starts the game. Only players with the Dampf password see the games.

- **No setup per game**: the folder name is the game, the `.exe` at the top of the build is what starts, its icon is
  the game's icon in Dampf.
- **Small updates**: changed parts of files are found even when content moved or shifted (1 MB inserted into a 20 MB
  pak → 1.1 MB downloaded).
- **Safe**: every build is signed and every block checked; files are swapped in only when all of them are complete;
  the player's own files (saves, mods) are never touched.
- **A dashboard**: every game, who is updating right now, and a log of every update (with the player's IP address, and the address of the proxy it came through).

## Run it

```yaml
# docker-compose.yml
services:
  deveupdater:
    image: ghcr.io/devedse/deveupdater:latest
    container_name: deveupdater
    restart: unless-stopped
    ports:
      - "8080:8080"
    volumes:
      - ./data:/data                                   # incoming/ (your builds), apps/ and server/ (the server's)
    environment:
      PUBLIC_BASE_URL: "http://192.168.1.10:8080/"     # the address players use (built into Dampf)
      ADMIN_PASSWORD: "change-me"                      # only yours: the dashboard (hiding and showing games)
      UPLOADER_PASSWORD: "change-me-too"               # for whoever uploads builds (deveupdater upload)
      DAMPF_PASSWORD: "choo-choo"                      # players enter this once in Dampf; without it no game shows
      SETTLE_SECONDS: "60"                             # publish once nothing changed for this long
```

```bash
docker compose up -d
```

## Use it

1. Create a folder per game: `data/incoming/mygame/`. The server adds a folder per system in it: `win-x64`,
   `win-arm64`, `linux-x64` and `linux-arm64`.
2. Copy the complete build into the folder of its system, e.g. `data/incoming/mygame/win-x64/` (for Unreal: the
   contents of the packaged `Windows` folder). Any copy works: Explorer, `robocopy /MIR`, `rsync`.
3. A minute after the copy has finished, the build is live. See it at `http://server:8080/`.
4. Send players to `http://server:8080/dampf` to download Dampf, and give them the Dampf password.

A new build: copy it into the same folder again (or upload it, below). Players get only what changed, and Dampf shows
the new build at once: the server tells it the moment something changes.

To remove a game, delete `data/apps/mygame/` (and `data/incoming/mygame/`, if it is there); it disappears from the
dashboard within seconds. Deleting only the incoming folder keeps the game: the server has its own copy of the build.
To remove one system's build, delete `data/apps/mygame/<system>/` and empty `data/incoming/mygame/<system>/`.

Coming from a version before 1.0.19, which had a "default" build without a system? The server moves the data over by
itself when it starts: the default build becomes the build of the system its program is for (usually `win-x64`),
`incoming/mygame/` moves to `incoming/mygame/win-x64/`, and `incoming/mygame@linux-x64/` to
`incoming/mygame/linux-x64/`. The builds keep their ids, so players stay up to date.

## Dampf: every game in one app

Send players to `http://server:8080/dampf` and give them the Dampf password (`DAMPF_PASSWORD`). Dampf is one program
for Windows and Linux (x64 and ARM): it puts every game of the server into a folder next to itself, keeps them up to
date and starts them. They enter the password once (the steam train toots and leaves), and Dampf keeps a ticket
instead of the password. Dampf updates itself: it comes with the server's image, built for every system, and a new
server version is a new Dampf. The server puts its own address and key at the end of the file when it is downloaded
(nothing is compiled on the server, so its image needs no .NET SDK).

**The games are only for Dampf.** Without the Dampf password (or the admin's) the server shows nothing about a game:
not its builds, files, icon or details, not even whether it exists; the uploader's page names no games either. Only
Dampf itself is public: its page, its icon and its downloads. The Dampf password is not the admin password: whoever
has it can see and download the games, nothing more. Changing it signs every Dampf out (it asks for the new one).
Without `DAMPF_PASSWORD` nobody can sign in, so no game can be seen. No game can be called `dampf`.

### Three passwords

- `ADMIN_PASSWORD`: only yours. The dashboard (the web UI) and everything in it, such as hiding games and showing
  them again. It works for uploads too.
- `UPLOADER_PASSWORD`: for whoever uploads builds (`deveupdater upload`): uploads, and a game's name, program, icon,
  sound and ignore list. Not the dashboard. Without it, uploads take the admin password (without either they are off).
- `DAMPF_PASSWORD`: the players', in Dampf.

Give them three different passwords; the dashboard warns when two are the same.

### Hidden games

A game can be hidden from players: **Hide from players** on its card in the dashboard, or `deveupdater upload --hidden
yes` (set before the upload starts, so a new game is never seen), or `"hidden": true` in its `settings.json`. It leaves
the list in every Dampf at once. Showing it again is the admin's: **Show to players** in the dashboard, or
`--hidden no` with the admin password (the uploader password cannot).

Hidden is about what Dampf's list shows, not about who may have the game: Dampf has a hidden mode, which shows the
hidden games too, marked, in a look of its own. It stays on (also when Dampf starts again) until it is switched back;
the dashboard says how to switch it.

Before Dampf, every game had a downloader of its own (from `http://server:8080/get/mygame`). Those are retired: that
page now leads to Dampf's, and an installed one that looks for its update gets Dampf and turns into it (same file
name, same place), so the player only needs the Dampf password. `deveupdater check` and `update` need it too
(`--dampf-password`, or `DEVEUPDATER_DAMPF_PASSWORD`).

Games go into the `Games` folder next to Dampf, each in its own folder named after the game (installs made with a
game's own downloader are not looked at). All of Dampf's settings are in `dampf-settings.json` next to it (its other
data in `.dampf` beside it), so the folder can be copied or moved as a whole; set `gamesFolder` there to put the games
elsewhere and start Dampf again. A folder below Dampf's is written relative to it (`Games`, `My/Games`); one elsewhere
(another disk) stays a full path. No other full paths are kept. Nothing is kept in the registry except
"start with Windows". When Dampf's folder cannot be written (Program Files), the settings are in
`%LOCALAPPDATA%\Dampf` (`~/.local/share/Dampf`). One game updates at a
time, the others wait in line. Every start begins at the station: the train toots and leaves (started with the
system, Dampf skips it). In its settings, keeping Dampf in the system tray, starting it when the player logs in and
updating games by themselves are off until the player turns them on; Dampf updating itself when it starts is on (off:
it only says there is a new version). Sound effects and the smoke are on; the sound button in the header turns the
sound off, after one last sad toot.

Dampf is quiet while it works: the only sound of an update is one toot when the game is installed or updated (by the
player or by itself), then the game's own sound if it has one (`--sound` when uploading), besides a clack when a button
is pressed.

A game that is running (any program from its folder, however it was started; on Linux also a Windows build through
Proton or Wine) says "Running" and is not updated meanwhile, by the player or by itself: its files are in use. An update
that waited for it starts as soon as the game is closed.

A game installed or updated while the player was not looking stands out in the list ("Updated today at 16:37", in
brass) until they look at it, and the status bar (and the tray icon's tip) says which game it was. The Log page lists
every install and update, newest first: by whom (the player, or Dampf by itself), which build, how much was downloaded
and how much came from the player's own files, how long it took, and updates that failed or were stopped, with why. It
is kept in `.dampf/log.json`. The steam is for the start: at the station, as the
train leaves and a few moments after; then the window stays clear, except for the little train in the status bar,
which puffs (silently) while it works.

The status bar shows an update as building the line to the new version, by a convoy in which nobody passes the one in
front: a ground crew lays the bed while Dampf looks at the files the player has (quickly when there are none), a track
gang lays the rails while the new parts are downloaded and built from the player's own files (as far as both together),
and the train waits at the start behind a red signal. Once the line is finished the signal clears, the train runs over
it while the new files are put in place, and steams off to the right; the next one rolls in. Each crew works faster
when its step goes fast, and steps off the line once it is done. The text beside it names the step its percentage is
of ("Downloading, 46%"). The Settings page shows only the settings: the list of games comes back with the Library.

Only one Dampf runs at a time: starting it again brings the running one up (out of the tray). While it runs, it keeps
one request open to the server, which the server answers the moment something Dampf shows changes (a new build, an
upload getting further, a new game, a new name or icon): Dampf then asks about that game at once. It also looks every
minute (for itself too, and with an older server that has no news); it updates itself right away while minimised or in
the tray, and otherwise offers the update with a button (never while a game downloads).

## Upload a build (instead of copying)

From your build machine, with `deveupdater`: one program, for Windows and Linux (x64 and ARM). The page
`http://server:8080/uploader` explains how to use it and has the downloads (the right one for your PC first), with
the commands for your server filled in and the password shown as `******`: give that link to whoever uploads builds.
The dashboard has the downloads too. On Linux:

```bash
curl -fLo deveupdater http://server:8080/uploader/linux-$(uname -m) && chmod +x deveupdater
```

or from the [latest release](https://github.com/devedse/DeveUpdater/releases/latest). The server hands out the version
it is itself. Then:

```bash
deveupdater upload --server https://updates.example.com --app mygame --dir path/to/build --password <UPLOADER_PASSWORD>
```

Without `--dir` it uploads the current folder. `deveupdater` itself and any `.deveupdater` folder are left out, so it
can live in the build folder. It sees from the game's program which system the build is for (`Game.exe` for Windows
x64 or ARM64, `Game.x86_64` for Linux, …); `--platform win-arm64` overrides that. Without a password on the command
line it asks for it (or set `DEVEUPDATER_PASSWORD`).

- **Only what the server doesn't have is sent.** The server looks for every block of your build in the build it
  already has, even in files that moved or got content inserted. Files that compress well (the `.exe`, DLLs) are sent
  compressed.
- **The new build is exactly your folder**: files you deleted are gone from it.
- **While it uploads, Dampf waits** for the new build instead of fetching the old one. Downloads that are already
  running carry on, and players can keep playing.
- **Stopped half-way?** Run it again: what already arrived is kept.
- **The game's program, icon and name** come with the upload: `--launch "Binaries/Win64/MyGame.exe"` (the program
  that starts the game, as a path in the build; kept for that system's build), `--icon icon.png` (a square `.png`,
  256×256, or an `.ico`), `--name "My Game"` (the name players see) and `--sound jingle.wav` (the game's own sound,
  which Dampf plays right after its toot when the game is installed or updated: a `.wav` of at most 15 seconds;
  `--sound none` removes it). They are kept, so later uploads don't need them. Without `--launch`, the one program at the top of the build is taken (crash handlers, installers of what the
  game needs and Godot's `.console.exe` don't count; a build that is all in one folder is looked into). When it can't
  tell, the upload stops before sending anything and lists the programs it found. Without `--icon`, the icon of the
  game's program. They are saved in the game's `settings.json`, `icon.ico` and `sound.wav` on the server (below),
  which can also be put there by hand.

It needs `UPLOADER_PASSWORD` (or `ADMIN_PASSWORD`) on the server; without either, uploads are switched off. A reverse proxy in front must allow
request bodies of 16 MB (nginx: `client_max_body_size`).

## A build per system

**Upload a build for every system: strongly advised.** Then every player gets one made for their PC, instead of one
that only runs with help (slower, and not always working).

Every build is the build of one system: Windows x64, Windows ARM64, Linux x64 or Linux ARM64 (`win-x64`, `win-arm64`,
`linux-x64`, `linux-arm64`). Upload each one (deveupdater sees which it is), or copy it into
`incoming/mygame/<system>/`.

- Every PC gets the build for its system. Windows ARM64 PCs also run the `win-x64` build, so they get that one while
  there is no ARM build. Without a build for its system, Dampf says so and offers one that can run with some
  help: on Linux the Windows build (started with Proton or Wine), on Linux ARM64 the Linux x64 one (FEX, Box64). It
  remembers the answer, and switches to the PC's own build by itself once there is one.
- What the builds share (usually most of a game's data) is sent and stored once. An upload doesn't send a file that
  any of the game's builds already has, and on the server, files that are the same in several builds are hard links
  to one copy. That stays true after updates: when x64 and ARM get the same new data, the second upload sends none of
  it. Builds copied into `incoming/` are linked the same way when they are published.
- The dashboard shows every build of a game in one card, with a total row: what the builds take **on disk** (shared
  files counted once) and what storing them once **saves**.
- Dampf is built for every system, and an x64 Dampf on an ARM PC updates itself to the ARM one.
- Another program or arguments for one system: `"platforms": { "linux-x64": { "launch": "Game.x86_64" } }` in
  `settings.json`.

## Ignoring files (.dupignore)

Files the game writes when you run it from the package folder (logs, settings, crash reports in `Saved/`) don't
belong in the build. List them per game in a `.dupignore` at the top of the build folder (deveupdater sends it with the
upload; it is not part of the build), with `--ignore-file`, with **Ignore list…** in the dashboard, or in
`data/apps/<game>/.dupignore`:

```gitignore
# Written by the game when it runs from the package folder:
Saved/
*.log
```

Written like a `.gitignore`: `*` matches within a folder, `**` across folders, a trailing `/` means a folder, a leading
`/` counts from the top of the build, `!` makes an exception; upper and lower case don't matter.

- Ignored files are left out of every build, uploaded or copied into `incoming/` (a log the game writes there does
  not trigger a publish).
- Saving the list applies it to the current build right away.
- On players' PCs ignored files are never deleted or repaired: they belong to the game. A file that an older build
  still contained (say `GameUserSettings.ini`) stays as the player has it.

## Dry runs and checks

```bash
deveupdater upload --dry-run --server … --app mygame --dir build   # what an upload would send, per file; uploads nothing
deveupdater update --dry-run --server … --app mygame --dir game    # what an update would download, per file; changes nothing (needs --dampf-password)
deveupdater verify --dir game                                      # checks every installed file; repairs nothing, no server needed
```

```
  changed       40.8 MB   send   917.5 KB      reuse    39.9 MB  Lowbeam/Content/Paks/Lowbeam-Windows.ucas
  new            250 KB   send     250 KB                        Lowbeam/Content/Paks/pakchunk1-Windows.pak
  deleted       4 bytes                                          Lowbeam/old.txt
  unchanged: 3 files, 3.6 MB (--all lists them)
```

`verify` also points out files that were not installed by an update, and warns about stray `.pak`/`.ucas`/`.utoc` files
(Unreal loads every one it finds). All three exit with code 3 when something would change or is wrong, 0 otherwise.

## Options

Environment variables (all optional):

| Variable | Default | |
|---|---|---|
| `PUBLIC_BASE_URL` | the request's address | Address players use; it goes into Dampf when it is downloaded. |
| `ADMIN_PASSWORD` / `ADMIN_PASSWORD_FILE` | none | Only yours: the dashboard (the web UI), hiding games and showing them again; uploads too. |
| `UPLOADER_PASSWORD` / `UPLOADER_PASSWORD_FILE` | none | For whoever uploads builds; not the dashboard, and it can hide a game but not show it again. |
| `DAMPF_PASSWORD` / `DAMPF_PASSWORD_FILE` | none | Password players enter once in Dampf to see the games; without it no game can be seen. |
| `SETTLE_SECONDS` | `60` | How long `incoming/<game>/<system>` must be unchanged before it is published. |
| `BLOCK_SIZE` | `64KiB` | Smaller finds smaller changes, but makes a bigger file list. |

Per game, in `data/apps/<game>/` (also optional):

- `icon.ico`: another icon than the one of the game's `.exe`.
- `settings.json`: `{ "displayName": "My Game", "launch": "Game/Binaries/Win64/Game.exe", "arguments": "-log" }`;
  `"hidden": true` hides the game from players (see Hidden games).

Back up `data/server/signing-key.pem`: Dampf only accepts builds signed with it.

## Tips for Unreal

Package with patch padding (`-patchpaddingalign=1048576`) and keep the pak encryption keys the same between builds;
otherwise every build looks completely different and players download everything. The dashboard shows, per update,
how much was downloaded and how much came from the player's own files.

## Development

```bash
git clone https://github.com/devedse/DeveUpdater.git
dotnet test --project DeveUpdater.Core.Tests
dotnet test --project DeveUpdater.Server.Tests
dotnet run --project DeveUpdater.Client.Tests -- artifacts/ui-tests     # headless downloader checks + screenshots
```

A server run from source has no Dampf to hand out; the Docker image builds it (see the `dampf` stage of the
Dockerfile). For one of your own: publish `DeveUpdater.Client` for a system the same way, name it
`<folder>/linux-x64/Dampf` (or `win-x64/Dampf.exe`), and start the server with `DAMPF_DIR=<folder>`. Or run Dampf
from source against it: `dotnet run --project DeveUpdater.Client -- --server http://localhost:8080/ --app dampf`.

Projects: `DeveUpdater.Core` (file list, signing, publishing, uploads, update engine), `DeveUpdater.Server`
(ASP.NET Core), `DeveUpdater.Client` (Dampf, Avalonia), `DeveUpdater.Cli` (`deveupdater check|update|play|upload`). Hashing (BLAKE3,
CRC-64) and the block search started out in [DeveParTools](https://github.com/devedse/DeveParTools) and now live in
`DeveUpdater.Core`. The BLAKE3 test vectors are the official ones from [BLAKE3](https://github.com/BLAKE3-team/BLAKE3)
(CC0-1.0).
