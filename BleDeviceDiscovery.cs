using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

namespace FicheroStudio;

/// <summary>
/// BLE discovery helper. Devices without an advertised name remain visible using
/// their Bluetooth address. After connecting, the helper reads GAP Device Name
/// (Generic Access service 0x1800, characteristic 0x2A00) and updates the item.
/// </summary>
public sealed class BleDeviceDiscovery : IDisposable
{
    // Confirmed from this printer's Bluetooth LE Explorer export.
    public const ulong CraftsCo4777BluetoothAddress = 0x5E55090B0352;
    public const string CraftsCo4777BleName = "CRAFTS&CO|4777_BLE";

    private static readonly Guid GenericAccessService =
        new("00001800-0000-1000-8000-00805F9B34FB");
    private static readonly Guid DeviceNameCharacteristic =
        new("00002A00-0000-1000-8000-00805F9B34FB");
    private static readonly Guid PrinterAdvertisedService =
        new("E7810A71-73AE-499D-8C15-FAA9AEF0C3F2");

    private readonly BluetoothLEAdvertisementWatcher _watcher;
    private readonly SynchronizationContext? _uiContext;
    private bool _disposed;

    public ObservableCollection<BleDeviceItem> Devices { get; } = new();
    public event Action<string>? Log;

    public BleDeviceDiscovery()
    {
        _uiContext = SynchronizationContext.Current;
        _watcher = new BluetoothLEAdvertisementWatcher
        {
            ScanningMode = BluetoothLEScanningMode.Active,
            AllowExtendedAdvertisements = true
        };
        _watcher.Received += OnAdvertisementReceived;
        _watcher.Stopped += (_, args) => WriteLog($"BLE scan stopped: {args.Error}");
    }

    public void StartScan()
    {
        ThrowIfDisposed();
        if (_watcher.Status == BluetoothLEAdvertisementWatcherStatus.Started)
            return;

        Devices.Clear();
        _watcher.Start();
        WriteLog("Scanning for BLE advertisements (active scan)...");
    }

    public void StopScan()
    {
        if (_disposed) return;
        if (_watcher.Status == BluetoothLEAdvertisementWatcherStatus.Started)
            _watcher.Stop();
    }

    private void OnAdvertisementReceived(BluetoothLEAdvertisementWatcher sender,
        BluetoothLEAdvertisementReceivedEventArgs args)
    {
        ulong address = args.BluetoothAddress;
        string addressText = FormatAddress(address);
        string advertisedName = args.Advertisement.LocalName?.Trim() ?? string.Empty;
        bool hasPrinterService = args.Advertisement.ServiceUuids.Contains(PrinterAdvertisedService);
        bool isKnownAddress = address == CraftsCo4777BluetoothAddress;

        string initialName = isKnownAddress
            ? CraftsCo4777BleName
            : !string.IsNullOrWhiteSpace(advertisedName)
                ? advertisedName
                : $"BLE device — {addressText}";

        UpsertDevice(address, addressText, initialName,
            isKnownAddress || hasPrinterService || advertisedName.Contains("CRAFTS&CO|4777", StringComparison.OrdinalIgnoreCase),
            hasPrinterService);
    }

    private void UpsertDevice(ulong address, string addressText, string name,
        bool isPrinter, bool hasPrinterService)
    {
        RunOnUi(() =>
        {
            var existing = Devices.FirstOrDefault(x => x.BluetoothAddress == address);
            if (existing is null)
            {
                Devices.Add(new BleDeviceItem(address, addressText, name, isPrinter, hasPrinterService));
                return;
            }

            // Never replace a resolved GAP name with a blank advertisement name.
            if (!string.IsNullOrWhiteSpace(name) && !name.StartsWith("BLE device —", StringComparison.Ordinal))
                existing.Name = name;
            existing.IsPrinter |= isPrinter;
            existing.HasPrinterAdvertisedService |= hasPrinterService;
        });
    }

