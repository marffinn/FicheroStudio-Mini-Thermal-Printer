
using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;

using FicheroStudio.Models;
using FicheroStudio.Services;
using FicheroStudio.Windows;

namespace FicheroStudio;

public partial class MainWindow : Window
{
    private readonly BlePrinterService _ble = new();

    private readonly ObservableCollection<PrinterDevice> _devices = new();

    private bool _connecting;
    private bool _testing;
    private bool _closing;

    public MainWindow()
    {
        InitializeComponent();

        DevicesList.ItemsSource = _devices;

        _ble.DeviceSeen += Ble_DeviceSeen;
        _ble.Log += AppendLog;
        _ble.DeviceNameReceived += Ble_DeviceNameReceived;

        ConnectionText.Text = "Disconnected";

        UpdateButtonStates();

        AppendLog("Fichero Studio started.");
        AppendLog("Target printer: CRAFTS&CO|4777");
        AppendLog("Firmware: V1.08");
    }

    private void Ble_DeviceSeen(PrinterDevice device)
    {
        Dispatcher.Invoke(() =>
        {
            if (_closing)
                return;

            PrinterDevice? existing = _devices.FirstOrDefault(
                d => d.BluetoothAddress == device.BluetoothAddress);

            if (existing is not null)
            {
                // A later advertisement or scan response resolved a real name.
                bool nameChanged = existing.Name != device.Name;

                existing.Name = device.Name;
                existing.Rssi = device.Rssi;

                if (nameChanged)
                {
                    AppendLog(
                        $"DEVICE NAME: {device.Name} ({device.AddressText})");
                }

                return;
            }

            _devices.Add(device);

            AppendLog(
                $"DEVICE FOUND: {device.Name} " +
                $"({device.AddressText}), RSSI: {device.Rssi} dBm");

            UpdateButtonStates();
        });
    }

    private void Ble_DeviceNameReceived(string name)
    {
        Dispatcher.Invoke(() =>
        {
            if (_closing)
                return;

            AppendLog($"PRINTER NAME: {name}");
            ConnectionText.Text = $"Connected: {name}";
        });
    }

    private void ScanButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (_connecting || _testing || _closing)
            return;

