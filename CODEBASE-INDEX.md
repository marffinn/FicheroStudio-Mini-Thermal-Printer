# Fichero Studio — Codebase Index

> Index of the FicheroStudio source tree, updated **2026-12-10** after the diagnostics revision (timing telemetry, FF03-paced transfer mode, stored-block ZLIB encoder, Save LOG export). Companion documents: `README.md` (product/usage) and `PROTOCOL-NOTES.md` (hardware evidence). This file describes **code structure and flow**, not protocol facts.

## Contents

- [Overview](#overview)
- [Technology stack](#technology-stack)
- [Repository layout](#repository-layout)
- [Architecture](#architecture)
- [Source file reference](#source-file-reference)
- [Public API surface](#public-api-surface)
- [Runtime flows](#runtime-flows)
- [Protocol constants](#protocol-constants)
- [Cross-file call map](#cross-file-call-map)

---

## Overview

Fichero Studio is a native **Windows WPF** app (`net9.0-windows10.0.19041.0`) that acts as a **BLE protocol workbench** for the **Crafts & Co Mini Pocket Printer (article 4777)**. It scans, connects, enumerates GATT, subscribes to notifications, runs controlled probes (feed, image print, control-only), and — as of the 2026-12-09 revision — instruments the image transfer with timestamps, captures printer responses, and offers an experimental FF03-paced transfer mode.

Status per `README.md`: **experimental**. BLE writes succeeding still does not prove the printer decoded or printed the job.

## Technology stack

| Concern | Choice |
| --- | --- |
| Language | C# (`Nullable` + `ImplicitUsings` enabled) |
| Target framework | `net9.0-windows10.0.19041.0` (`SupportedOSPlatformVersion` 10.0.19041.0) |
| UI framework | WPF (`UseWPF` = true) |
| BLE access | WinRT `Windows.Devices.Bluetooth*` (Windows SDK projections; no NuGet packages) |
| Save dialog | `Microsoft.Win32.SaveFileDialog` (available through the Windows Desktop framework; **do not** set `UseWindowsForms` — it injects global usings that collide with WPF types) |
| Platforms | `AnyCPU;x64` |
| Solution | `FicheroStudio.slnx` |
| Build status | `dotnet build -c Release` on 2026-12-10: **0 warnings, 0 errors** (the "SDK unavailable" note in `PROTOCOL-NOTES.md` is stale) |

## Repository layout

| Path | Lines | Purpose |
| --- | --- | --- |
| `App.xaml` / `App.xaml.cs` | 16 / 3 | Entry point; shared brushes/styles; `StartupUri` → `MainWindow.xaml`. |
| `MainWindow.xaml` | 420 | UI: connection panel (+ raster-transfer mode selector), device list, diagnostics panel (+ Save LOG button), live log, footer. |
| `MainWindow.xaml.cs` | 390 | Code-behind: service wiring, device collection, button state, transfer-mode selection, log export. |
| `Services/BlePrinterService.cs` | 1504 | BLE service: scan/connect/GATT/notifications, request/response, probes, **print timing + response capture + FF03 pacing**. `IDisposable`. |
| `Services/CraftsCoRasterEncoder.cs` | 241 | Static encoder: 384×260 test label → 1-bit MSB-first raster → **ZLIB stored-block payload** → 10-byte frame. |
| `Models/PrinterDevice.cs` | 46 | `INotifyPropertyChanged` device item. |
| `BleDeviceDiscovery.cs` | 233 | Legacy self-contained discovery helper (`BleDeviceItem`); **not referenced by the UI**. |
| `FicheroStudio.csproj` / `.slnx` / `app.manifest` | 14 / 9 / 6 | Project, solution, manifest. |
| `README.md` | 237 | Product/usage/protocol overview; now includes a "Saving diagnostics" section. |
| `PROTOCOL-NOTES.md` | 70 | Confirmed vs unverified facts + four revision sections (diagnostic, timing, log export, FF03-paced mode). |
| `bin/`, `obj/`, `.vs/`, `.git/` | — | Generated output — excluded from source indexing. |

## Architecture

Layers (no MVVM framework, no DI):

1. **UI** — `MainWindow` creates `BlePrinterService`, owns `ObservableCollection<PrinterDevice>`, subscribes to `DeviceSeen`, `Log`, `DeviceNameReceived`. `PrinterModelReceived` and `NotificationReceived` are still **not consumed by the UI** (the model line is logged through `Log`).
2. **Service** — `FicheroStudio.Services.BlePrinterService` owns WinRT objects, protocol state, and the new diagnostics subsystem:
   - `ConcurrentQueue<byte[]> _printResponses` — FF01 payloads captured during a print test;
   - `Stopwatch _activePrintClock` guarded by `_printClockSync` — T+ timestamps;
   - `_ff03ReadySequence` + `TaskCompletionSource<long> _ff03ReadySignal` guarded by `_ff03ReadySync` — experimental pacing signal built from exact `FF03 01 01` events.
3. **Model/encoder** — `PrinterDevice`, `CraftsCoRasterEncoder`.

## Source file reference

### `App.xaml` / `App.xaml.cs`
Unchanged: `StartupUri="MainWindow.xaml"`; brushes `Ink`, `Muted`, `Accent`; implicit `Button` style.

### `MainWindow.xaml`
- Header/footer unchanged.
- Connection panel now includes: `"Raster transfer:"` label, `TransferModeComboBox` (index 0 = `Fixed 40 ms (baseline)`, index 1 = `FF03 paced (experimental)`), then Scan/Connect/Disconnect/Feed/Image buttons.
- Diagnostics panel header is a 3-column grid: title stack, `LIVE LOG` badge, and `SaveLogButton` (`Content="Save LOG"`, `Click="SaveLogButton_Click"`).
- `DevicesList` (left column) and read-only `LogBox` (right column) unchanged.

### `MainWindow.xaml.cs`
- Usings: `System.IO`, `System.Text`, `Microsoft.Win32` added.
- `ImagePrintTestButton_Click` reads `TransferModeComboBox.SelectedIndex == 1`, logs the mode, and calls `_ble.RunImagePrintTestAsync(useFf03Pacing)`.
- `SaveLogButton_Click`:
  - suggested name `FicheroStudio-Diagnostics-yyyyMMdd-HHmmss.log`;
  - `Microsoft.Win32.SaveFileDialog` (`Filter` log/txt/all, `OverwritePrompt`);
  - writes full `LogBox.Text` as **UTF-8 with BOM** (`File.WriteAllText`);
  - logs `LOG SAVED: <path>` and shows an information `MessageBox`; failures log `SAVE LOG ERROR:` and show an error box.
- Everything else (device upsert, connect/disconnect, feed handler, `UpdateButtonStates`, `AppendLog`, `OnClosed`) unchanged. `SaveLogButton` is not part of `UpdateButtonStates`, so it stays enabled while connected/busy.

### `Services/BlePrinterService.cs` (1504 lines)
- Static constants: unchanged GUIDs/address/name/AD types/commands (`ReadModelCommand = 10 FF 00 E0`, `ReadStatusCommand = 10 FF 40`).
- New fields (lines ~72–80): `_printResponses`, `_printClockSync`, `_activePrintClock`, `_ff03ReadySync`, `_ff03ReadySequence`, `_ff03ReadySignal`.
- `ConnectAsync` additionally calls `LogBleLinkDiagnostics("CONNECTION")`.
- **`RunImagePrintTestAsync(bool useFf03Pacing = false)`** (lines ~415–657):
  - starts `_activePrintClock`, logs T+0, FF03 sequence at start, `LogBleLinkDiagnostics("IMAGE TEST")`, FF02 properties, chunk size, selected mode;
  - clears `_printResponses`;
  - builds the frame and logs size + first 10 header bytes;
  - START JOB (`10 FF F1 03`) → 300 ms → 12 zero bytes → 500 ms;
  - per chunk (100 B): snapshot FF03 sequence, timed write (`T+start..end`, duration, bytes, mode, status), timed `CHUNK PACING` line;
  - pacing: baseline = `Task.Delay(40)`; experimental = `WaitForFf03ReadyAfterAsync(snapshot, 300 ms)`, falling back permanently to 40 ms on timeout (never aborts the job);
  - after last chunk: 1500 ms → STOP JOB (`10 FF F1 45`) → 1200 ms;
  - drains `_printResponses`, logs each as `IMAGE TEST PRINTER RESPONSE: HEX=…, ASCII=…` (CR/LF escaped), sets `printerError = true` if ASCII starts with `ER`;
  - logs exact FF03 `01 01` event count during the print;
  - returns `false` on `ER`, `true` only as "BLE writes completed"; `finally` logs total elapsed and clears the clock.
- New helpers (lines ~1017–1092): `GetFf03ReadySequence`, `WaitForFf03ReadyAfterAsync`, `GetPrintElapsedMilliseconds`, `GetPrintTimestamp` (`T+… ms` or `T+N/A (outside image test)`), `LogBleLinkDiagnostics` (connection status, FF02 properties, explicitly notes ATT MTU is not exposed by this API surface), `EscapeForLog`.
- `Characteristic_ValueChanged`: every notification now prefixed with `GetPrintTimestamp()`; FF01 payloads are also enqueued into `_printResponses`; FF03 `01` branch keeps raw logging ("meaning not verified") and, for the **exact two-byte `01 01` packet only**, increments `_ff03ReadySequence` and completes `_ff03ReadySignal`; FF03 `02` branch logs raw values with "meaning not verified".
- Feed/control probes, discovery, device-name/model/status reads, `SendFf02RequestAsync`, `DisconnectAsync`, `Dispose` otherwise unchanged.

### `Services/CraftsCoRasterEncoder.cs` (241 lines)
- Dimensions/constants unchanged: 384×260, 48 bytes/row, threshold 160, MSB-first bits.
- **`CompressZlib` rewritten**: emits ZLIB header `28 15` + DEFLATE **stored blocks** (`BFINAL/BTYPE=00`, `LEN`, one's-complement `NLEN`, up to 65535 bytes/block) + Adler-32. Deliberately no LZ77 back-references, so compatible with the 1 KiB window implied by the header. Frame is therefore much larger than the old `DeflateStream(Optimal)` output.
- `BuildPrinterFrame` unchanged: `1F 10`, width bytes BE, height BE, payload length BE (32-bit), payload.

### `Models/PrinterDevice.cs`
Unchanged.

### `BleDeviceDiscovery.cs`
Unchanged; still legacy/unused by the UI.

## Public API surface

### `BlePrinterService`
| Member | Type | Notes |
| --- | --- | --- |
| static GUIDs/address/name/commands | | FF00/FF01/FF02/FF03, 1800/2A00, E7810A71…, `0x5E55090B0352`, `CRAFTS&CO|4777_BLE`, model/status commands |
| `DeviceSeen`, `Log`, `NotificationReceived`, `DeviceNameReceived`, `PrinterModelReceived` | events | UI consumes `DeviceSeen`, `Log`, `DeviceNameReceived` only |
| `IsConnected`, `PrinterName`, `PrinterModel`, `ConnectedDevice` | props | |
| `StartScan()` / `StopScan()` | void | |
| `ConnectAsync(PrinterDevice)` | Task | opens device, `LogBleLinkDiagnostics`, GATT discover |
| `RunImagePrintTestAsync(bool useFf03Pacing = false)` | Task\<bool\> | timed probe; returns false on ER |
| `RunPrintControlTestAsync()` / `RunPrintHandshakeTestAsync()` | Task\<bool\> | control-only probe; **not wired to UI** |
| `RunPaperFeedTestAsync()` | Task\<bool\> | start → init → `1B 4A 50` → stop |
| `ReadCharacteristicAsync(Guid)` | Task\<byte[]?\> | generic read |
| `DisconnectAsync()` / `Dispose()` | | cleanup incl. FF03 signal |

### `CraftsCoRasterEncoder`
`CreateTestFrame()` only public member; constants private; stored-block ZLIB as above.

### `PrinterDevice`
`BluetoothAddress`, `Name`, `Rssi`, `AddressText`, `ToString()`, `INotifyPropertyChanged`.

### Legacy `BleDeviceDiscovery` / `BleDeviceItem`
Unchanged; unused by UI.

## Runtime flows

1. **Scan** — watcher (Active, extended ads) → name from LocalName/AD 0x09/0x08 or `BLE device — MAC` placeholder (known address → `CRAFTS&CO|4777_BLE`) → upsert by address → `DeviceSeen`.
2. **Connect** — open device → `LogBleLinkDiagnostics("CONNECTION")` → uncached GATT enumeration → enable notifications (FF01, FF03, 2AF0, BEF8D6C9…, 49535343-1E4D…, 49535343-ACA3…) → GAP name, model (`10 FF 00 E0`, timed out in the supplied V1.08 log), status (`10 FF 40` → `00`).
3. **Request/response** — serialized FF02 write (5 s wait) on FF01; unrelated notifications logged; during a print test FF01 payloads are also queued for post-STOP inspection.
4. **Image print (baseline)** — start → init → N×100 B chunks with 40 ms gaps → stop → 1200 ms → inspect FF01 responses → report; timestamps on every write, chunk, and notification.
5. **Image print (FF03 paced)** — same sequence, but after each chunk wait ≤300 ms for a *new* exact `FF03 01 01`; on timeout switch the remainder to 40 ms. Correlation only — protocol meaning unverified.
6. **Feed / control probes** — unchanged command sequences.

## Protocol constants

| Constant | Value | Status |
| --- | --- | --- |
| Address / advertised name | `0x5E55090B0352` / `CRAFTS&CO\|4777_BLE` | confirmed |
| Firmware | V1.08 (owner-reported) | |
| Main GATT service | `0000FF00-0000-1000-8000-00805F9B34FB` (FF01 notify, FF02 write, FF03 notify) | confirmed |
| Other GATT | `18F0`/`2AF0`+`2AF1`, `E7810A71-73AE-…`, `BEF8D6C9-…`, `49535343-FE7D-…` (+ `1E4D…`, `ACA3…`) | confirmed present |
| Model query | `10 FF 00 E0` | **timed out** on supplied V1.08 log |
| Status query | `10 FF 40` → `00` | responded |
| Start/stop job | `10 FF F1 03` / `10 FF F1 45` | unverified |
| Init | 12 × `00` | unverified |
| Feed | `1B 4A 50` (ESC J 80) | unverified |
| Raster frame | `1F 10` + stride BE(48) + rows BE(260) + len BE(32) + ZLIB(stored blocks) | unverified |
| Error signal | FF01 ASCII starting `ER` | observed string; code treats as error |

## Cross-file call map

- `App.xaml(.cs)` → `MainWindow` (`StartupUri`).
- `MainWindow.xaml.cs` → `BlePrinterService` (scan/connect/disconnect/feed/image), `CraftsCoRasterEncoder` (indirect via image test), `PrinterDevice` (list/selection).
- `MainWindow.xaml.cs` → `Microsoft.Win32.SaveFileDialog` (log export).
- `BlePrinterService` → `CraftsCoRasterEncoder.CreateTestFrame()`, `PrinterDevice`.
- `BleDeviceDiscovery` → no app references (legacy).

## Known gaps from the index review

- No UI for raw hex commands, MTU/chunk-size selection, write-mode selection, or alternate write characteristics (`2AF1`, `BEF8D6C9…`, `49535343…`) — all currently only reachable by editing code.
- `RunPrintControlTestAsync`/`RunPrintHandshakeTestAsync` exist but have no button; `NotificationReceived`/`PrinterModelReceived` have no subscribers.
- `README.md`'s "What the app can do today" list does not yet mention the transfer-mode selector or timed diagnostics.
- FF03 `01 01`, `ER` payloads, raster encoding, and job framing remain unverified for V1.08 — see `PROTOCOL-NOTES.md`.