    /// <summary>
    /// Connects to the selected BLE address, reads the GAP Device Name characteristic,
    /// and updates the matching list item. Returns the live BluetoothLEDevice; caller
    /// owns it and must Dispose() it when finished.
    /// </summary>
    public async Task<BluetoothLEDevice> ConnectAndResolveNameAsync(BleDeviceItem item)
    {
        ThrowIfDisposed();
        WriteLog($"Connecting to {item.Name} ({item.AddressText})...");

        BluetoothLEDevice? device = await BluetoothLEDevice.FromBluetoothAddressAsync(item.BluetoothAddress);
        if (device is null)
            throw new InvalidOperationException("Windows could not create a BLE device connection. Check that the printer is powered on and in range.");

        try
        {
            item.Name = !string.IsNullOrWhiteSpace(device.Name) ? device.Name : item.Name;
            WriteLog($"Connected. Windows device name: {(string.IsNullOrWhiteSpace(device.Name) ? "(not advertised)" : device.Name)}");

            GattDeviceServicesResult services = await device.GetGattServicesForUuidAsync(
                GenericAccessService, BluetoothCacheMode.Uncached);
            if (services.Status != GattCommunicationStatus.Success || services.Services.Count == 0)
            {
                WriteLog($"GAP service read unavailable: {services.Status}");
                return device;
            }

            using GattDeviceService gap = services.Services[0];
            GattCharacteristicsResult characteristics = await gap.GetCharacteristicsForUuidAsync(
                DeviceNameCharacteristic, BluetoothCacheMode.Uncached);
            if (characteristics.Status != GattCommunicationStatus.Success || characteristics.Characteristics.Count == 0)
            {
                WriteLog($"GAP Device Name characteristic unavailable: {characteristics.Status}");
                return device;
            }

            GattCharacteristic nameCharacteristic = characteristics.Characteristics[0];
            GattReadResult read = await nameCharacteristic.ReadValueAsync(BluetoothCacheMode.Uncached);
            if (read.Status == GattCommunicationStatus.Success)
            {
                using DataReader reader = DataReader.FromBuffer(read.Value);
                byte[] bytes = new byte[reader.UnconsumedBufferLength];
                reader.ReadBytes(bytes);
                string gapName = System.Text.Encoding.UTF8.GetString(bytes).TrimEnd('\0', ' ', '\r', '\n');
                if (!string.IsNullOrWhiteSpace(gapName))
                {
                    item.Name = gapName;
                    item.IsPrinter |= gapName.Contains("CRAFTS&CO|4777", StringComparison.OrdinalIgnoreCase);
                    WriteLog($"GAP device name: {gapName}");
                }
            }
            else
            {
                WriteLog($"GAP Device Name read failed: {read.Status}");
            }

            return device;
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }

    private void WriteLog(string message)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        RunOnUi(() => Log?.Invoke(line));
    }

    private void RunOnUi(Action action)
    {
        if (_uiContext is null || SynchronizationContext.Current == _uiContext)
            action();
        else
            _uiContext.Post(_ => action(), null);
    }

    public static string FormatAddress(ulong address)
    {
        string hex = address.ToString("X12", CultureInfo.InvariantCulture);
        return string.Join(":", Enumerable.Range(0, 6).Select(i => hex.Substring(i * 2, 2)));
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _watcher.Received -= OnAdvertisementReceived;
        if (_watcher.Status == BluetoothLEAdvertisementWatcherStatus.Started)
            _watcher.Stop();
    }
}

public sealed class BleDeviceItem : INotifyPropertyChanged
{
    private string _name;
    private bool _isPrinter;
    private bool _hasPrinterAdvertisedService;

    public ulong BluetoothAddress { get; }
    public string AddressText { get; }
    public string Name { get => _name; set { if (_name != value) { _name = value; OnPropertyChanged(); OnPropertyChanged(nameof(DisplayName)); } } }
    public bool IsPrinter { get => _isPrinter; set { if (_isPrinter != value) { _isPrinter = value; OnPropertyChanged(); OnPropertyChanged(nameof(DisplayName)); } } }
    public bool HasPrinterAdvertisedService { get => _hasPrinterAdvertisedService; set { if (_hasPrinterAdvertisedService != value) { _hasPrinterAdvertisedService = value; OnPropertyChanged(); } } }
    public string DisplayName => IsPrinter ? $"{Name}  [Printer]" : Name;

    public BleDeviceItem(ulong bluetoothAddress, string addressText, string name,
        bool isPrinter, bool hasPrinterAdvertisedService)
    {
        BluetoothAddress = bluetoothAddress;
        AddressText = addressText;
        _name = name;
        _isPrinter = isPrinter;
        _hasPrinterAdvertisedService = hasPrinterAdvertisedService;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
