# Open LeapStart Manager Tasks

<!-- GENERATED DETERMINISTICALLY — DO NOT HAND-EDIT -->
> Project task list (`OLSM`), exported from the issue tracker.

## In Progress (0)

*(none)*

## In Review (0)

*(none)*

## To Do (2)

- [ ] **OLSM-1** Task 6.1: Windows physical hardware verification _(priority: high)_

  Verify connect, inventory, batch remove, and batch install on physical LeapStart devices (`LeapStart`, `LeapStart 2020`, `LeapStartHolo`) following `docs/HARDWARE_VERIFICATION.md`.

- [ ] **OLSM-2** Task 6.2: Verify macOS & Linux physical USB access _(priority: medium)_

  Verify bundled `libusb-1.0` driverless USB access on macOS and `99-leapstart.rules` udev setup on Linux against physical hardware.

## Done (1)

- [x] **OLSM-3** Phases 0-5 & Phase 6 packaging/CI

  Completed protocol spec (`docs/phase0_spec.md`), Core domain & storage projection, Catalog/downloader/update checker, USB/SCSI/DFTP engine (`AES-128-CTR` + `BZip2`), batch queue, Avalonia MVVM UI, unit tests, and cross-platform publish scripts/CI.
