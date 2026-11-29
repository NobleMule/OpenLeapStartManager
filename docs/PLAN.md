# Open LeapStart Manager — Implementation Plan

**Target Stack:** C# / .NET 10 (`10.0.404` verified installed) + Avalonia UI (MVVM)  
**Platforms:** Windows (primary), macOS (secondary), Linux (tertiary)  
**Status:** Phases 0–5 **complete**; Phase 6 cross-platform packaging & CI **complete** (physical hardware verification ready via `docs/HARDWARE_VERIFICATION.md`).

---

## Solution Structure
* `src/OpenLeapStartManager.Core` — Domain models, storage projection math, batch queue, shared interfaces.
* `src/OpenLeapStartManager.Catalog` — Local `.lf2`/`.lf3` + cover-image archive, LeapFrog Connect cache importer, catalog/bulk downloader, external update checker.
* `src/OpenLeapStartManager.Usb` — Cross-platform USB/SCSI/DFTP transport, `AES-128-CTR` decrypter, `BZip2` streaming.
* `src/OpenLeapStartManager.App` — Avalonia MVVM cross-platform desktop UI.
* `tests/OpenLeapStartManager.Tests` — Unit tests for crypto, storage math, catalog parsing, and batch queue.

---

## Phase 1 — Solution Scaffolding & Core Domain
* **Task 1.1 — Solution Scaffolding:** Create `OpenLeapStartManager.sln` and the 4 projects + test project targeting `net10.0`.
* **Task 1.2 — Domain Models:** Define:
  * `DeviceFamily` (`Delo`, `Holo`, `Hlo2`, `Lssb`)
  * `ConnectedDevice` (Serial/ID, Model Name, USB PID, Firmware, Locale, `MemoryTotal`, `MemoryFree`)
  * `BookPackage` (Id, Family, Title, Skills, Details, Version, DeviceSizeBytes, CompressedSizeBytes, Sha1, LocalFilePath, CoverImagePath, ThumbnailPath)
  * `QueuedOperation` (`Remove` / `Install`)
  * `StorageProjection` (`TotalBytes`, `UsedBytes`, `FreeBytes`, `WillFreeBytes`, `WillUseBytes`, `ProjectedFreeBytes`, `SafetyMarginBytes`, `IsOverCapacity`)

## Phase 2 — Local Book Archive, Bulk Downloader & Update Checker
* **Task 2.1 — Local Archive & Cache Importer:**
  * Store `.lf2`/`.lf3` packages, `catalog.json`, and cover PNGs in a configurable library folder with a local index.
  * Import existing cached files from `C:\ProgramData\Leapfrog\LeapFrog Connect2\LFC_Downloads\cache\` (`<md5>_<sha1>.lf3` / `.lf2`) and map them to catalog IDs.
* **Task 2.2 — Full Catalog Sync & Bulk Downloader:**
  * Fetch `leapstart_<locale>.json`, `leapstartHolo_<locale>.json`, etc. from `https://lfccontent2.leapfrog.com/lfb_we/LeapStart/DevManagement/`.
  * Fetch cover PNGs (`images/<id>.png` and `images/<id>_sm.png`).
  * Batch-download all missing `.lf2`/`.lf3` files from `https://digitalcontent.leapfrog.com/secure/0x<HEX>/<FAMILY>-0x<HEX>-000000.lf3` with progress, retry, and ETag/SHA-1 verification.
* **Task 2.3 — External Update Checker:**
  * Poll `https://lfd.leapfrog.com/lfb/en/pc/pcversiondictionary.xml` (and `mac/macversiondictionary.xml`) on demand/startup and display if newer LeapFrog Connect / LeapStart plugin versions exist.

## Phase 3 — Cross-Platform USB / SCSI / DFTP Engine
* **Task 3.1 — Finalize `0xC3`–`0xC8` SCSI Framing (Pre-code check):**
  * Inspect the remaining DFTP read/write/status SCSI CDBs (`0xC3`–`0xC8`) in `LeapStart_Plugin.exe` (`0x474790` / `MscDftpConnection`) or via USB capture so the C# transport matches byte-for-byte.
* **Task 3.2 — USB Transport (`IDeviceTransport`):**
  * Implement direct USB Mass Storage Bulk-Only Transport (BOT) using `LibUsbDotNet` / `libusb-1.0` targeting `VID_0x0F63` (PIDs `0x0041`, `0x0043`, `0x0050`, etc.), avoiding the ~110s Windows mount/enumeration hang.
  * Optional Windows `IOCTL_SCSI_PASS_THROUGH_DIRECT` backend if needed.
* **Task 3.3 — DFTP Session & Package Streamer:**
  * Implement `Unlock` (`0xC2`), background `KeepAlive` (`NOOP` every 15s), `INFO` / `DeviceInfo`, `Inventory` (reading `\BookManifest` / `\AppManifest`), `RemovePackage`, and `InstallPackage` (`AES-128-CTR` decrypt → `IPKG` / `SendBzFile` stream).
* **Task 3.4 — Connection Resilience:**
  * Auto-retry/backoff on transient USB stalls, clean disconnect/reconnect handling, and structured diagnostic logs.

## Phase 4 — Batch Queue & Storage Calculator
* **Task 4.1 — Storage Delta Calculator:**
  * Live-compute `ProjectedFreeBytes = FreeBytes + WillFreeBytes - WillUseBytes` as books are checked/unchecked, enforcing a safety margin (official plugin uses `~4.25 MB` / `4247878` bytes).
* **Task 4.2 — Batch Execution Pipeline:**
  * Always execute **removals first** (to reclaim space), then **installs**, with per-book progress, cancellation, and post-sync inventory verification.

## Phase 5 — Avalonia Cross-Platform UI
* **Task 5.1 — Device & Storage Header:**
  * Connected device badge (Model, ID, Family `DELO`/`HOLO`), reconnect button, and segmented storage bar (Used / Freeing / Installing / Projected Free).
* **Task 5.2 — Dual-Pane Device vs. Local Library View:**
  * Book cover thumbnail + title + size on every row.
  * Left pane (On Device): multi-select checkboxes to mark for removal.
  * Right pane (Local Library): auto-filtered to connected device's family, showing installed badges and multi-select checkboxes to mark for installation.
  * Bottom Queue Bar: net delta summary + **Apply Batch** button.
* **Task 5.3 — Offline Archive & Updates Tab:**
  * Browse full catalog (`DELO` + `HOLO`), "Import from LeapFrog Connect Cache", "Download All Missing Books", and Update Checker status.

## Phase 6 — Cross-Platform Testing & Packaging
* **Task 6.1 — Windows Hardware Verification:** Verify connect, inventory, batch remove, and batch install on all 3 physical devices (`LeapStart`, `LeapStart 2020`, `LeapStartHolo`).
* **Task 6.2 — macOS & Linux Packaging:** Bundle `libusb-1.0`, provide Linux `udev` rules for `VID_0F63`, and verify macOS driverless USB access.
