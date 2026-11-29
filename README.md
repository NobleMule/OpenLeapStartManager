# Open LeapStart Manager

Cross-platform desktop manager for **LeapFrog LeapStart** devices (Original `LeapStart`, `LeapStart 2020`, `LeapStart 3D / Holo`, etc.), built with **.NET 10**, **C#**, and **Avalonia UI** (Windows first, macOS second, Linux third).

## Goals
* **Offline-first book preservation:** Download and store all available `.lf2`/`.lf3` book packages, metadata (titles, descriptions, sizes), and cover images locally so devices never depend on LeapFrog's servers staying online.
* **Reliable direct USB/SCSI transport:** Replace `LeapStart_Plugin.exe` (and its ~110s Windows drive-enumeration/unlock delay and flaky connections) with a direct cross-platform USB Bulk-Only Transport / SCSI + DFTP implementation.
* **Batch queue & live storage projection:** Mark multiple books on the device for removal and multiple books from the local library for installation, showing exact current space, space freed, space needed, and projected free space before applying.
* **External software update check:** Optionally check `pcversiondictionary.xml` / `macversiondictionary.xml` for official LeapFrog Connect updates while servers remain active.

## Documentation
* [Project Plan & Task Breakdown](docs/PLAN.md)
* [Phase 0 Protocol & Format Specification](docs/phase0_spec.md)
