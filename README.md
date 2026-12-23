<p align="center">
  <img src="images/banner.svg" alt="PS2 ISO Manager" width="720"/>
</p>

<p align="center">
  <strong>A modern replacement for USBUtil — split PS2 ISOs for OPL/USBExtreme with style.</strong>
</p>

<p align="center">
  <a href="#features">Features</a> &bull;
  <a href="#screenshot">Screenshot</a> &bull;
  <a href="#installation">Installation</a> &bull;
  <a href="#usage">Usage</a> &bull;
  <a href="#how-it-works">How It Works</a> &bull;
  <a href="#building">Building</a> &bull;
  <a href="#license">License</a>
</p>

---

## What is this?

**PS2 ISO Manager** is a Windows desktop app that does what USBUtil does — but with a clean, modern UI inspired by [Open PS2 Loader (OPL)](https://github.com/ps2homebrew/Open-PS2-Loader). It splits PS2 ISO files into the USBExtreme/OPL format so you can load games from USB on a real PS2.

No more hunting for ancient, sketchy USBUtil downloads. This is open-source, built with .NET 8, and just works.

## Screenshots

<p align="center">
  <img src="images/main-window.png" alt="Main window with a game selected" width="900"/>
</p>

| Add Games queue | Verify Library |
|:---:|:---:|
| <img src="images/import-queue.png" alt="Add Games queue" width="440"/> | <img src="images/verify-library.png" alt="Verify Library" width="440"/> |

| Light theme | Progress with speed and time left |
|:---:|:---:|
| <img src="images/main-window-light.png" alt="Light theme" width="440"/> | <img src="images/progress.png" alt="Copy progress" width="440"/> |

## Features

**Adding games**
- **One import queue** — pick or drop any number of ISOs, check ID, name, format and media for all of them in one list, then add everything in a single run
- **ISO or UL, chosen for you** — ISOs go to `DVD/` or `CD/` as they are; games too large for FAT32 are split into 1 GiB UL parts. Force either format per game or for everything
- **exFAT aware** — on exFAT drives (OPL 1.2.0 beta or newer) large games stay a single ISO
- **Game ID from the disc** — read from `SYSTEM.CNF`, including modded discs that boot a non-standard executable
- **Game names from the ID** — titles are filled in from a 13,000-game list, downloaded once and cached
- **CD/DVD detection** from the disc structure, with a one-click override
- **Progress you can read** — speed, time left, elapsed, per-game and overall progress
- **Verification** — every game can be read back from the drive and compared with the original (SHA-256), which catches faulty drives and cables before you find out on the console

**Managing the library**
- **Search and sort** by name, ID, size, format or media
- **Convert between UL and ISO** on the drive; the original is only removed once the new copy is written and verified
- **Verify Library** — finds missing or damaged parts, files that no longer match their `ul.cfg` entry, unlisted leftovers, a damaged `ul.cfg` and artwork OPL cannot show, and repairs what you tick
- **Check Game Data** — a SHA-256 checksum is saved for every game when it is added. Reading the drive back against it later finds data that has gone bad since, down to a single bit
- **Rename, delete, switch CD/DVD, open file location** from the detail panel or the right-click menu
- **Full OPL artwork** — cover, back cover, disc, spine, logo, background and screenshots, saved as PNG under the names OPL expects
- **Real sizes and free space** in the list and status bar

**The rest**
- **4 selectable themes** — OPL Dark, Midnight, Light, and Cosmic — switch at runtime, persisted across sessions
- **Stays responsive** — the drive is read in the background, so large libraries on slow USB sticks do not freeze the window
- **No external dependencies** — pure .NET 8 WPF, no NuGet packages needed

## Installation

### Option 1: Download Release
Download the latest `PS2IsoManager.exe` from the [Releases](../../releases) page and run it. It is a single file with everything it needs inside; nothing has to be installed.

**If the app does not open:** it now shows a message instead of failing silently, and saves the details to `%LocalAppData%\PS2IsoManager\crash.log`. Please attach that file when you [open an issue](../../issues).

### Option 2: Build from Source
```bash
git clone https://github.com/imadali120/PS2IsoManager.git
cd PS2IsoManager
dotnet run --project PS2IsoManager
```

## Usage

1. **Select Folder** — point to the root of your USB drive (the folder that holds `DVD`, `CD`, `ART` and `ul.cfg`)
2. **Add Games** — pick one or more PS2 `.iso` files, or drop them on the window. The queue shows, for each game:
   - the **Game ID** read from the disc (editable)
   - the **name** OPL will show, looked up from the ID when possible (editable)
   - the **format** (ISO or UL) and **media** (CD or DVD) — click to change
   - anything that would stop the game from working, before a single byte is copied
3. Press **Add** — all games are copied in one run, with speed and time left. Cancel removes only what the run created
4. **Artwork** — downloads cover, disc, background and screenshots for the selected game; **Tools → Download All Missing Artwork** does it for the whole library
5. **Plug the USB into your PS2** — boot OPL, your games show up

### Format

| Setting | What happens |
|---------|--------------|
| **Auto** (default) | One ISO in `DVD/` or `CD/` when the file fits on the drive, otherwise UL parts |
| **ISO** | Always one ISO. Games over 4 GiB need an exFAT drive |
| **UL** | Always 1 GiB parts listed in `ul.cfg`, like USBUtil |

### Verify Library

**Tools → Verify Library** compares `ul.cfg` with the files on the drive and lists what it finds. Game parts that were split somewhere else and copied to the drive by hand are recognised too, and can be added to `ul.cfg` from here so OPL shows them. Nothing is changed until you choose **Repair**; repairs that delete files are never ticked for you, and `ul.cfg` is backed up to `ul.cfg.bak` before it is rewritten.

### Check Game Data

Flash drives can lose data over time, and FAT32 has no protection against it. When a game is added, its SHA-256 checksum is saved in `PS2IsoManager.checksums.json` in the root of the drive, a small file OPL ignores.

**Tools → Check Game Data** reads every game in full and compares it with its checksum; **More → Check Game Data** does the same for the selected game. A game that no longer matches is reported as damaged and has to be deleted and added again from your original ISO. Games that were put on the drive without this app get their checksum on the first check, so damage is found from then on.

The checksum is that of the game's ISO data, so it stays valid when a game is renamed or converted between UL and ISO. Converting a game that no longer matches is refused.

Checksums are optional: untick **Tools → Save checksums for Check Game Data** and the app saves and compares none, and leaves any that are already on the drive alone.

No software can guarantee a drive never corrupts a game. What this gives you is certainty that the copy was correct when it was written, and a way to find out later if it no longer is. Always eject the drive in Windows before unplugging it.

## How It Works

### USBExtreme / OPL Format

OPL loads games from USB using a specific format:

| Component | Description |
|-----------|-------------|
| `ul.cfg` | Binary file with 64-byte records for each game |
| `ul.{CRC32}.{GAME_ID}.XX` | Split chunk files (1 GiB each) |
| `DVD/{GAME_ID}.{Name}.iso`, `CD/...` | Games stored as one ISO (or plain `{Name}.iso`) |
| `ART/{GAME_ID}_COV.png` | Artwork (optional): `_COV`, `_COV2`, `_ICO`, `_LAB`, `_LGO`, `_BG`, `_SCR`, `_SCR2`. PNG only in current OPL |

### ul.cfg Record Layout (64 bytes)

| Offset | Size | Field |
|--------|------|-------|
| `0x00` | 32 | Display name (ASCII, null-padded) |
| `0x20` | 15 | `ul.` + Game ID (null-padded) |
| `0x2F` | 1 | Number of chunk files |
| `0x30` | 1 | Media type (`0x12` = CD, `0x14` = DVD) |
| `0x35` | 1 | `0x08` (USBExtreme magic byte) |

### OPL CRC32

OPL uses a **non-standard CRC32** for naming chunk files. The key differences from standard CRC32:

- Polynomial: `0x04C11DB7`
- **Inverted branching**: XOR when MSB is *not* set (opposite of normal)
- Table indexed with `table[255 - i]` instead of `table[i]`
- Processes `strlen(name) + 1` bytes from a 32-byte null-padded buffer

This must match exactly or OPL won't find your games.

### ISO9660 Game ID Extraction

The app reads the ISO's Primary Volume Descriptor (sector 16), navigates the root directory to find `SYSTEM.CNF`, and parses the `BOOT2` line to extract the game ID:

```
BOOT2 = cdrom0:\SLUS_202.65;1
                 ^^^^^^^^^^^
                 Game ID extracted
```

Modded and homebrew discs often boot something else, e.g. `BOOT2 = cdrom0:\MYHACK.ELF;1`. In that case the boot file name itself (`MYHACK.ELF`) is used as the ID, which is what OPL needs to start the game. If no ID can be read at all you can type one in, or — for a direct ISO copy — leave it empty and let OPL read it from the disc.

## Project Structure

```
PS2IsoManager/
├── Models/
│   ├── GameEntry.cs              # Game record model
│   ├── MediaType.cs              # CD (0x12) / DVD (0x14) enum
│   └── TransferProgress.cs       # Phase + bytes reported by a transfer
├── Services/
│   ├── OplCrc32.cs               # OPL's non-standard CRC32
│   ├── UlCfgService.cs           # ul.cfg binary read/write (raw records, atomic saves)
│   ├── IsoSplitterService.cs     # Split, copy and join with progress and read-back verification
│   ├── Iso9660Reader.cs          # ISO9660 → SYSTEM.CNF → Game ID, CD/DVD detection
│   ├── LibraryScanner.cs         # Reads everything OPL would find on the drive
│   ├── ChecksumStore.cs          # Per-game SHA-256 checksums on the drive, data check
│   ├── LibraryVerifier.cs        # Finds and repairs inconsistencies
│   ├── ArtService.cs             # OPL artwork downloader (PNG)
│   ├── GameTitleDatabase.cs      # Game names by ID (downloaded once, cached)
│   ├── AppSettings.cs            # Preferences (JSON under %LocalAppData%)
│   └── ThemeManager.cs           # Runtime theme switching + persistence
├── ViewModels/
│   ├── MainViewModel.cs          # App logic and commands
│   ├── GameEntryViewModel.cs     # Per-game UI wrapper
│   └── ImportItem.cs             # One row of the import queue
├── Views/
│   ├── GameListView.xaml         # Search, sort and the OPL-style game list
│   ├── GameDetailView.xaml       # Cover art + metadata panel
│   ├── ImportQueueDialog.xaml    # Editable list of games about to be added
│   ├── ProgressDialog.xaml       # Speed, time left, per-game and overall progress
│   ├── VerifyDialog.xaml         # Findings and repairs
│   ├── MessageDialog.cs          # Themed message, warning, error and yes/no dialogs
│   └── InputDialog.cs            # Small themed text prompt
├── Converters/                   # WPF value converters
├── Resources/Themes/
│   ├── BaseStyles.xaml           # Shared styles (all themes)
│   └── Colors/                   # Per-theme color palettes
├── MainWindow.xaml               # Shell with custom chrome
└── App.xaml                      # Entry point + theme loading
```

## Building

**Requirements:** [.NET 8 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/8.0)

```bash
# Build
dotnet build

# Run
dotnet run --project PS2IsoManager

# Publish single-file exe
dotnet publish PS2IsoManager/PS2IsoManager.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish
```

## Keyboard Shortcuts

| Key | Action |
|-----|--------|
| `Ctrl+A` | Add Games |
| `Ctrl+F` | Search |
| `F2` | Rename selected game |
| `Delete` | Delete selected game |
| `F5` | Refresh game list |

## Acknowledgments

- [Open PS2 Loader](https://github.com/ps2homebrew/Open-PS2-Loader) — the homebrew loader this tool targets
- [ps2-covers](https://github.com/xlenore/ps2-covers) and the [OPL Manager art database archive](https://github.com/Luden02/psx-ps2-opl-art-database) — artwork
- [GameDB-PS2](https://github.com/niemasd/GameDB-PS2) — game titles by serial (downloaded at runtime, not bundled)
- USBUtil / Tihwin — reference implementations for the USBExtreme format

## License

MIT License — do whatever you want with it.
