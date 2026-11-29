# Open LeapStart Manager — Phase 0 Protocol & Format Specification

All findings below were directly observed and verified against the installed **LeapFrog Connect 2** (`4.6.5.523`) binaries, logs, and caches on this machine.

---

## 1. Local Installation & Cache Paths (Windows)
* **Program Folder:** `C:\Program Files (x86)\LeapFrog\LeapFrog Connect2\`
  * `LeapFrogConnect2.exe` — Qt5 + QtWebEngine UI shell
  * `LeapStart_Plugin.exe` — 32-bit x86 (`ImageBase = 0x400000`, `.text VA = 0x401000 / RAddr = 0x400`) local device service
* **Downloaded Book Cache:** `C:\ProgramData\Leapfrog\LeapFrog Connect2\LFC_Downloads\`
  * `cache\<md5>_<sha1>.lf3` (and `.lf2`)
  * `dat\<md5>.dat` (ETag metadata)
* **Logs:** `C:\ProgramData\Leapfrog\LeapFrog Connect2\log\LeapStart_*.log` and `LeapFrog Connect_*.log`

---

## 2. Device Families & Hardware Observed
From `leapstart.js` and `LeapStart_*.log`:
| Device Name | USB `VID_0F63` PID | Package Prefix | Notes |
|---|---|---|---|
| `LeapStart` (Original) | `0x0041` (`pid=65`) | `DELO-0x...-000000` | Audio-only (~6–11 MB `.lf3`) |
| `LeapStart 2020` | `0x0043` (`pid=67`) | `DELO-0x...-000000` | Audio-only (~6–11 MB `.lf3`) |
| `LeapStartHolo` (`LeapStart 3D`) | `0x0050` | `HOLO-0x...-000000` | Includes 3D animations (~27–35 MB `.lf3`) |
| `LeapStart 3D 2019` | — | `HLO2-0x...-000000` | Supported in `leapstart.js` |
| `LeapStart Pen` | — | `LSSB-0x...-000000` | Supported in `leapstart.js` |

---

## 3. HTTP Endpoints (All Verified `200 OK`)

### Book Catalog JSON (Names, Sizes, Descriptions)
* **Base URL:** `https://lfccontent2.leapfrog.com/lfb_we/LeapStart/DevManagement/`
* **Files:**
  * `leapstart_<locale>.json` (`DELO`)
  * `leapstartHolo_<locale>.json` (`HOLO`)
  * `leapstartHolo2019_<locale>.json` (`HLO2`)
  * `leapstartPen_<locale>.json` (`LSSB`)
  * `leapstartBuddies_<locale>.json`
  * Locales observed in `leapstart.js`: `en_US`, `en_GB`, `es_MX`, `fr_CA`
* **JSON Schema:**
  * `packages.<packageId>`: `{ "title": string, "skills": string, "size": number, "version": string, "details": string }`
  * `series.<seriesKey>.packages`: ordered array of package IDs (`LTR1`, `LTR2`, `level1`, `level2`, `level3`, `level4`, `sample`)

### Book Cover Images
* **Full Cover PNG:** `https://lfccontent2.leapfrog.com/lfb_we/LeapStart/DevManagement/images/<packageId>.png`
* **Small Thumbnail PNG:** `https://lfccontent2.leapfrog.com/lfb_we/LeapStart/DevManagement/images/<packageId>_sm.png`

### Book Package Downloads (`.lf2` / `.lf3`)
* `https://digitalcontent.leapfrog.com/secure/0x<HEX_BOOK_ID>/<PREFIX>-0x<HEX_BOOK_ID>-000000.lf3`
  * Example: `https://digitalcontent.leapfrog.com/secure/0x0042001D/DELO-0x0042001D-000000.lf3`

### External Software Update Manifest
* **Windows:** `https://lfd.leapfrog.com/lfb/en/pc/pcversiondictionary.xml`
* **macOS:** `https://lfd.leapfrog.com/lfb/en/mac/macversiondictionary.xml` (and `/lfb_arm/` for Apple Silicon)
* **XML Schema:** `<LfVersionInfo><Component>` with `<Name>`, `<pid>`, `<Version>`, `<Date>`, `<Url>`, `<Checksum>`, `<Guid>`, `<MinimumVersion>`, `<SuggestedVersion>`, `<Size>`, `<Type>`.

