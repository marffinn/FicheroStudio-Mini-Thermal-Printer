using System;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using FicheroStudio.Models;
using FicheroStudio.Services;

namespace FicheroStudio.Windows;

public partial class ImagePrintingWindow : Window
{
    private readonly BlePrinterService _printer;
    private BitmapImage? _source;
    private bool _busy;
    private bool _settingsReady;
    private readonly string _settingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FicheroStudio", "settings.json");
    private StudioSettings _settings = new();

    public ImagePrintingWindow(BlePrinterService printer)
    {
        InitializeComponent();
        _printer = printer;
        LoadSettings();
        ApplyProfile();
        _settingsReady = true;
        ThresholdSlider.ValueChanged += (_, _) => ThresholdValue.Text = ((int)ThresholdSlider.Value).ToString();
        ContrastSlider.ValueChanged += (_, _) => ContrastValue.Text = $"{ContrastSlider.Value:0.00}×";
        BrightnessSlider.ValueChanged += (_, _) => BrightnessValue.Text = BrightnessSlider.Value.ToString("+0.00;-0.00;0.00");
        UpdateStockControls();
    }

    private void OpenImage_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select an image to print",
            Filter = "Image files|*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff;*.gif|All files|*.*",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var image = new BitmapImage();
            image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = new Uri(dialog.FileName); image.EndInit(); image.Freeze();
            _source = image;
            PreviewImage.Source = ImageRasterEncoder.CreateMonochromePreview(image, BuildOptions());
            PrintButton.IsEnabled = true;
            FileNameText.Text = dialog.FileName;
            ImageInfoText.Text = $"{image.PixelWidth} × {image.PixelHeight}px";
            StatusText.Text = "Image loaded. Adjust processing options and print.";
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Could not open image", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private void RefreshPreview_Click(object sender, RoutedEventArgs e)
    {
        if (_source is null) return;
        try
        {
            var options = BuildOptions();
            byte[] frame = ImageRasterEncoder.CreatePrinterFrame(_source, options);
            PreviewImage.Source = ImageRasterEncoder.CreateMonochromePreview(_source, options);
            StatusText.Text = $"Raster prepared: 384 dots wide · {ReadHeight(frame)} rows · {frame.Length:N0} bytes. The preview above uses the same scaling and dithering settings as the print raster.";
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }

    private ImageRasterOptions BuildOptions() => new()
    {
        PrintWidth = 384,
        MaxHeight = 8192,
        Threshold = (byte)Math.Clamp((int)ThresholdSlider.Value, 0, 255),
        Contrast = ContrastSlider.Value,
        Brightness = BrightnessSlider.Value,
        Invert = InvertCheck.IsChecked == true,
        DitherMode = DitherCombo.SelectedIndex switch
        {
            1 => ImageDitherMode.Ordered4x4,
            2 => ImageDitherMode.Threshold,
            _ => ImageDitherMode.FloydSteinberg
        }
    };

    private static int ReadHeight(byte[] frame) => (frame[4] << 8) | frame[5];

    private async void Print_Click(object sender, RoutedEventArgs e)
    {
        if (_source is null || _busy) return;
        if (!_printer.IsConnected) { StatusText.Text = "Connect to the printer first."; return; }
        try
        {
            int before = ReadDots(TopOffsetBox, "top offset", 2048);
            int after = StockCombo.SelectedIndex == 1 ? ReadDots(AfterFeedBox, "after-print advance", 4096) : 0;
            if (StockCombo.SelectedIndex == 0) before = 0;
            int pitch = ReadDots(PitchBox, "label pitch", 8192);
            SaveSettings(before, after, pitch);
            byte[] frame = ImageRasterEncoder.CreatePrinterFrame(_source, BuildOptions());
            await RunBusyAsync(async () =>
            {
                StatusText.Text = $"Sending {frame.Length:N0} bytes ({ReadHeight(frame)} raster rows)…";
                bool ok = await _printer.RunImagePrintTestAsync(false, false, frame, before, after);
                StatusText.Text = ok ? "Printer acknowledged the image job (AA/OK)." : "Print failed or printer acknowledgement was not received. Check the main diagnostics log.";
                if (!ok) MessageBox.Show(this, StatusText.Text, "Print not confirmed", MessageBoxButton.OK, MessageBoxImage.Warning);
            });
        }
        catch (Exception ex) { StatusText.Text = ex.Message; MessageBox.Show(this, ex.Message, "Print failed", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private async void FeedCalibration_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (!_printer.IsConnected) { StatusText.Text = "Connect to the printer first."; return; }
        await RunBusyAsync(async () =>
        {
            bool ok = await _printer.RunPaperFeedTestAsync();
            StatusText.Text = ok ? "80-dot feed test commands were accepted. Check the physical movement and adjust the label offsets." : "Feed test failed; inspect diagnostics.";
        });
    }

    private async System.Threading.Tasks.Task RunBusyAsync(Func<System.Threading.Tasks.Task> action)
    {
        _busy = true; PrintButton.IsEnabled = false; FeedCalibrationButton.IsEnabled = false;
        BusyBar.Visibility = Visibility.Visible;
        try { await action(); }
        finally { _busy = false; PrintButton.IsEnabled = _source is not null; FeedCalibrationButton.IsEnabled = true; BusyBar.Visibility = Visibility.Collapsed; }
    }

    private static int ReadDots(TextBox box, string label, int max)
    {
        if (!int.TryParse(box.Text, out int value) || value < 0 || value > max)
            throw new InvalidOperationException($"{label} must be a whole number from 0 to {max} dots.");
        return value;
    }

    private void StockCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateStockControls();
        if (_settingsReady) PersistCurrentProfile();
    }

    private void CalibrationValue_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_settingsReady) PersistCurrentProfile();
    }