        try
        {
            _devices.Clear();

            _ble.StartScan();

            ConnectionText.Text = "Scanning...";

            AppendLog("BLE scan started.");

            UpdateButtonStates();
        }
        catch (Exception ex)
        {
            AppendLog($"SCAN ERROR: {ex.Message}");

            ConnectionText.Text = "Scan failed";

            UpdateButtonStates();
        }
    }

    private async void ConnectButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (_connecting || _testing || _closing)
            return;

        if (DevicesList.SelectedItem is not PrinterDevice selected)
        {
            AppendLog("Select a printer first.");
            return;
        }

        _connecting = true;

        UpdateButtonStates();

        try
        {
            ConnectionText.Text = "Connecting...";

            AppendLog($"Connecting to {selected.Name}...");

            await _ble.ConnectAsync(selected);

            if (_closing)
                return;

            ConnectionText.Text = _ble.IsConnected
                ? "Connected"
                : "Connection established";

            AppendLog("Connection and GATT discovery completed.");
        }
        catch (Exception ex)
        {
            ConnectionText.Text = "Connection failed";

            AppendLog($"CONNECTION ERROR: {ex.Message}");
        }
        finally
        {
            _connecting = false;

            if (!_closing)
                UpdateButtonStates();
        }
    }

    private async void DisconnectButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (_connecting || _testing || _closing)
            return;

        try
        {
            AppendLog("Disconnecting...");

            await _ble.DisconnectAsync();

            ConnectionText.Text = "Disconnected";

            AppendLog("Printer disconnected.");
        }
        catch (Exception ex)
        {
            AppendLog($"DISCONNECT ERROR: {ex.Message}");
        }
        finally
        {
            if (!_closing)
                UpdateButtonStates();
        }
    }

    private async void FeedTestButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (_testing || _connecting || _closing)
            return;

        if (!_ble.IsConnected)
        {
            AppendLog("FEED TEST: Connect to the printer first.");
            return;
        }

        _testing = true;

        UpdateButtonStates();

        try
        {
            AppendLog("Starting paper feed test...");

            bool success = await _ble.RunPaperFeedTestAsync();

            AppendLog(
                success
                    ? "Paper feed test completed successfully."
                    : "Paper feed test failed. Check the diagnostics.");
        }
        catch (Exception ex)
        {
            AppendLog($"FEED TEST ERROR: {ex.Message}");
        }
        finally
        {
            _testing = false;

            if (!_closing)
                UpdateButtonStates();
        }
    }

    private void OpenImagePrinting_Click(object sender, RoutedEventArgs e)
    {
        if (_connecting || _testing || _closing)
            return;

        var window = new ImagePrintingWindow(_ble) { Owner = this };
        window.ShowDialog();
    }

    private async void ImagePrintTestButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (_testing || _connecting || _closing)
            return;

        if (!_ble.IsConnected)
        {
            AppendLog("IMAGE TEST: Connect to the printer first.");
            return;
        }

        _testing = true;

        UpdateButtonStates();

        try
        {
            AppendLog("Starting image print test...");

            bool useFf03Pacing = TransferModeComboBox.SelectedIndex == 1;
            bool useStoredZlib = RasterEncodingComboBox.SelectedIndex == 1;

            AppendLog(useFf03Pacing
                ? "Selected BLE pacing: FF03 paced (experimental)."
                : "Selected BLE pacing: fixed 40 ms (baseline).");
            AppendLog(useStoredZlib
                ? "Selected raster encoding: stored ZLIB (old baseline)."
                : "Selected raster encoding: compressed ZLIB (strict 1 KB window).");

            bool success = await _ble.RunImagePrintTestAsync(
                useFf03Pacing,
                useStoredZlib);

            AppendLog(
                success
                    ? "Printer acknowledged job completion. Inspect the paper output for image quality."
                    : "Image print test failed or printer acknowledgement was not received. Check diagnostics.");
        }
        catch (Exception ex)
        {
            AppendLog($"IMAGE TEST ERROR: {ex.Message}");
        }
        finally
        {
            _testing = false;

            if (!_closing)
                UpdateButtonStates();
        }
    }

    private void UpdateButtonStates()
    {
        bool busy = _connecting || _testing || _closing;
        bool connected = _ble.IsConnected;

        ScanButton.IsEnabled = !busy;
        ConnectButton.IsEnabled =
            !busy && !connected && DevicesList.SelectedItem is PrinterDevice;

        DisconnectButton.IsEnabled = !busy && connected;

        FeedTestButton.IsEnabled = !busy && connected;
        ImagePrintTestButton.IsEnabled = !busy && connected;
        OpenImagePrintingButton.IsEnabled = !busy;
    }

    private void DevicesList_SelectionChanged(
        object sender,
        SelectionChangedEventArgs e)
    {
        if (!_closing)
            UpdateButtonStates();
    }

    private void SaveLogButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        try
        {
            string defaultFileName =
                $"FicheroStudio-Diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.log";

            var dialog = new SaveFileDialog
            {
                Title = "Save Fichero Studio diagnostics log",
                FileName = defaultFileName,
                DefaultExt = ".log",
                AddExtension = true,
                OverwritePrompt = true,
                Filter = "Log files (*.log)|*.log|Text files (*.txt)|*.txt|All files (*.*)|*.*"
            };

            if (dialog.ShowDialog(this) != true)
                return;

            // Capture the complete visible log, including all BLE timing entries.
            File.WriteAllText(
                dialog.FileName,
                LogBox.Text,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            AppendLog($"LOG SAVED: {dialog.FileName}");

            MessageBox.Show(
                this,
                "The diagnostics log was saved successfully.",
                "Fichero Studio",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            AppendLog($"SAVE LOG ERROR: {ex}");

            MessageBox.Show(
                this,
                $"Could not save the diagnostics log.\n\n{ex.Message}",
                "Save log failed",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void AppendLog(string message)
    {
        if (_closing)
            return;

        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(
                new Action(() => AppendLog(message)));

            return;
        }

        LogBox.AppendText(
            $"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");

        LogBox.ScrollToEnd();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closing = true;

        _ble.DeviceSeen -= Ble_DeviceSeen;
        _ble.Log -= AppendLog;
        _ble.DeviceNameReceived -= Ble_DeviceNameReceived;

        _ble.Dispose();

        base.OnClosed(e);
    }
}
