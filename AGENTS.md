# Open LeapStart Manager — Agent Instructions

Read this file first, then [README.md](README.md) and `docs/` (`PLAN.md`, `phase0_spec.md`, `HARDWARE_VERIFICATION.md`).

## What this is

A cross-platform desktop manager for LeapFrog LeapStart devices (`DELO`, `HOLO`, `HLO2`, `LSSB`) built with **.NET 10**, **C#**, and **Avalonia UI** (Windows primary, macOS secondary, Linux tertiary). Communicates over `libusb-1.0` (`VID_0F63`) using USB Bulk-Only Transport / SCSI + MSC-DFTP (`AES-128-CTR` + `BZip2`).

## Build & test

```bash
dotnet build OpenLeapStartManager.sln
dotnet test OpenLeapStartManager.sln
dotnet run --project src/OpenLeapStartManager.App
```

## Task tracking & knowledge

- Active tasks are tracked in the maintainer's issue tracker (`OLSM`) and mirrored deterministically in [kaneo-todo.md](kaneo-todo.md) (do not hand-edit `kaneo-todo.md`).
- Record lasting protocol findings, USB/driver gotchas, and design decisions in [docs/lessons-learned.md](docs/lessons-learned.md).
- **Public repository hygiene:** Never commit private hostnames, LAN IP addresses, tokens, or personal machine paths to this repository.

## Working rules

1. **One task (or subtask) at a time.**
2. **Ask questions — never guess or assume.**
3. **Git: read/pull only — never mutate git state.** Never run `git commit`, `push`, `merge`, `rebase`, `branch`, `stash`, or `add`/stage. Suggest a commit message when finishing a change.
4. **Verify before claiming done:** Run `dotnet build` and `dotnet test` after code changes.
