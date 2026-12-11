
using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using FicheroStudio.Models;

using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

namespace FicheroStudio.Services;

public sealed class BlePrinterService : IDisposable
{
    public static readonly Guid MainServiceId =
        Guid.Parse("0000FF00-0000-1000-8000-00805F9B34FB");

    public static readonly Guid NotifyId =
        Guid.Parse("0000FF01-0000-1000-8000-00805F9B34FB");

    public static readonly Guid WriteId =
        Guid.Parse("0000FF02-0000-1000-8000-00805F9B34FB");

    public static readonly Guid Notify3Id =
        Guid.Parse("0000FF03-0000-1000-8000-00805F9B34FB");

    public static readonly Guid VendorServiceId =
        Guid.Parse("E7810A71-73AE-499D-8C15-FAA9AEF0C3F2");

    public static readonly Guid DeviceInformationServiceId =
        Guid.Parse("00001800-0000-1000-8000-00805F9B34FB");

    public static readonly Guid DeviceNameId =
        Guid.Parse("00002A00-0000-1000-8000-00805F9B34FB");

    public const ulong CraftsCo4777Address = 0x5E55090B0352;
    public const string CraftsCo4777BleName = "CRAFTS&CO|4777_BLE";

    private const byte CompleteLocalNameDataType = 0x09;
    private const byte ShortLocalNameDataType = 0x08;

    private static readonly byte[] ReadModelCommand =
        { 0x10, 0xFF, 0x20, 0xF0 };

    private static readonly byte[] ReadStatusCommand =
        { 0x10, 0xFF, 0x40 };

    private BluetoothLEAdvertisementWatcher? _watcher;
    private BluetoothLEDevice? _device;

    private readonly Dictionary<Guid, GattCharacteristic> _characteristics = new();

    // Kept by address so a later advertisement/scan response can fill in a name
    // that was missing from the first packet we saw for this device.
    private readonly Dictionary<ulong, PrinterDevice> _discoveredDevices = new();
    private readonly object _discoveredDevicesSync = new();

    private readonly SemaphoreSlim _requestLock = new(1, 1);
    private readonly object _responseSync = new();

    private TaskCompletionSource<byte[]>? _pendingResponse;
    private bool _requestActive;
    private string _activeRequestLabel = string.Empty;

    private readonly ConcurrentQueue<byte[]> _printResponses = new();
    // Set when FF01 reports the 4777 raster receive-buffer overrun packet (FF 10 xx xx xx xx).
    private int _rasterBufferOverrun;
    private readonly object _printClockSync = new();
    private Stopwatch? _activePrintClock;

    // FF03 01 01 is treated only as an experimental pacing signal. Its protocol
    // meaning is not verified for firmware V1.08.
    private readonly object _ff03ReadySync = new();
    private long _ff03ReadySequence;
    private TaskCompletionSource<long> _ff03ReadySignal =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private bool _notify1Enabled;
    private bool _disposed;

    public event Action<PrinterDevice>? DeviceSeen;
    public event Action<string>? Log;
    public event Action<string>? NotificationReceived;
    public event Action<string>? DeviceNameReceived;
    public event Action<string>? PrinterModelReceived;

    public bool IsConnected =>
        _device?.ConnectionStatus == BluetoothConnectionStatus.Connected;

    public string? PrinterName { get; private set; }

    public string? PrinterModel { get; private set; }

    public BluetoothLEDevice? ConnectedDevice => _device;

    public void StartScan()
    {
        ThrowIfDisposed();

        StopScan();

        lock (_discoveredDevicesSync)
        {
            _discoveredDevices.Clear();
        }

        _watcher = new BluetoothLEAdvertisementWatcher
        {
            ScanningMode = BluetoothLEScanningMode.Active,
            AllowExtendedAdvertisements = true
        };

        _watcher.Received += Watcher_Received;
        _watcher.Stopped += Watcher_Stopped;

        _watcher.Start();

        Log?.Invoke("Scanning for BLE advertisements...");
    }

    public void StopScan()
    {
        if (_watcher is null)
            return;

        _watcher.Received -= Watcher_Received;
        _watcher.Stopped -= Watcher_Stopped;

        if (_watcher.Status ==
            BluetoothLEAdvertisementWatcherStatus.Started)
        {
            _watcher.Stop();
        }

        _watcher = null;
    }

    private void Watcher_Stopped(
        BluetoothLEAdvertisementWatcher sender,
        BluetoothLEAdvertisementWatcherStoppedEventArgs args)
    {
        Log?.Invoke($"BLE scan stopped: {args.Error}");
    }

    private void Watcher_Received(
        BluetoothLEAdvertisementWatcher sender,
        BluetoothLEAdvertisementReceivedEventArgs args)
    {
        ulong address = args.BluetoothAddress;

        if (address == 0)
            return;

        // The local name is often carried by a separate scan response rather than
        // by the first advertisement packet, so read the raw AD structures too.
        string advertisedName = ExtractAdvertisedName(args.Advertisement);
        bool hasAdvertisedName = !string.IsNullOrWhiteSpace(advertisedName);

        string name = hasAdvertisedName
            ? advertisedName
            : address == CraftsCo4777Address
                ? CraftsCo4777BleName
                : $"BLE device — {FormatAddress(address)}";

        PrinterDevice item;
        bool nameChanged;

        lock (_discoveredDevicesSync)
        {
            if (_discoveredDevices.TryGetValue(address, out var existing))
            {
                // Never overwrite a real name with the address placeholder.
                nameChanged = hasAdvertisedName &&
                    !string.Equals(existing.Name, name, StringComparison.Ordinal);

                if (nameChanged)
                    existing.Name = name;

                existing.Rssi = args.RawSignalStrengthInDBm;
                item = existing;
            }
            else
            {
                item = new PrinterDevice
                {
                    BluetoothAddress = address,
                    Name = name,
                    Rssi = args.RawSignalStrengthInDBm
                };

                _discoveredDevices.Add(address, item);
                nameChanged = true;
            }
        }

        // Notify the UI again when a missing name has been resolved so the list
        // can replace the placeholder with the name the device actually advertises.
        if (nameChanged)
            DeviceSeen?.Invoke(item);
    }

