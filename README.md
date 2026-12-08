<p align="center">
  <img src="images/banner.svg" alt="DaduPS2IsoManager" width="600"/>
</p>

<p align="center">
  <strong>Companion Windows manager &amp; high-throughput LAN UDPFS server for <a href="https://github.com/ElPanDadu/DaduPs2Launcher">DaduPS2Launcher (DPL)</a> and Open PS2 Loader.</strong>
</p>

<p align="center">
  <a href="#features">Features</a> &bull;
  <a href="#udpfs-lan-server">UDPFS LAN Server</a> &bull;
  <a href="#installation">Installation</a> &bull;
  <a href="#usage">Usage</a> &bull;
  <a href="#building">Building</a> &bull;
  <a href="#credits--license">Credits &amp; License</a>
</p>

---

## What is DaduPS2IsoManager?

**DaduPS2IsoManager** (by **ElPanDadu**) is a modern `.NET 8` WPF desktop application for managing PlayStation 2 game libraries and streaming full ISOs directly to a real PlayStation 2 over Ethernet with **zero credentials, zero Samba/SMB headaches, and stutter-free FMV cutscenes**.

It is designed as the official PC companion to **[DaduPS2Launcher (DPL)](https://github.com/ElPanDadu/DaduPs2Launcher)**, while remaining 100% compatible with OPL / USBExtreme USB drives.

## Features

### Integrated High-Speed UDPFS LAN Server
- **One-click Ethernet streaming (`UDP 62966`)** — share your entire PS2 games folder (`DVD/`, `CD/`, `ART/`, `ARTL/`, `LOGO/`, `VMC/`, `CFG/`, `CHT/`) directly to your PS2 over **UDPRDMA / UDPFS** with automatic discovery and subnet auto-matching (no SMBv1, no usernames/passwords, no Windows Share configuration).
- **32 MiB Multi-Stream RAM Read-Ahead Cache (`UdpfsReadAheadCache`)** — pre-allocated `64 × 512 KiB` LRU pool with a serialized async prefetch worker (`+1 MiB` ahead per active stream), eliminating mechanical 5400 RPM HDD seek stalls during high-bitrate interleaved FMVs (such as *God of War*).
- **Full Read/Write + Persistent VMC Handles** — handles survive PS2 IOP resets during game launch; writable VMC files bypass read-ahead caching for strict read/write coherency.
- **Zero-Allocation Hot Path & Fast LAN Recovery** — dedicated `ThreadPriority.Highest` raw `Socket` loop, `1408 B` pure-SMAP-DMA chunks (`11 × 128 B`), `SendWindow = 10`, adaptive micro-pacing, and `35 ms` fast LAN retransmit backoff.
- **Windows 11 Background Execution Guard** — explicitly opts out of Windows 11 EcoQoS background throttling (`PROCESS_POWER_THROTTLING_EXECUTION_SPEED | IGNORE_TIMER_RESOLUTION`), elevates process priority while serving, prevents idle sleep, and sets `1 ms` timer resolution so streaming stays smooth even when minimized or unfocused.
- **Strict LAN-Only Security** — accepts only RFC 1918 private LAN / link-local IPv4 peers and enforces strict root-folder sandboxing (blocks path traversal, UNC paths, and NTFS ADS).
- **Live UDPFS Telemetry Monitor** — real-time 30 s dual-trace `READ / WRITE` throughput chart, peak & session totals, IOPS, active file path, `LINK: CLEAN / RETX` packet-health badge, and `CACHE: XX% (X.Xms)` hit-rate & worst-disk-miss pill.

### Library, USB & Cover Art Management
- **USBExtreme / OPL ISO Splitter** — split PS2 ISOs into 1 GiB chunks (`ul.{CRC32}.{GAME_ID}.XX`) with automatic ISO9660 `SYSTEM.CNF` Game ID extraction and `ul.cfg` + `games.bin` management.
- **PS2 Launcher & OPL Cover Art Downloader** — downloads `ARTL/` wide covers, `ART/` standard covers, and `LOGO/` game logos automatically.
- **4 Selectable Themes** — OPL Dark, Midnight, Light, and Cosmic (persisted across sessions).
- **Drag & Drop + Keyboard Shortcuts** — `Ctrl+A` add, `F2` rename, `Del` delete, `F5` refresh.

## UDPFS LAN Server Quick Start

1. Connect your PC and PS2 to the same LAN (router/switch or direct Ethernet cable).
2. Open **DaduPS2IsoManager** and select your PS2 games folder (the folder containing `DVD/`, `CD/`, `ARTL/`, `VMC/`, etc.).
3. Click **Start UDPFS Server** — the live telemetry panel opens automatically (`UDPFS ON • <LAN IP>:62966`).
4. Boot **[DaduPS2Launcher (DPL)](https://github.com/ElPanDadu/DaduPs2Launcher)** on your PS2 with **UDPFS games** enabled — your PS2 auto-discovers the PC and loads covers, ISOs, and VMCs automatically.

> **Tip (Windows Firewall):** On first launch, allow UDP port `62966` on **Private networks** when Windows Defender Firewall prompts.

## Installation

### Option 1: Portable Release (Recommended)
Download `DaduPS2IsoManager-v1.0.0-win-x64.exe` (or `.zip`) from the **[Releases](https://github.com/ElPanDadu/DaduPs2IsoManager/releases)** page.

- **Self-contained `win-x64` single-file executable** — runs directly on Windows 10/11 64-bit with no runtime installation required.

### Option 2: Build & Test from Source
**Requirements:** [.NET 8 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/8.0)

```powershell
git clone https://github.com/ElPanDadu/DaduPs2IsoManager.git
cd DaduPs2IsoManager

# Run all 34 automated unit & protocol tests (Release)
dotnet test PS2IsoManager.Tests/PS2IsoManager.Tests.csproj -c Release

# Build / Run
dotnet run --project PS2IsoManager

# Publish portable self-contained single-file win-x64 executable
dotnet publish PS2IsoManager/PS2IsoManager.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish
```

## Project Structure

```text
DaduPs2IsoManager/
├── PS2IsoManager/
│   ├── Models/
│   ├── Services/
│   │   ├── UdpfsProtocol.cs                  # Wire-exact UDPRDMA + UDPFS binary serializer
│   │   ├── UdpfsLanSecurity.cs               # RFC 1918 LAN filter + folder sandbox
│   │   ├── UdpfsReadAheadCache.cs            # 32 MiB multi-stream LRU RAM cache + async prefetch
│   │   ├── UdpfsServerService.cs             # Dedicated raw-Socket Go-Back-N UDPFS server
│   │   ├── UdpfsTelemetryTracker.cs          # Rolling 30 s throughput, link health & cache metrics
│   │   ├── WindowsBackgroundExecutionGuard.cs# Windows 11 EcoQoS opt-out & timer/priority guard
│   │   ├── GamesCacheService.cs              # games.bin binary cache management
│   │   ├── IsoSplitterService.cs             # Async 1 GiB ISO splitter
│   │   ├── Iso9660Reader.cs                  # ISO9660 -> SYSTEM.CNF -> Game ID extraction
│   │   ├── UlCfgService.cs                   # ul.cfg binary manager
│   │   ├── CoverArtService.cs                # ARTL / ART / LOGO cover downloader
│   │   └── ThemeManager.cs                   # Runtime theme engine
│   ├── ViewModels/
│   └── Views/
│       ├── UdpfsMonitorPanel.xaml            # Live UDPFS telemetry header + cards
│       └── UdpfsThroughputChart.cs           # Real-time dual-trace graph control
└── PS2IsoManager.Tests/                      # 34 xUnit tests (protocol, cache, security, UI)
```

## Credits & License

- **DaduPS2IsoManager** — UDPFS server, 32 MiB read-ahead cache, live telemetry monitor, Windows 11 background guard, `ARTL/`/`games.bin` integration, and test suite by **[ElPanDadu](https://github.com/ElPanDadu)**.
- Based on **[PS2IsoManager](https://github.com/imadali120/PS2IsoManager)** by **Imad Ali Mahović**.
- Targets **[DaduPS2Launcher (DPL)](https://github.com/ElPanDadu/DaduPs2Launcher)** and **[Open PS2 Loader](https://github.com/ps2homebrew/Open-PS2-Loader)**.
- Cover art powered by **[ps2-covers](https://github.com/xlenore/ps2-covers)** and the PSBBN Art Database.

Licensed under the **MIT License** — see [LICENSE](LICENSE).
