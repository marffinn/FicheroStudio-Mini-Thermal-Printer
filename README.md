# Fichero Studio

A clean Windows label-design and printing app for the **Crafts & Co Mini Pocket Printer (article 4777, firmware V1.08)**.

## What changed

Fichero Studio is now presented as a label-making workspace instead of a BLE diagnostic workbench.

- Fluent Windows styling and iconography powered by **WPF UI 4.3.0**.
- A custom Fichero Studio application icon, embedded in the executable and window.
- A 384-dot label canvas with draggable text and image elements.
- Live element editing: text content and font size.
- Import local PNG, JPG, BMP, TIFF and GIF artwork.
- Adjustable label height.
- Thermal output processing: Floyd–Steinberg, ordered 4×4 or threshold.
- Continuous-paper and die-cut-label profiles.
- Manual top-offset and after-print feed calibration, stored in the user's LocalAppData settings.
- Multiple-copy printing.
- The existing verified Crafts & Co 4777 compressed ZLIB raster path is retained: 100-byte BLE chunks and the fixed 40 ms transfer pacing.

The verbose BLE trace is no longer shown in the user interface. The protocol service remains intact so the working printer transport is not rewritten as part of the visual redesign.

## Requirements

- Windows 10 version 2004 / Windows 11.
- .NET 9 SDK.
- Bluetooth Low Energy adapter.
- Crafts & Co 4777 printer powered on and available.

## Build

```powershell
dotnet restore .\FicheroStudio.csproj
dotnet build .\FicheroStudio.csproj -c Release
dotnet run --project .\FicheroStudio.csproj
```

The first restore downloads WPF UI from NuGet. No CDN or runtime web assets are used.

## Using the label editor

1. Turn on the printer.
2. Select **Find printer**, choose `CRAFTS&CO|4777_BLE`, and connect.
3. Add text or import an image.
4. Drag items directly on the label preview. Select text to edit its content and size.
5. Set the label height in printer dots.
6. Select continuous paper or die-cut labels. For labels, tune the top offset and after-print feed in dots.
7. Choose the dithering mode and number of copies, then print.

At 203 dpi, approximately 8 printer dots equal 1 mm. The label pitch field is stored as a calibration reference; it is not automatically used to advance paper. The printer's automatic gap sensing is not assumed.

## Printer protocol

The BLE implementation in `Services/BlePrinterService.cs` and raster compressor/encoder have been carried forward from the supplied project. The visual redesign deliberately leaves the known-good compressed 1 KB ZLIB framing, 100-byte chunks, fixed 40 ms pacing, start/stop sequence and final printer acknowledgement handling intact.

## Settings

Paper profiles are saved to:

`%LOCALAPPDATA%\FicheroStudio\settings.json`

## UI framework

WPF UI (MIT-licensed) provides Fluent theme resources and Fluent System Icons. The package is referenced locally through NuGet; the application does not load scripts, fonts or styles from a CDN.