    private void UpdateDiscoveredName(ulong address, string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return;

        PrinterDevice item;
        bool nameChanged;

        lock (_discoveredDevicesSync)
        {
            if (_discoveredDevices.TryGetValue(address, out var existing))
            {
                nameChanged = !string.Equals(
                    existing.Name, name, StringComparison.Ordinal);

                if (nameChanged)
                    existing.Name = name;

                item = existing;
            }
            else
            {
                item = new PrinterDevice
                {
                    BluetoothAddress = address,
                    Name = name
                };

                _discoveredDevices.Add(address, item);
                nameChanged = true;
            }
        }

        if (nameChanged)
            DeviceSeen?.Invoke(item);
    }

    private static string ExtractAdvertisedName(
        BluetoothLEAdvertisement advertisement)
    {
        string? completeName = CleanName(advertisement.LocalName);
        BluetoothLEAdvertisementDataSection? shortNameSection = null;

        foreach (var section in advertisement.DataSections)
        {
            if (section.DataType == CompleteLocalNameDataType)
            {
                string? name = DecodeNameSection(section);
                if (!string.IsNullOrWhiteSpace(name))
                    return name;
            }
            else if (section.DataType == ShortLocalNameDataType)
            {
                shortNameSection ??= section;
            }
        }

        if (!string.IsNullOrWhiteSpace(completeName))
            return completeName;

        return shortNameSection is null
            ? string.Empty
            : DecodeNameSection(shortNameSection) ?? string.Empty;
    }

    private static string? CleanName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        string cleaned = value.Trim('\0', ' ', '\uFFFD');