    private void PersistCurrentProfile()
    {
        try
        {
            int before = StockCombo.SelectedIndex == 1 ? ReadDots(TopOffsetBox, "top offset", 2048) : 0;
            int after = StockCombo.SelectedIndex == 1 ? ReadDots(AfterFeedBox, "after-print advance", 4096) : 0;
            int pitch = ReadDots(PitchBox, "label pitch", 8192);
            SaveSettings(before, after, pitch);
        }
        catch (InvalidOperationException ex)
        {
            StatusText.Text = ex.Message;
        }
    }
    private void UpdateStockControls()
    {
        bool labels = StockCombo.SelectedIndex == 1;
        if (TopOffsetBox is not null) TopOffsetBox.IsEnabled = labels;
        if (AfterFeedBox is not null) AfterFeedBox.IsEnabled = labels;
        if (PitchBox is not null) PitchBox.IsEnabled = labels;
    }

    private void LoadSettings()
    {
        try { if (File.Exists(_settingsPath)) _settings = JsonSerializer.Deserialize<StudioSettings>(File.ReadAllText(_settingsPath)) ?? new(); }
        catch { _settings = new(); }
    }
    private void ApplyProfile()
    {
        StockCombo.SelectedIndex = _settings.LastStock == PaperStockMode.DieCutStickyLabels ? 1 : 0;
        var p = StockCombo.SelectedIndex == 1 ? _settings.Labels : _settings.Continuous;
        TopOffsetBox.Text = p.TopOffset.ToString(); AfterFeedBox.Text = p.AfterFeed.ToString(); PitchBox.Text = p.Pitch.ToString();
    }
    private void SaveSettings(int before, int after, int pitch)
    {
        var p = new PaperProfile { TopOffset = before, AfterFeed = after, Pitch = pitch };
        if (StockCombo.SelectedIndex == 1) _settings.Labels = p; else _settings.Continuous = p;
        _settings.LastStock = StockCombo.SelectedIndex == 1 ? PaperStockMode.DieCutStickyLabels : PaperStockMode.ContinuousPaper;
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
        File.WriteAllText(_settingsPath, JsonSerializer.Serialize(_settings, new JsonSerializerOptions { WriteIndented = true }));
    }
    private sealed class StudioSettings
    {
        public PaperStockMode LastStock { get; set; }
        public PaperProfile Continuous { get; set; } = new();
        public PaperProfile Labels { get; set; } = new();
    }
    private sealed class PaperProfile { public int TopOffset { get; set; } public int AfterFeed { get; set; } public int Pitch { get; set; } }
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