---

## 4. `.lf2` / `.lf3` Package Encryption & Payload
Verified by disassembling `RunnableDecrypter::run` (`0x469750`), `0x467370` (Crypto++ `CTR_Mode<Rijndael>`), and `0x46BB10` in `LeapStart_Plugin.exe`, and confirmed by decrypting a real cached `.lf3` file to `BZh91AY&SY`:
* **Cipher:** `AES-128-CTR`
* **File Layout:**
  * Bytes `0..15`: **16-byte IV / big-endian initial counter**
  * Bytes `16..EOF`: **AES-128-CTR ciphertext**
* **16-byte AES Key:**
  * Extracted locally from the user's own `LeapStart_Plugin.exe` installation (not stored in this repository).
  * Supplied at runtime via the `OLSM_AES_KEY` environment variable (32 hex characters) or `%LocalAppData%\OpenLeapStartManager\aes128.key`.
* **Decrypted Payload:**
  * Standard **BZip2** stream (`BZh91AY&SY...`).

* **`.lf2` vs `.lf3` Verified:**
  * `.lf3` files are AES-128-CTR encrypted as above and decrypt to `BZh91AY&SY...`.
  * `.lf2` files are **unencrypted** BZip2 streams (`BZh91AY&SY...` directly at offset 0).

---

## 5. USB / SCSI / DFTP Protocol (Verified Byte-for-Byte)
* **Transport:** USB Mass Storage Bulk-Only Transport (BOT), 512-byte sectors (`0x200`).
* **DFTP Channel Framing (`MscDftpConnection`, `0x453A90`–`0x45579F`):**
  * **Control Channel (LBA `0x00000020` / 32):** ASCII DFTP commands & responses (`512`-byte zero-padded sectors).
  * **Data Channel (LBA `0x00000040` / 64):** Binary file / package transfer payload (`RETR`, `STOR`, `IPKG`).
  * **Read (`0x4552A0`):** Standard 10-byte SCSI `READ(10)`: `[0x28, 0x00, LBA[3..0] BE, 0x00, Sectors[1..0] BE, 0x00]` (`DATA_IN`, up to 10 retries with 50 ms backoff).
  * **Write (`0x455700`):** Standard 10-byte SCSI `WRITE(10)` with FUA: `[0x2A, 0x08, LBA[3..0] BE, 0x00, Sectors[1..0] BE, 0x00]` (`DATA_OUT`, payload zero-padded to a 512-byte multiple).
* **Vendor-Specific Device Control CDBs (`0xC1`–`0xC8`, `0x474790`):**
  * `0xC1`: Lock (`[0xC1, 0..0]`, 10-byte, `NO_DATA`)
  * `0xC2`: Unlock (`[0xC2, 0..0]`, 10-byte, `NO_DATA`)
  * `0xC3`: Read device property (`[0xC3, propId, 0..0]`, 10-byte, `DATA_IN`)
  * `0xC4`: Write device property (`[0xC4, propId, 0..0]`, 10-byte, `DATA_OUT`)
  * `0xC5`–`0xC8`: 10-byte `NO_DATA` vendor commands (`[op, 0..0]`)
* **DFTP Commands (`MscDftpConnection`):**
  * ASCII FTP-style commands: `INFO`, `LIST`, `STAT`, `SIZE`, `RETR`, `STOR`, `MKD`, `RMD`, `IPKG`, `NOOP`, `GETS`, `SETS`, `RSET`, `DCON`
  * Responses: `200 OK(:<size>)`, `101 EOF:<size>`, `102 BUSY`, `103 CONT`, `5xx` errors
  * Manifests on device: `\AppManifest`, `\BookManifest`, `\MusicManifest`, `\SystemManifest`
  * Safety margin observed in `LeapStart_Plugin.exe` logs: `4247878` bytes (~4.05 MiB)
