# Fichero Studio — Phase 1 (BLE diagnostics)

A native Windows 11 WPF application for the Crafts & Co Mini Pocket Printer, article 4777. This first milestone scans BLE advertisements, connects to a selected device, discovers GATT services/characteristics, subscribes to notification characteristics, and logs incoming data.

## Target printer

- Advertised BLE name: `CRAFTS&CO|4777_BLE`
- Known address from the supplied Bluetooth LE Explorer export: `5E:55:09:0B:03:52`
- Firmware reported by owner: `V1.08`
- Main service: `0000FF00-0000-1000-8000-00805F9B34FB`
- Notify: `FF01`, `FF03`
- Write: `FF02`
- Additional services are enumerated and logged rather than assumed.

## Build and run

1. Install the **.NET 9 SDK** and a Visual Studio version that supports it (or a compatible Visual Studio with the .NET desktop development workload).
2. Extract this folder.
3. Open `FicheroStudio.csproj` in Visual Studio.
4. Restore NuGet packages and run on Windows 11.
5. Turn on the printer, click **Scan for printers**, select `CRAFTS&CO|4777_BLE`, then click **Connect**.
6. Save the diagnostics log and send it back if connection or service discovery fails.

Command-line build from a Windows Developer PowerShell:

```powershell
dotnet restore .\FicheroStudio.csproj
dotnet build .\FicheroStudio.csproj -c Release
dotnet run --project .\FicheroStudio.csproj
```

## Safety / current limitations

- This is the first functional milestone, not the finished label editor.
- It does **not** send printer commands or print anything yet. In particular, do not experiment with guessed V1.08 commands: the available public implementation documents successful physical printing on V3.20, not V1.08.
- The app currently enables notification subscriptions on known notify characteristics and logs raw hex payloads. It does not write to FF02.
- Windows Bluetooth permissions, radio state, and another app holding the BLE connection can affect discovery/connection.
- No firmware update or downgrade functionality is included.

## Next milestone

Use the V1.08 diagnostic exchange to identify model/firmware/status responses and validate the exact legacy print-job framing and compressed raster codec. Then add a tested print pipeline, followed by the label editor and project/template support.
