using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace FicheroStudio.Models;

public sealed class PrinterDevice : INotifyPropertyChanged
{
    private string _name = "Unknown BLE device";
    private short _rssi;

    public ulong BluetoothAddress { get; init; }

    public string Name
    {
        get => _name;
        set
        {
            if (_name != value)
            {
                _name = value;
                OnPropertyChanged();
            }
        }
    }

    public short Rssi
    {
        get => _rssi;
        set
        {
            if (_rssi != value)
            {
                _rssi = value;
                OnPropertyChanged();
            }
        }
    }

    public string AddressText => string.Join(":", Enumerable.Range(0, 6)
        .Select(i => ((BluetoothAddress >> (8 * (5 - i))) & 0xFF).ToString("X2")));
    public override string ToString() => $"{Name}    {AddressText}    {Rssi} dBm";

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