        return string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
    }

    private static string? DecodeNameSection(
        BluetoothLEAdvertisementDataSection section)
    {
        using var reader = DataReader.FromBuffer(section.Data);
        byte[] bytes = new byte[reader.UnconsumedBufferLength];

        if (bytes.Length == 0)
            return null;

        reader.ReadBytes(bytes);

        return CleanName(Encoding.UTF8.GetString(bytes));
    }

    private static string FormatAddress(ulong address)
    {
        string hex = address.ToString("X12");

        return string.Join(":",
            Enumerable.Range(0, 6)
                .Select(i => hex.Substring(i * 2, 2)));
    }

    public async Task ConnectAsync(PrinterDevice target)
    {
        ThrowIfDisposed();

        StopScan();
        await DisconnectAsync();

        PrinterName = null;
        PrinterModel = null;

        Log?.Invoke(
            $"Connecting to {target.Name} ({target.AddressText})...");

        _device =
            await BluetoothLEDevice.FromBluetoothAddressAsync(
                target.BluetoothAddress);

        if (_device is null)
        {
            throw new InvalidOperationException(
                "Windows could not open this BLE device.");
        }

        _device.ConnectionStatusChanged +=
            Device_ConnectionStatusChanged;

        Log?.Invoke(
            $"Windows connection status: {_device.ConnectionStatus}");

        LogBleLinkDiagnostics("CONNECTION");

        if (!IsConnected)
        {
            Log?.Invoke(
                "Waiting for Windows BLE connection...");
        }

        await DiscoverAsync();
    }


    private async Task DiscoverAsync()
    {
        if (_device is null)
            return;

        _characteristics.Clear();
        _notify1Enabled = false;

        var result = await _device.GetGattServicesAsync(
            BluetoothCacheMode.Uncached);

        if (result.Status != GattCommunicationStatus.Success)
        {
            throw new InvalidOperationException(
                $"GATT service discovery failed: {result.Status}");
        }

        Log?.Invoke(
            $"Discovered {result.Services.Count} primary GATT service(s).");

        foreach (var service in result.Services)
        {
            Log?.Invoke($"SERVICE  {service.Uuid}");

            var chars = await service.GetCharacteristicsAsync(
                BluetoothCacheMode.Uncached);

            if (chars.Status != GattCommunicationStatus.Success)
            {
                Log?.Invoke(
                    $"  Characteristic discovery failed: {chars.Status}");

                continue;
            }

            foreach (var ch in chars.Characteristics)
            {
                Log?.Invoke(
                    $"  CHAR    {ch.Uuid} [{ch.CharacteristicProperties}]");

                _characteristics[ch.Uuid] = ch;
            }
        }

        await EnableNotificationsAsync(NotifyId);
        await EnableNotificationsAsync(Notify3Id);

        await EnableNotificationsAsync(
            Guid.Parse("00002AF0-0000-1000-8000-00805F9B34FB"));

        await EnableNotificationsAsync(
            Guid.Parse("BEF8D6C9-9C21-4C9E-B632-BD58C1009F9F"));

        await EnableNotificationsAsync(
            Guid.Parse("49535343-1E4D-4BD9-BA61-23C647249616"));

        await EnableNotificationsAsync(
            Guid.Parse("49535343-ACA3-481C-91EC-D85E28A60318"));

        await TryReadDeviceNameAsync();

        LogWriteCapabilities();

        Log?.Invoke("GATT inspection complete.");

        await TryReadPrinterModelAsync();
        await TryReadPrinterStatusAsync();
    }

    public async Task<bool> RunImagePrintTestAsync(
        bool useFf03Pacing = false,
        bool useStoredZlib = false,
        byte[]? suppliedFrame = null,
        int feedBeforeDots = 0,
        int feedAfterDots = 0)
    {
        if (feedBeforeDots is < 0 or > 4096)
            throw new ArgumentOutOfRangeException(
                nameof(feedBeforeDots),
                "Feed before image must be between 0 and 4096 dots.");

        if (feedAfterDots is < 0 or > 4096)
            throw new ArgumentOutOfRangeException(
                nameof(feedAfterDots),
                "Feed after image must be between 0 and 4096 dots.");

        if (!IsConnected)
        {
            Log?.Invoke("IMAGE TEST: Printer is not connected.");
            return false;
        }

        if (!_characteristics.TryGetValue(WriteId, out var writeCh))
        {
            Log?.Invoke("IMAGE TEST: FF02 write channel not found.");
            return false;
        }

        if (!writeCh.CharacteristicProperties.HasFlag(
            GattCharacteristicProperties.WriteWithoutResponse))
        {
            Log?.Invoke(
                "IMAGE TEST: FF02 does not support WriteWithoutResponse.");

            return false;
        }

        await _requestLock.WaitAsync();

        try
        {
            lock (_printClockSync)
            {
                _activePrintClock = Stopwatch.StartNew();
            }

            Log?.Invoke("IMAGE TEST DIAGNOSTICS: timing clock started (T+0 ms).");
            long ff03SequenceAtPrintStart = GetFf03ReadySequence();
            Log?.Invoke(
                $"IMAGE TEST DIAGNOSTICS: FF03 exact 01 01 sequence at print start={ff03SequenceAtPrintStart}.");
            LogBleLinkDiagnostics("IMAGE TEST");
            Log?.Invoke(
                $"IMAGE TEST DIAGNOSTICS: FF02 properties={writeCh.CharacteristicProperties}; " +
                "write option=WriteWithoutResponse; chunk size=100 bytes.");
            Log?.Invoke(useFf03Pacing
                ? "IMAGE TEST TRANSFER MODE: experimental FF03 01 01 notification pacing; timeout=300 ms; fallback=40 ms fixed delay."
                : "IMAGE TEST TRANSFER MODE: baseline fixed 40 ms inter-chunk delay.");

            async Task<bool> SendAsync(
                byte[] data,
                string label)
            {
                using var writer = new DataWriter();
                writer.WriteBytes(data);

                long startedAt = GetPrintElapsedMilliseconds();
                var result = await writeCh.WriteValueWithResultAsync(
                    writer.DetachBuffer(),
                    GattWriteOption.WriteWithoutResponse);
                long completedAt = GetPrintElapsedMilliseconds();

                Log?.Invoke(
                    $"IMAGE TEST WRITE [{label}]: T+{startedAt}..{completedAt} ms; " +
                    $"duration={completedAt - startedAt} ms; bytes={data.Length}; " +
                    $"mode=WriteWithoutResponse; status={result.Status}.");

                return result.Status == GattCommunicationStatus.Success;
            }

            Log?.Invoke("========================================");
            Log?.Invoke("IMAGE PRINT TEST STARTED");
            Log?.Invoke("========================================");

            while (_printResponses.TryDequeue(out _)) { }
            Interlocked.Exchange(ref _rasterBufferOverrun, 0);

            byte[] frame = suppliedFrame ?? CraftsCoRasterEncoder.CreateTestFrame(useStoredZlib);
            if (frame.Length < 11 || frame[0] != 0x1F || frame[1] != 0x10)
                throw new ArgumentException(
                    "The supplied image frame is not a valid Crafts & Co raster frame.",
                    nameof(suppliedFrame));

            int frameWidthBytes = (frame[2] << 8) | frame[3];
            int frameHeightDots = (frame[4] << 8) | frame[5];

            if (frameWidthBytes != 48)
                throw new ArgumentException(
                    "Invalid 384-dot Crafts & Co 4777 raster frame.",
                    nameof(suppliedFrame));

            if (frameHeightDots is < 1 or > 8192)
                throw new ArgumentException(
                    "Invalid raster height.",
                    nameof(suppliedFrame));

            Log?.Invoke(useStoredZlib
                ? "IMAGE TEST ENCODER: stored ZLIB blocks (original baseline)."
                : suppliedFrame is null
                    ? "IMAGE TEST ENCODER: fixed-Huffman DEFLATE with a strict 1 KB window."
                    : "IMAGE PRINT: supplied image encoded as fixed-Huffman DEFLATE with a strict 1 KB window.");

            Log?.Invoke(
                $"IMAGE TEST: Frame size = {frame.Length} bytes.");
            Log?.Invoke(
                $"IMAGE TEST: Frame header = {Convert.ToHexString(frame.Take(Math.Min(10, frame.Length)).ToArray())}.");

            Log?.Invoke(
                $"IMAGE TEST: Width = {frameWidthBytes * 8} dots ({frameWidthBytes} bytes), height = {frameHeightDots} dots.");

            if (!await SendAsync(
                new byte[] { 0x10, 0xFF, 0xF1, 0x03 },
                "START JOB"))
            {
                return false;
            }

            await Task.Delay(300);

            if (!await SendAsync(
                new byte[12],
                "INITIALIZATION"))
            {
                return false;
            }

            await Task.Delay(500);

            if (feedBeforeDots > 0)
            {
                Log?.Invoke($"IMAGE TEST: Feeding {feedBeforeDots} dots before raster.");
                foreach (byte[] feedCommand in EscPosFeedCommandBuilder.BuildFeedCommands(feedBeforeDots))
                {
                    if (!await SendAsync(feedCommand, $"LABEL TOP OFFSET {feedBeforeDots} DOTS"))
                        return false;

                    await Task.Delay(40);
                }
            }

            const int ChunkSize = 100;

            int totalChunks =
                (frame.Length + ChunkSize - 1) / ChunkSize;

            Log?.Invoke(
                $"IMAGE TEST: Sending {totalChunks} raster chunks.");

            for (int offset = 0, chunk = 1;
                 offset < frame.Length;
                 offset += ChunkSize, chunk++)
            {
                if (Volatile.Read(ref _rasterBufferOverrun) != 0)
                {
                    Log?.Invoke(
                        $"IMAGE TEST: Aborting before chunk {chunk}; printer reported that raster data was discarded.");
                    break;
                }

                int length = Math.Min(
                    ChunkSize,
                    frame.Length - offset);

                byte[] packet = new byte[length];

                Array.Copy(
                    frame,
                    offset,
                    packet,
                    0,
                    length);

                // Snapshot the FF03 sequence immediately before this write. A
                // notification already received for an earlier chunk cannot
                // satisfy the wait for this chunk.
                long ff03SequenceBeforeWrite = useFf03Pacing
                    ? GetFf03ReadySequence()
                    : 0;

                long chunkStartedAt = GetPrintElapsedMilliseconds();

                if (!await SendAsync(
                    packet,
                    $"RASTER CHUNK {chunk}/{totalChunks} offset={offset}"))
                {
                    Log?.Invoke(
                        $"IMAGE TEST: Transfer stopped at chunk {chunk}.");

                    return false;
                }

                long chunkCompletedAt = GetPrintElapsedMilliseconds();
                Log?.Invoke(
                    $"IMAGE TEST CHUNK PACING: chunk={chunk}/{totalChunks}; " +
                    $"offset={offset}; length={length}; T+{chunkStartedAt}..{chunkCompletedAt} ms.");

                if (Volatile.Read(ref _rasterBufferOverrun) != 0)
                {
                    Log?.Invoke(
                        $"IMAGE TEST: Printer reported raster discard during chunk {chunk}; remaining raster data will not be sent.");
                    break;
                }

                if (chunk < totalChunks && useFf03Pacing)
                {
                    bool notificationReceived = await WaitForFf03ReadyAfterAsync(
                        ff03SequenceBeforeWrite,
                        TimeSpan.FromMilliseconds(300));

                    if (notificationReceived)
                    {
                        Log?.Invoke(
                            $"IMAGE TEST FF03 PACING: chunk {chunk}/{totalChunks} followed by a new exact FF03 01 01 event; continuing without fixed delay. " +
                            "This is an experimental correlation, not a confirmed protocol acknowledgement.");
                    }
                    else
                    {
                        useFf03Pacing = false;
                        Log?.Invoke(
                            $"IMAGE TEST FF03 PACING TIMEOUT after chunk {chunk}/{totalChunks}: no new exact FF03 01 01 event within 300 ms. " +
                            "Switching remaining transfer to baseline 40 ms fixed delay.");
                        await Task.Delay(40);
                    }
                }
                else if (chunk < totalChunks)
                {
                    await Task.Delay(40);
                }
            }

            bool rasterBufferOverrun =
                Volatile.Read(ref _rasterBufferOverrun) != 0;

            Log?.Invoke(
                rasterBufferOverrun
                    ? "IMAGE TEST: Raster transfer aborted because the printer reported a receive-buffer overrun."
                    : "IMAGE TEST: Raster data transfer completed.");

            if (!rasterBufferOverrun && feedAfterDots > 0)
            {
                Log?.Invoke($"IMAGE TEST: Feeding {feedAfterDots} dots after raster.");
                foreach (byte[] feedCommand in EscPosFeedCommandBuilder.BuildFeedCommands(feedAfterDots))
                {
                    if (!await SendAsync(feedCommand, $"LABEL AFTER-PRINT ADVANCE {feedAfterDots} DOTS"))
                        return false;

                    await Task.Delay(40);
                }
            }

            await Task.Delay(rasterBufferOverrun ? 250 : 1500);

            if (!await SendAsync(
                new byte[] { 0x10, 0xFF, 0xF1, 0x45 },
                "STOP JOB"))
            {
                return false;
            }

            // The BLE write result only confirms that Windows accepted the
            // writes. Observe printer notifications after STOP before deciding
            // whether the printer reported an error or an acknowledgement.
            await Task.Delay(1200);

            bool printerError = false;
            bool printerAcknowledged = false;
            while (_printResponses.TryDequeue(out byte[]? response))
            {
                string responseHex = Convert.ToHexString(response);
                string responseText = Encoding.ASCII.GetString(response);
                Log?.Invoke(
                    $"IMAGE TEST PRINTER RESPONSE: HEX={responseHex}, ASCII={EscapeForLog(responseText)}.");

                if (response.Length == 6 &&
                    response[0] == 0xFF &&
                    response[1] == 0x10)
                {
                    printerError = true;
                    Log?.Invoke(
                        "IMAGE TEST PRINTER ERROR: FF 10 receive-buffer overrun; printer discarded raster data.");
                    continue;
                }

                if (responseText.StartsWith("ER", StringComparison.OrdinalIgnoreCase) ||
                    (response.Length > 0 && response[0] == 0xFF))
                {
                    printerError = true;
                    Log?.Invoke(
                        "IMAGE TEST PRINTER ERROR: printer returned an error notification.");
                    continue;
                }

                if ((response.Length > 0 && response[0] == 0xAA) ||
                    responseText.StartsWith("OK", StringComparison.OrdinalIgnoreCase))
                {
                    printerAcknowledged = true;
                    Log?.Invoke(
                        "IMAGE TEST: recognized printer completion acknowledgement.");
                }
            }

            Log?.Invoke("========================================");
            if (rasterBufferOverrun || printerError)
            {
                Log?.Invoke("IMAGE TEST: Printer reported an error; print is NOT reported as successful.");
                Log?.Invoke("========================================");
                return false;
            }

            if (!printerAcknowledged)
            {
                Log?.Invoke(
                    "IMAGE TEST: No recognized final AA/OK acknowledgement after STOP. BLE writes completed, but printer-side success is unconfirmed.");
                Log?.Invoke("========================================");
                return false;
            }

            long ff03EventsDuringPrint =
                GetFf03ReadySequence() - ff03SequenceAtPrintStart;
            Log?.Invoke(
                $"IMAGE TEST DIAGNOSTICS: exact FF03 01 01 events during print={ff03EventsDuringPrint}.");
            Log?.Invoke("IMAGE TEST: Printer acknowledged job completion (AA/OK). Visual print quality still requires inspection.");
            Log?.Invoke("========================================");
            return true;
        }
        catch (Exception ex)
        {
            Log?.Invoke(
                $"IMAGE TEST ERROR: {ex.Message}");

            return false;
        }
        finally
        {
            lock (_printClockSync)
            {
                if (_activePrintClock is not null)
                {
                    Log?.Invoke(
                        $"IMAGE TEST DIAGNOSTICS: elapsed={_activePrintClock.ElapsedMilliseconds} ms.");
                    _activePrintClock.Stop();
                    _activePrintClock = null;
                }
            }

            _requestLock.Release();
        }
    }


    private async Task EnableNotificationsAsync(Guid id)
    {
        if (!_characteristics.TryGetValue(id, out var ch))
        {
            Log?.Invoke(
                $"NOTIFY SKIPPED {id}: characteristic not found.");

            return;
        }

        var properties = ch.CharacteristicProperties;

        bool supportsNotify =
            properties.HasFlag(GattCharacteristicProperties.Notify);

        bool supportsIndicate =
            properties.HasFlag(GattCharacteristicProperties.Indicate);

        if (!supportsNotify && !supportsIndicate)
        {
            Log?.Invoke(
                $"NOTIFY SKIPPED {id}: unsupported properties [{properties}].");

            return;
        }

        ch.ValueChanged -= Characteristic_ValueChanged;
        ch.ValueChanged += Characteristic_ValueChanged;

        var mode = supportsNotify
            ? GattClientCharacteristicConfigurationDescriptorValue.Notify
            : GattClientCharacteristicConfigurationDescriptorValue.Indicate;

        try
        {
            Log?.Invoke($"Enabling notifications: {id} ({mode})");

            var status =
                await ch.WriteClientCharacteristicConfigurationDescriptorAsync(mode);

            Log?.Invoke($"Notifications {id}: {status}");

            if (id == NotifyId)
            {
                _notify1Enabled =
                    status == GattCommunicationStatus.Success;
            }
        }
        catch (Exception ex)
        {
            Log?.Invoke(
                $"NOTIFY ERROR {id}: {ex.Message}");
        }
    }

    private async Task TryReadDeviceNameAsync()
    {
        if (!_characteristics.TryGetValue(DeviceNameId, out var ch))
        {
            Log?.Invoke(
                "GAP Device Name characteristic not found.");

            return;
        }

        if (!ch.CharacteristicProperties.HasFlag(
            GattCharacteristicProperties.Read))
        {
            Log?.Invoke(
                "GAP Device Name does not support reading.");

            return;
        }

        try
        {
            var read = await ch.ReadValueAsync(
                BluetoothCacheMode.Uncached);

            if (read.Status != GattCommunicationStatus.Success)
            {
                Log?.Invoke(
                    $"Device name read failed: {read.Status}");

                return;
            }

            using var reader = DataReader.FromBuffer(read.Value);

            byte[] bytes = new byte[reader.UnconsumedBufferLength];

            reader.ReadBytes(bytes);

            Log?.Invoke(
                $"GAP DEVICE NAME RAW: {Convert.ToHexString(bytes)}");

            string decodedName = Encoding.UTF8
                .GetString(bytes)
                .Trim('\0', ' ', '\uFFFD');

            PrinterName =
                _device?.BluetoothAddress == CraftsCo4777Address
                    ? "CRAFTS&CO|4777_BLE"
                    : decodedName;

            Log?.Invoke($"GAP device name: {PrinterName}");

            // The advertised name can be missing or shortened; the GAP read is
            // authoritative, so push it back into the discovered device list.
            if (_device is not null)
                UpdateDiscoveredName(_device.BluetoothAddress, PrinterName);

            DeviceNameReceived?.Invoke(PrinterName);
        }
        catch (Exception ex)
        {
            Log?.Invoke(
                $"GAP Device Name read error: {ex.Message}");
        }
    }

    private async Task TryReadPrinterModelAsync()
    {
        Log?.Invoke(
            "MODEL REQUEST: sending 10 FF 20 F0 (Crafts&Co 4777 model query).");

        byte[]? response = await SendFf02RequestAsync(
            ReadModelCommand,
            "MODEL REQUEST");

        if (response is null || response.Length == 0)
            return;

        bool printable = response.All(
            b => b >= 0x20 && b <= 0x7E);

        if (!printable)
        {
            Log?.Invoke(
                $"MODEL RESPONSE: non-printable data: " +
                $"{Convert.ToHexString(response)}");

            return;
        }

        string model = Encoding.ASCII
            .GetString(response)
            .Trim('\0', '\r', '\n', ' ');

        if (string.IsNullOrWhiteSpace(model))
        {
            Log?.Invoke("MODEL RESPONSE: empty model name.");
            return;
        }

        PrinterModel = model;

        Log?.Invoke($"PRINTER MODEL: {PrinterModel}");

        string advertisedName = PrinterName ?? string.Empty;
        string firmwareVariant =
            advertisedName.StartsWith("CRAFTS&CO_4777", StringComparison.OrdinalIgnoreCase)
                ? "AIYIN"
                : model.StartsWith("D1_LJ20C_", StringComparison.OrdinalIgnoreCase)
                    ? "Lujiang"
                    : advertisedName.StartsWith("CRAFTS&CO|4777", StringComparison.OrdinalIgnoreCase)
                        ? "legacy compressed raster"
                        : "unresolved";

        Log?.Invoke(
            $"CRAFTS&CO 4777 FIRMWARE PROFILE INFERENCE: {firmwareVariant}. " +
            "This is selected from advertisement/model text; V1.08 hardware confirmation is still pending.");

        PrinterModelReceived?.Invoke(PrinterModel);
    }

    private async Task TryReadPrinterStatusAsync()
    {
        Log?.Invoke(
            "STATUS REQUEST: sending 10 FF 40 to FF02.");

        byte[]? response = await SendFf02RequestAsync(
            ReadStatusCommand,
            "STATUS REQUEST");

        if (response is null || response.Length == 0)
            return;

        if (response.Length != 1)
        {
            Log?.Invoke(
                $"STATUS RESPONSE: unexpected length {response.Length}; " +
                $"raw data: {Convert.ToHexString(response)}");

            return;
        }

        byte status = response[0];

        Log?.Invoke(
            $"PRINTER STATUS RAW: 0x{status:X2} " +
            $"(binary {Convert.ToString(status, 2).PadLeft(8, '0')}).");

        bool hasReferenceFatalBits = (status & 0x56) != 0;

        Log?.Invoke(
            hasReferenceFatalBits
                ? $"STATUS NOTE: bits matching reference fatal mask 0x56 " +
                  $"are set (status & 0x56 = 0x{status & 0x56:X2})."
                : "STATUS NOTE: no bits from reference fatal mask 0x56 are set.");

        Log?.Invoke(
            "STATUS RESPONSE captured. Individual status-bit meanings " +
            "are not yet verified for firmware V1.08.");
    }

    private async Task<byte[]?> SendFf02RequestAsync(
        byte[] command,
        string requestLabel)
    {
        if (!IsConnected)
        {
            Log?.Invoke(
                $"{requestLabel}: printer is not connected.");

            return null;
        }

        if (!_notify1Enabled)
        {
            Log?.Invoke(
                $"{requestLabel}: FF01 notifications are not enabled.");

            return null;
        }

        if (!_characteristics.TryGetValue(WriteId, out var writeCh))
        {
            Log?.Invoke(
                $"{requestLabel}: FF02 characteristic not found.");

            return null;
        }

        var properties = writeCh.CharacteristicProperties;

        if (!properties.HasFlag(
            GattCharacteristicProperties.WriteWithoutResponse))
        {
            Log?.Invoke(
                $"{requestLabel}: FF02 does not support WriteWithoutResponse.");

            return null;
        }

        await _requestLock.WaitAsync();

        try
        {
            var responseSource =
                new TaskCompletionSource<byte[]>(
                    TaskCreationOptions.RunContinuationsAsynchronously);

            lock (_responseSync)
            {
                _pendingResponse = responseSource;
                _requestActive = true;
                _activeRequestLabel = requestLabel;
            }

            Log?.Invoke(
                $"{requestLabel}: TX {Convert.ToHexString(command)} to FF02.");

            using var writer = new DataWriter();

            writer.WriteBytes(command);

            var writeResult = await writeCh.WriteValueWithResultAsync(
                writer.DetachBuffer(),
                GattWriteOption.WriteWithoutResponse);

            Log?.Invoke(
                $"{requestLabel}: FF02 write status: {writeResult.Status}");

            if (writeResult.Status != GattCommunicationStatus.Success)
            {
                Log?.Invoke(
                    $"{requestLabel}: command write failed.");

                return null;
            }

            Log?.Invoke(
                $"{requestLabel}: waiting up to 5 seconds for FF01.");

            byte[] response = await responseSource.Task.WaitAsync(
                TimeSpan.FromSeconds(5));

            Log?.Invoke(
                $"{requestLabel}: RX {Convert.ToHexString(response)} " +
                $"({response.Length} bytes).");

            return response;
        }
        catch (TimeoutException)
        {
            Log?.Invoke(
                $"{requestLabel}: timeout; no FF01 response within 5 seconds.");

            return null;
        }
        catch (Exception ex)
        {
            Log?.Invoke(
                $"{requestLabel}: ERROR: {ex.Message}");

            return null;
        }
        finally
        {
            lock (_responseSync)
            {
                _pendingResponse = null;
                _requestActive = false;
                _activeRequestLabel = string.Empty;
            }

            _requestLock.Release();
        }
    }

    public async Task<byte[]?> ReadCharacteristicAsync(Guid id)
    {
        if (!IsConnected)
            throw new InvalidOperationException(
                "Printer is not connected.");

        if (!_characteristics.TryGetValue(id, out var ch))
            throw new InvalidOperationException(
                $"Characteristic {id} was not discovered.");

        if (!ch.CharacteristicProperties.HasFlag(
            GattCharacteristicProperties.Read))
        {
            throw new InvalidOperationException(
                $"Characteristic {id} does not support reading.");
        }

        var result = await ch.ReadValueAsync(
            BluetoothCacheMode.Uncached);

        if (result.Status != GattCommunicationStatus.Success)
        {
            Log?.Invoke(
                $"READ {id}: {result.Status}");

            return null;
        }

        using var reader = DataReader.FromBuffer(result.Value);

        byte[] bytes = new byte[reader.UnconsumedBufferLength];

        reader.ReadBytes(bytes);

        Log?.Invoke(
            $"READ {id}: {Convert.ToHexString(bytes)}");

        return bytes;
    }

    private long GetFf03ReadySequence()
    {
        lock (_ff03ReadySync)
        {
            return _ff03ReadySequence;
        }
    }

    private async Task<bool> WaitForFf03ReadyAfterAsync(
        long sequenceBeforeWrite,
        TimeSpan timeout)
    {
        Task<long> signalTask;

        lock (_ff03ReadySync)
        {
            if (_ff03ReadySequence > sequenceBeforeWrite)
                return true;

            signalTask = _ff03ReadySignal.Task;
        }

        try
        {
            long receivedSequence = await signalTask.WaitAsync(timeout);
            return receivedSequence > sequenceBeforeWrite;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private long GetPrintElapsedMilliseconds()
    {
        lock (_printClockSync)
        {
            return _activePrintClock?.ElapsedMilliseconds ?? -1;
        }
    }

    private string GetPrintTimestamp()
    {
        lock (_printClockSync)
        {
            return _activePrintClock is null
                ? "T+N/A (outside image test)"
                : $"T+{_activePrintClock.ElapsedMilliseconds} ms";
        }
    }

    private void LogBleLinkDiagnostics(string context)
    {
        if (_device is null)
        {
            Log?.Invoke($"{context} BLE LINK: device object unavailable.");
            return;
        }

        // BluetoothLEDevice does not expose GattSession as an instance property
        // in the Windows SDK targeted by this project. Keep this diagnostic
        // limited to APIs available on BluetoothLEDevice and the discovered
        // characteristic; do not infer an ATT MTU from the device object.
        string writeProperties = _characteristics.TryGetValue(WriteId, out var writeCh)
            ? writeCh.CharacteristicProperties.ToString()
            : "not discovered";

        Log?.Invoke(
            $"{context} BLE LINK: connection={_device.ConnectionStatus}; " +
            $"FF02 properties={writeProperties}; " +
            "negotiated ATT MTU not exposed by this diagnostic path.");
    }

    private static string EscapeForLog(string value) =>
        value.Replace("\r", "\\r", StringComparison.Ordinal)
             .Replace("\n", "\\n", StringComparison.Ordinal);

    private void Characteristic_ValueChanged(
        GattCharacteristic sender,
        GattValueChangedEventArgs args)
    {
        using var reader = DataReader.FromBuffer(
            args.CharacteristicValue);

        byte[] bytes = new byte[reader.UnconsumedBufferLength];

        reader.ReadBytes(bytes);

        string hex = Convert.ToHexString(bytes);

        string packetDescription =
            $"NOTIFY RX [{sender.Uuid}] " +
            $"{GetPrintTimestamp()} " +
            $"Length={bytes.Length} " +
            $"Hex={hex}";

        Log?.Invoke(packetDescription);

        NotificationReceived?.Invoke(
            $"{sender.Uuid}: {hex}");

        bool requestActive;
        string requestLabel;

        lock (_responseSync)
        {
            requestActive = _requestActive;
            requestLabel = _activeRequestLabel;
        }

        if (requestActive)
        {
            if (sender.Uuid == NotifyId)
            {
                Log?.Invoke(
                    $"{requestLabel}: FF01 response notification received.");
            }
            else
            {
                Log?.Invoke(
                    $"{requestLabel}: unrelated notification on " +
                    $"{sender.Uuid}; ignored for request response.");
            }
        }

        if (sender.Uuid == NotifyId)
        {
            if (bytes.Length == 6 &&
                bytes[0] == 0xFF &&
                bytes[1] == 0x10)
            {
                Interlocked.Exchange(ref _rasterBufferOverrun, 1);
                Log?.Invoke(
                    "PRINTER RECEIVE-BUFFER OVERRUN: FF01 reported FF 10 with a six-byte payload. " +
                    "The printer discarded raster data; the active image transfer will abort.");
            }

            _printResponses.Enqueue(bytes.ToArray());

            TaskCompletionSource<byte[]>? pending;

            lock (_responseSync)
            {
                pending = _pendingResponse;
            }

            pending?.TrySetResult(bytes);
        }

        if (sender.Uuid == Notify3Id && bytes.Length >= 2)
        {
            switch (bytes[0])
            {
                case 0x01:
                    Log?.Invoke(
                        $"FF03 EVENT: 0x01, value={bytes[1]}. " +
                        "Raw event retained; meaning not verified for firmware V1.08.");

                    // Only the exact observed 01 01 packet is used by the
                    // optional experimental pacing mode. Other 01 xx events
                    // remain diagnostic-only.
                    if (bytes.Length == 2 && bytes[1] == 0x01)
                    {
                        TaskCompletionSource<long> signal;
                        long sequence;

                        lock (_ff03ReadySync)
                        {
                            sequence = ++_ff03ReadySequence;
                            signal = _ff03ReadySignal;
                            _ff03ReadySignal = new TaskCompletionSource<long>(
                                TaskCreationOptions.RunContinuationsAsynchronously);
                        }

                        Log?.Invoke(
                            $"FF03 PACING SIGNAL: exact 01 01 event sequence={sequence}; {GetPrintTimestamp()}.");
                        signal.TrySetResult(sequence);
                    }

                    break;

                case 0x02:
                    Log?.Invoke(
                        $"FF03 EVENT: 0x02, raw value={bytes[1]} " +
                        $"(0x{bytes[1]:X2}), trailing bytes: " +
                        $"{Convert.ToHexString(bytes.Skip(2).ToArray())}. " +
                        "Raw event retained; meaning not verified for firmware V1.08.");

                    break;

                default:
                    Log?.Invoke(
                        $"FF03 UNKNOWN EVENT: {hex}");

                    break;
            }
        }
    }

    private void Device_ConnectionStatusChanged(
        BluetoothLEDevice sender,
        object args)
    {
        Log?.Invoke(
            $"Connection status changed: {sender.ConnectionStatus}");
    }

    public async Task DisconnectAsync()
    {
        if (_device is null)
            return;

        lock (_responseSync)
        {
            _pendingResponse?.TrySetException(
                new InvalidOperationException(
                    "Printer disconnected."));

            _pendingResponse = null;
            _requestActive = false;
            _activeRequestLabel = string.Empty;
        }

        foreach (var ch in _characteristics.Values)
        {
            ch.ValueChanged -= Characteristic_ValueChanged;

            var properties = ch.CharacteristicProperties;

            if (properties.HasFlag(GattCharacteristicProperties.Notify) ||
                properties.HasFlag(GattCharacteristicProperties.Indicate))
            {
                try
                {
                    await ch.WriteClientCharacteristicConfigurationDescriptorAsync(
                        GattClientCharacteristicConfigurationDescriptorValue.None);
                }
                catch (Exception ex)
                {
                    Log?.Invoke(
                        $"Notification cleanup warning: {ex.Message}");
                }
            }
        }

        _characteristics.Clear();
        _notify1Enabled = false;

        _device.ConnectionStatusChanged -=
            Device_ConnectionStatusChanged;

        _device.Dispose();
        _device = null;

        Log?.Invoke("Disconnected.");
    }

    public async Task<bool> RunPrintHandshakeTestAsync()
    {
        return await RunPrintControlTestAsync();
    }

    public async Task<bool> RunPrintControlTestAsync()
    {
        if (!IsConnected)
        {
            Log?.Invoke("PRINT TEST: Printer is not connected.");
            return false;
        }

        if (!_characteristics.TryGetValue(WriteId, out var writeCh))
        {
            Log?.Invoke("PRINT TEST: FF02 characteristic not found.");
            return false;
        }

        if (!writeCh.CharacteristicProperties.HasFlag(
            GattCharacteristicProperties.WriteWithoutResponse))
        {
            Log?.Invoke("PRINT TEST: FF02 does not support WriteWithoutResponse.");
            return false;
        }

        await _requestLock.WaitAsync();

        try
        {
            async Task<bool> SendAsync(byte[] data, string description)
            {
                using var writer = new DataWriter();
                writer.WriteBytes(data);

                var result = await writeCh.WriteValueWithResultAsync(
                    writer.DetachBuffer(),
                    GattWriteOption.WriteWithoutResponse);

                Log?.Invoke(
                    $"PRINT TEST: {description}: {Convert.ToHexString(data)} " +
                    $"— {result.Status}");

                return result.Status == GattCommunicationStatus.Success;
            }

            Log?.Invoke("PRINT TEST: Starting control-only test.");

            if (!await SendAsync(
                new byte[] { 0x10, 0xFF, 0xF1, 0x03 },
                "START JOB"))
                return false;

            await Task.Delay(250);

            if (!await SendAsync(
                new byte[12],
                "WAKE UP"))
                return false;

            await Task.Delay(500);

            if (!await SendAsync(
                new byte[] { 0x10, 0xFF, 0xF1, 0x45 },
                "STOP JOB"))
                return false;

            Log?.Invoke(
                "PRINT TEST: All three control commands were accepted by Windows.");

            return true;
        }
        catch (Exception ex)
        {
            Log?.Invoke($"PRINT TEST ERROR: {ex.Message}");
            return false;
        }
        finally
        {
            _requestLock.Release();
        }
    }

    public async Task<bool> RunPaperFeedTestAsync()
    {
        if (!IsConnected)
        {
            Log?.Invoke("FEED TEST: Printer is not connected.");
            return false;
        }

        if (!_characteristics.TryGetValue(WriteId, out var writeCh))
        {
            Log?.Invoke("FEED TEST: FF02 write channel not found.");
            return false;
        }

        if (!writeCh.CharacteristicProperties.HasFlag(
            GattCharacteristicProperties.WriteWithoutResponse))
        {
            Log?.Invoke(
                "FEED TEST: FF02 does not support WriteWithoutResponse.");
            return false;
        }

        await _requestLock.WaitAsync();

        try
        {
            async Task<bool> SendAsync(byte[] data, string label)
            {
                Log?.Invoke(
                    $"FEED TEST TX [{label}]: {Convert.ToHexString(data)}");

                using var writer = new DataWriter();
                writer.WriteBytes(data);

                var result = await writeCh.WriteValueWithResultAsync(
                    writer.DetachBuffer(),
                    GattWriteOption.WriteWithoutResponse);

                Log?.Invoke(
                    $"FEED TEST [{label}]: {result.Status}");

                return result.Status == GattCommunicationStatus.Success;
            }

            Log?.Invoke("========================================");
            Log?.Invoke("PAPER FEED TEST STARTED");
            Log?.Invoke("========================================");

            if (!await SendAsync(
                new byte[] { 0x10, 0xFF, 0xF1, 0x03 },
                "START JOB"))
            {
                return false;
            }

            await Task.Delay(300);

            if (!await SendAsync(
                new byte[12],
                "INITIALIZATION"))
            {
                return false;
            }

            await Task.Delay(500);

            if (!await SendAsync(
                new byte[] { 0x1B, 0x4A, 0x50 },
                "FEED 80 DOTS"))
            {
                return false;
            }

            Log?.Invoke(
                "FEED TEST: Waiting for the printer to respond...");

            await Task.Delay(1500);

            if (!await SendAsync(
                new byte[] { 0x10, 0xFF, 0xF1, 0x45 },
                "STOP JOB"))
            {
                return false;
            }

            Log?.Invoke("========================================");
            Log?.Invoke(
                "FEED TEST: All commands accepted by Windows.");
            Log?.Invoke("========================================");

            return true;
        }
        catch (Exception ex)
        {
            Log?.Invoke($"FEED TEST ERROR: {ex.Message}");
            return false;
        }
        finally
        {
            _requestLock.Release();
        }
    }

    private void LogWriteCapabilities()
    {
        foreach (var ch in _characteristics.Values)
        {
            var p = ch.CharacteristicProperties;

            if (p.HasFlag(GattCharacteristicProperties.Write) ||
                p.HasFlag(GattCharacteristicProperties.WriteWithoutResponse))
            {
                Log?.Invoke(
                    $"WRITE CHANNEL {ch.Uuid}: [{p}]");
            }
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        StopScan();

        lock (_responseSync)
        {
            _pendingResponse?.TrySetException(
                new ObjectDisposedException(
                    nameof(BlePrinterService)));

            _pendingResponse = null;
            _requestActive = false;
            _activeRequestLabel = string.Empty;
        }

        foreach (var ch in _characteristics.Values)
            ch.ValueChanged -= Characteristic_ValueChanged;

        _characteristics.Clear();

        if (_device is not null)
        {
            _device.ConnectionStatusChanged -=
                Device_ConnectionStatusChanged;

            _device.Dispose();
            _device = null;
        }

        _disposed = true;
    }
}
