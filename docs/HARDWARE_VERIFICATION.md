# Hardware Verification & Platform Setup Guide

This guide covers configuring USB access and verifying **Open LeapStart Manager** against physical LeapStart hardware on Windows, macOS, and Linux.

---

## 1. Local `.lf3` Decryption Key Setup

Unencrypted `.lf2` packages require no key. Encrypted `.lf3` packages require the 16-byte AES-128 key from your local LeapFrog Connect installation (never committed to this repository).

Provide it via **either**:
* **Environment variable:** `OLSM_AES_KEY` set to 32 hex characters (spaces/hyphens allowed).
* **Local key file:** `%LocalAppData%\OpenLeapStartManager\aes128.key` (Windows) or `~/.local/share/OpenLeapStartManager/aes128.key` (macOS/Linux), containing either 16 raw bytes or 32 hex characters.

---

## 2. Platform USB Setup

### Windows
* **Automatic fallback (no driver changes required):** If the LeapStart is bound to the default Windows USB Mass Storage driver (`USBSTOR`), `LeapStartDeviceTransport` automatically falls back to `WindowsScsiPassThroughTransport` (`FSCTL_LOCK_VOLUME` + buffered `IOCTL_SCSI_PASS_THROUGH`), so official LeapFrog Connect continues to work alongside Open LeapStart Manager. Because Windows restricts raw `PhysicalDrive` SCSI pass-through on `USBSTOR` to Administrators, [app.manifest](../src/OpenLeapStartManager.App/app.manifest) currently requests `requireAdministrator` on Windows until an installer/service is added.
* **Windows Defender Controlled Folder Access:** If **Controlled Folder Access** is enabled in Windows Security, Windows blocks unsigned executables from raw `\\.\PhysicalDrive*` SCSI pass-through (**Event ID 1127** / Win32 error `5` `Access Denied`). Add `OpenLeapStartManager.App.exe` under **Windows Security → Virus & threat protection → Ransomware protection → Controlled folder access → Allow an app through Controlled folder access** (or use `WinUSB` via Zadig).
* **Direct USB BOT (optional, faster):** `libusb-1.0` is bundled via `libusb.runtime`. To bypass Windows' ~110s `USBSTOR` mount/enumeration delay (and run without Administrator elevation), you may optionally bind the device (`VID_0F63`) to **WinUSB** using [Zadig](https://zadig.akeo.ie/).
* Close `LeapFrogConnect2.exe` and `LeapStart_Plugin.exe` before connecting so they do not hold exclusive handles to the device.

### macOS
* macOS allows driverless user-space USB access via `libusb-1.0` (bundled or via `brew install libusb`).
* Build a `.app` bundle with `packaging/publish.sh osx-arm64` (Apple Silicon) or `packaging/publish.sh osx-x64` (Intel).

### Linux
Install the included `udev` rules so non-root users can access `VID_0F63` devices:

```bash
sudo cp packaging/linux/99-leapstart.rules /etc/udev/rules.d/
sudo udevadm control --reload-rules
sudo udevadm trigger
```
Replug your LeapStart device after reloading `udev` rules.

---

## 3. Physical Hardware Verification Checklist

Run through the following checklist for each target device:

| Device | USB PID | Family | Connect (`0xC2` + `INFO`) | Inventory (`\BookManifest`) | Batch Remove (`RMD`) | Batch Install (`IPKG`) | Post-Sync Verify |
|---|---|---|---|---|---|---|---|
| `LeapStart` (Original) | `0x0041` | `DELO` | [ ] | [ ] | [ ] | [ ] | [ ] |
| `LeapStart 2020` | `0x0043` | `DELO` | [ ] | [ ] | [ ] | [ ] | [ ] |
| `LeapStartHolo` (`3D`) | `0x0050` | `HOLO` | [ ] | [ ] | [ ] | [ ] | [ ] |

### Recommended Test Flow
1. Open the **Offline Archive & Updates** tab → click **Sync Catalog & Covers**, then **Import from LeapFrog Connect Cache** (or **Download All Missing Books**).
2. Connect the physical device over USB and click **Connect / Reconnect**.
3. Confirm the header badge shows the right model, family (`DELO`/`HOLO`), ID, and storage totals.
4. Check 1 installed book to remove and 1 offline-ready compatible book to install; verify the segmented storage bar updates live and respects the ~4.05 MiB (`4,247,878`-byte) safety margin.
5. Click **Apply Batch**, confirm removals execute before installs in the **Diagnostics** tab, and verify the post-sync inventory matches.
