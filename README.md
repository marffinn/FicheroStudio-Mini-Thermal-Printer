# Fichero Studio

A native Windows WPF companion and BLE protocol workbench for the **Crafts & Co Mini Pocket Printer (article 4777)**.

Fichero Studio is not a finished label editor yet. It is a diagnostic tool used to discover the printer over Bluetooth Low Energy, enumerate its GATT services, observe its notifications, and probe the print protocol of the **V1.08** firmware. The long-term goal is a full-featured label designer with project/template support, built on a protocol that has actually been verified against this hardware.

> **Status: experimental.** Discovery and diagnostics work; the feed and image-print buttons send *best-guess* commands derived from other firmware versions. Treat them as test probes, not a reliable print pipeline. See [Safety and limitations](#safety-and-limitations).

---

## Contents

- [Why this repo exists](#why-this-repo-exists)
- [Target hardware](#target-hardware)
- [What the app can do today](#what-the-app-can-do-today)
- [Getting started](#getting-started)
- [Using the app](#using-the-app)
- [How it works](#how-it-works)
- [Repository layout](#repository-layout)
- [Protocol reference](#protocol-reference)
- [Troubleshooting](#troubleshooting)
- [Roadmap](#roadmap)
- [Contributing](#contributing)
- [License](#license)

---

## Why this repo exists

The 4777 is sold as a small Bluetooth thermal label printer. Public implementations document successful printing on firmware **V3.20**, but the unit this project targets reports **V1.08**, and the two firmwares appear to select different raster formats and command sets. Guessing commands is risky: wrong framing can waste paper or simply produce nothing.

Fichero Studio therefore separates two jobs:

1. **Collect evidence** — show every advertised device and every GATT service/characteristic, log raw notification payloads, and query model/status.
2. **Run controlled probes** — send small, clearly labelled command sequences (feed, test raster) and log the results for comparison with a known-good capture.

All findings are tracked in [`PROTOCOL-NOTES.md`](PROTOCOL-NOTES.md), which explicitly distinguishes confirmed facts from assumptions.

---

## Target hardware

| Item | Value |
| --- | --- |
| Device | Crafts & Co Mini Pocket Printer, article 4777 |
| Advertised BLE name | `CRAFTS&CO\|4777_BLE` |
| Known BLE address | `5E:55:09:0B:03:52` (`0x5E55090B0352`) |
| Firmware under test | V1.08 (owner-reported) |
| Main GATT service | `0000FF00-0000-1000-8000-00805F9B34FB` |
| Advertised service | `E7810A71-73AE-499D-8C15-FAA9AEF0C3F2` |
| Platform | Windows 11 (uses WinRT `Windows.Devices.Bluetooth`) |

The app does not assume the service list: every primary service and characteristic is enumerated and written to the diagnostics log.

---

## What the app can do today

- **Scan for BLE devices** with an active scan, including extended advertisements.
- **Resolve real device names** from advertisement data (Complete/Shortened Local Name, AD types `0x09`/`0x08`) and, after connecting, from the GAP Device Name characteristic (`0x2A00`). Names are written back into the device list, so an initial `BLE device — AA:BB:...` placeholder is replaced as soon as a real name is observed.
- **Show a compact device list** with name, MAC address and RSSI on one line.
- **Connect and discover GATT** services/characteristics; log UUIDs and properties.
- **Subscribe to notification characteristics** on FF01, FF03, `2AF0`, `BEF8D6C9-…`, `49535343-1E4D-…` and `49535343-ACA3-…`; log every payload as hex.
- **Query the printer** for its model (`10 FF 00 E0`) and status (`10 FF 40`), with request/response correlation over FF02 write → FF01 notify (5-second timeout).
- **Paper feed test** — sends a start-job, initialisation, feed and stop-job sequence.
- **Image print test** — renders a 384×260 monochrome test label, compresses it, and streams it to FF02 in 100-byte chunks. This is a protocol probe, not a validated print job.
- **Live diagnostics log** with timestamps, intended to be copied into bug reports.

---

## Getting started

### Prerequisites

- **Windows 11** (the BLE APIs used are Windows-specific).
- **.NET 9 SDK** or later, and a Visual Studio version that supports .NET 9 with the *.NET desktop development* workload. Older SDKs/IDEs will fail with `NETSDK1045` or a "does not support targeting .NET 9/10" error.
- Bluetooth LE radio enabled, and Windows Bluetooth privacy permissions granted to the app.
- The printer powered on and not connected to another application.

### Clone and build

```powershell
git clone https://github.com/marffinn/FicheroStudio-Mini-Thermal-Printer.git
cd FicheroStudio-Mini-Thermal-Printer

dotnet restore .\FicheroStudio.csproj
dotnet build .\FicheroStudio.csproj -c Release
dotnet run --project .\FicheroStudio.csproj
```

You can also open `FicheroStudio.slnx` (or `FicheroStudio.csproj`) directly in Visual Studio, restore, and press F5. Both `AnyCPU` and `x64` platforms are configured.

The project targets `net9.0-windows10.0.19041.0`; no third-party NuGet packages are required beyond the Windows SDK packs supplied by the workload.

---

## Using the app

1. Click **Scan devices**. Nearby BLE devices appear in the left panel; the known printer is labelled `CRAFTS&CO|4777_BLE`.
2. Wait a moment — some devices send their name only in a scan response, so a placeholder may be replaced after a second advertisement.
3. Select your printer and click **Connect**. The log will list all services and characteristics, followed by the GAP device name, printer model and status.
4. Use **Disconnect** when finished. The app releases notification subscriptions and disposes the BLE connection.
5. **Paper feed test** and **Print image test** are only available while connected. Have paper loaded before using them.
6. If anything fails, copy the complete diagnostics log and attach it to an issue. Include your firmware version and whether you captured traffic from the original vendor app.

> If another app (for example the vendor utility or a browser tab) is holding the BLE connection, Windows may refuse a second connection. Close it first.

---

## How it works

### Device discovery

`BlePrinterService` runs a `BluetoothLEAdvertisementWatcher` in active scanning mode. Devices are keyed by Bluetooth address so repeated advertisements can refine the entry instead of creating duplicates:

- the local name is read from `Advertisement.LocalName` and from raw AD structures (`0x09` Complete Local Name, `0x08` Shortened Local Name, UTF-8 decoded);
- a later packet carrying a name replaces the `BLE device — MAC` placeholder;
- after connection, the GAP Device Name characteristic is read and, because it is authoritative, is pushed back into the same list item.

### Connection and request/response

`ConnectAsync` opens the `BluetoothLEDevice`, enumerates every GATT service uncached, stores characteristics by UUID, enables known notify characteristics, then reads the device name, model and status.

Commands are written to **FF02** with `WriteWithoutResponse`. Responses are matched on **FF01** using a `TaskCompletionSource` guarded by a semaphore and a 5-second timeout, so a missing reply cannot hang the UI. Unsolicited notifications (including FF03 events) are logged separately.

### Test image encoder

`CraftsCoRasterEncoder` draws a 384×260 test label with WPF, converts it to a 1-bit MSB-first bitmap (48 bytes per row, luminance threshold 160), wraps raw DEFLATE data with a manual zlib header (`28 15`) and Adler-32 checksum, and prefixes a 10-byte frame containing the command `1F 10`, width, height and payload length. The frame is sent in 100-byte chunks with pacing delays.

> The compressor and framing mirror findings from other firmware variants. They are **not** confirmed for V1.08.

---

## Repository layout

| Path | Purpose |
| --- | --- |
| `App.xaml`, `App.xaml.cs` | Application entry point and shared colour/button resources. |
| `MainWindow.xaml`, `MainWindow.xaml.cs` | UI and event wiring; device list, connection controls, diagnostics log, button state management. |
| `Services/BlePrinterService.cs` | Core BLE service: scanning, connection, GATT discovery, notifications, request/response, all test routines. |
| `Services/CraftsCoRasterEncoder.cs` | Test-label rendering, 1-bit rasterisation, zlib compression and printer framing. |
| `Models/PrinterDevice.cs` | Device list model (`INotifyPropertyChanged`) with address formatting. |
| `BleDeviceDiscovery.cs` | Earlier, self-contained discovery helper with GAP name resolution. Kept for reference; **not used by the UI**. |
| `PROTOCOL-NOTES.md` | Confirmed vs unverified protocol facts, and provenance of external findings. |
| `FicheroStudio.csproj`, `FicheroStudio.slnx`, `app.manifest` | .NET 9 WPF project, solution and Windows manifest. |

`bin/`, `obj/` and `.vs/` contain build and IDE output and are not part of the application logic.

---

## Protocol reference

### GATT characteristics

| Service / UUID | Characteristic | Use |
| --- | --- | --- |
| `FF00` | `FF01` | Notify — command responses, log raw payloads |
| `FF00` | `FF02` | Write / Write Without Response — commands and raster data |
| `FF00` | `FF03` | Notify — events (heuristically read as flow credits / battery) |
| `18F0` | `2AF0` (Notify), `2AF1` (Write) | Enumerated and subscribed |
| `E7810A71-73AE-499D-8C15-FAA9AEF0C3F2` | — | Advertised vendor service |
| `BEF8D6C9-9C21-4C9E-B632-BD58C1009F9F` | — | Vendor write/notify characteristic |
| `49535343-FE7D-4AE5-8FA9-9FAFD205E455` | `49535343-1E4D-…`, `49535343-ACA3-…` | Vendor notify characteristics |
| `1800` | `2A00` | GAP Device Name (read after connect) |

### Commands used by the probes

| Command (hex) | Meaning in code |
| --- | --- |
| `10 FF 00 E0` | Read printer model |
| `10 FF 40` | Read printer status |
| `10 FF F1 03` | Start job |
| `10 FF F1 45` | Stop job |
| `00 × 12` | Initialisation / wake-up |
| `1B 4A 50` | Feed 80 dots |
| `1F 10` + header + zlib data | Raster image frame (width/height/length big-endian) |

Full notes, including what is *not* verified for V1.08, live in [`PROTOCOL-NOTES.md`](PROTOCOL-NOTES.md).

---

## Safety and limitations

- This is a diagnostics build, **not** a finished label editor. There is no project/template system or GUI editor.
- The feed and image tests write guessed commands to FF02. They have not been validated on V1.08 hardware; “success” in the log only means Windows accepted the BLE write, **not** that the printer printed correctly.
- Do not experiment with random commands on firmware you care about. Prefer capturing known-good traffic from the vendor app.
- Only one BLE client can normally hold the printer connection at a time.
- Windows radio state, Bluetooth permissions, and background BLE activity can all affect discovery and connection.
- There is no firmware update, downgrade, or reset functionality in this repository.
- No license has been committed yet — see [License](#license).

---

## Troubleshooting

| Symptom | What to try |
| --- | --- |
| No devices appear | Confirm Bluetooth is on, the printer is powered on, and Windows privacy settings allow Bluetooth access. Close other BLE apps and rescan. |
| Every row says `BLE device — MAC` | That device is not advertising a local name in its advertisement or scan response. Connect to it: the GAP Device Name read will resolve and update the row. |
| Connection fails | The printer may be out of range, paired to another machine, or still held by the vendor app. Close competing apps, forget/re-pair if needed, then retry. |
| No notification payloads in the log | Check the subscription lines in the log; unsupported characteristics are skipped with a reason. Firmware variants expose different notify UUIDs. |
| Model/status request times out | FF01 notifications were not enabled, or the firmware does not answer that command. The log records the exact write and timeout. |
| `NETSDK1045` / unsupported target framework | Install a .NET 9 (or newer) SDK and a Visual Studio release that supports it. |

---

## Roadmap

1. Confirm the V1.08 firmware branch, job framing, compression codec, chunk size and pacing from a known-good capture.
2. Turn the probes into a validated print pipeline with real success/failure detection.
3. Add a label editor with images, text, barcodes and templates.
4. Add project save/load and reusable label templates.
5. Keep expanding `PROTOCOL-NOTES.md` as hardware evidence arrives.

---

## Contributing

Evidence is more valuable than guesswork. Useful contributions include:

- a Bluetooth LE Explorer export of your printer (services, characteristics, properties);
- a diagnostics log from **this** app, with firmware version and printer address;
- a capture of known-good traffic from the vendor app;
- corrections to protocol notes with a clear indication of which firmware they apply to;
- bug reports with reproduction steps and Windows version.

Please open an issue before sending large protocol changes so assumptions can be checked against hardware first.

---

## License

No license file has been added yet. Until one is committed, treat the contents as proprietary to the repository owner; ask the maintainer before redistributing.

## Saving diagnostics

Use the **Save LOG** button in the Diagnostics panel to export the complete log currently visible in the application. The Save File dialog lets you choose the destination and filename. Logs are saved as UTF-8 `.log` files and include the BLE transfer timing and notification records collected during the session.
