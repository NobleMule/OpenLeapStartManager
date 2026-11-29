# Open LeapStart Manager

Cross-platform desktop manager for **LeapFrog LeapStart** devices (Original `LeapStart`, `LeapStart 2020`, `LeapStart 3D / Holo`, etc.), built with **.NET 10**, **C#**, and **Avalonia UI** (Windows first, macOS second, Linux third).

## Features
* **Offline-first book archive:** Sync LeapFrog's DevManagement catalogs (`DELO`, `HOLO`, `HLO2`, `LSSB`), cache cover PNGs, import existing downloads from LeapFrog Connect 2 (`LFC_Downloads\cache`), and bulk-download missing `.lf3`/`.lf2` packages with SHA-1 and ETag verification.
* **Direct USB Bulk-Only Transport / SCSI + MSC-DFTP:** Communicates over `libusb-1.0` (`VID_0F63`) using verified SCSI `READ(10)`/`WRITE(10)` FUA on LBAs `0x20` (control) and `0x40` (data), plus vendor Lock/Unlock (`0xC1`/`0xC2`) and background `NOOP` keep-alive.
* **Batch queue & live storage projection:** Mark multiple books for removal and installation with a segmented storage bar enforcing the `4,247,878`-byte safety margin, always executing removals before installs with post-sync inventory verification.
* **External software update check:** Queries `pcversiondictionary.xml` / `macversiondictionary.xml` on demand to show official LeapFrog Connect and LeapStart plugin versions.

## Quick Start

```powershell
# Build & test
dotnet build OpenLeapStartManager.sln
dotnet test OpenLeapStartManager.sln

# Run desktop app
dotnet run --project src/OpenLeapStartManager.App
```

## Packaging

```powershell
# Windows / cross-platform publish
./packaging/publish.ps1 -Runtimes win-x64
```

```bash
# macOS (.app bundle) / Linux (includes 99-leapstart.rules)
./packaging/publish.sh osx-arm64 linux-x64
```

## Documentation
* [Project Plan & Task Breakdown](docs/PLAN.md)
* [Phase 0 Protocol & Format Specification](docs/phase0_spec.md)
* [Hardware Verification & Platform Setup Guide](docs/HARDWARE_VERIFICATION.md)
