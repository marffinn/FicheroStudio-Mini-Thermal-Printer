
using System;
using System.Collections.Generic;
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
        { 0x10, 0xFF, 0x00, 0xE0 };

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

    public async Task<bool> RunImagePrintTestAsync()
    {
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
            async Task<bool> SendAsync(
                byte[] data,
                string label)
            {
                using var writer = new DataWriter();

                writer.WriteBytes(data);

                var result = await writeCh.WriteValueWithResultAsync(
                    writer.DetachBuffer(),
                    GattWriteOption.WriteWithoutResponse);

                Log?.Invoke(
                    $"IMAGE TEST [{label}]: {result.Status}");

                return result.Status ==
                    GattCommunicationStatus.Success;
            }

            Log?.Invoke("========================================");
            Log?.Invoke("IMAGE PRINT TEST STARTED");
            Log?.Invoke("========================================");

            byte[] frame = CraftsCoRasterEncoder.CreateTestFrame();

            Log?.Invoke(
                $"IMAGE TEST: Frame size = {frame.Length} bytes.");

            Log?.Invoke(
                "IMAGE TEST: Width = 384 dots, height = 260 dots.");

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

            const int ChunkSize = 100;

            int totalChunks =
                (frame.Length + ChunkSize - 1) / ChunkSize;

            Log?.Invoke(
                $"IMAGE TEST: Sending {totalChunks} raster chunks.");

            for (int offset = 0, chunk = 1;
                 offset < frame.Length;
                 offset += ChunkSize, chunk++)
            {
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

                if (!await SendAsync(
                    packet,
                    $"RASTER CHUNK {chunk}/{totalChunks}"))
                {
                    Log?.Invoke(
                        $"IMAGE TEST: Transfer stopped at chunk {chunk}.");

                    return false;
                }

                await Task.Delay(40);
            }

            Log?.Invoke(
                "IMAGE TEST: Raster data transfer completed.");

            await Task.Delay(1500);

            if (!await SendAsync(
                new byte[] { 0x10, 0xFF, 0xF1, 0x45 },
                "STOP JOB"))
            {
                return false;
            }

            Log?.Invoke("========================================");
            Log?.Invoke(
                "IMAGE TEST: All raster data sent successfully.");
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
            "MODEL REQUEST: using confirmed command 10 FF 00 E0.");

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
                        "Currently interpreted as flow-control credits.");

                    break;

                case 0x02:
                    Log?.Invoke(
                        $"FF03 EVENT: 0x02, raw value={bytes[1]} " +
                        $"(0x{bytes[1]:X2}), trailing bytes: " +
                        $"{Convert.ToHexString(bytes.Skip(2).ToArray())}. " +
                        "Currently interpreted as a battery event.");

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
