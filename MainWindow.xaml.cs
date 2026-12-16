using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Microsoft.Win32;
using FicheroStudio.Models;
using FicheroStudio.Services;

namespace FicheroStudio;

public partial class MainWindow : Window
{
    private const int PrinterWidthDots = 384;
    private readonly BlePrinterService _ble = new();
    private readonly ObservableCollection<PrinterDevice> _devices = new();
    private readonly string _settingsPath = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FicheroStudio", "settings.json");

    private FrameworkElement? _selectedElement;
    private bool _busy;
    private bool _closing;
    private bool _updatingInspector;
    private bool _dragging;
    private Point _dragStart;
    private double _elementStartX;
    private double _elementStartY;
    private StudioSettings _settings = new();

    public MainWindow()
    {
        InitializeComponent();

        DeviceCombo.ItemsSource = _devices;
        _ble.DeviceSeen += Ble_DeviceSeen;
        _ble.DeviceNameReceived += Ble_DeviceNameReceived;

        LoadSettings();
        ApplyTheme(_settings.IsDarkMode);
        ApplyPaperProfile();
        UpdatePaperControls();

        ThresholdSlider.ValueChanged += (_, _) =>
            ThresholdValue.Text = ((int)ThresholdSlider.Value).ToString();
        ContrastSlider.ValueChanged += (_, _) =>
            ContrastValue.Text = $"{ContrastSlider.Value:0.00}×";
        BrightnessSlider.ValueChanged += (_, _) =>
            BrightnessValue.Text = BrightnessSlider.Value.ToString("+0.00;-0.00;0.00");

        AddTextElement("FICHERO", 26, 22, 38, true);
        AddTextElement("YOUR LABEL STARTS HERE", 15, 22, 92, false);
        AddTextElement("384 DOT THERMAL PRINT", 11, 22, 136, false);

        UpdateConnectionUi();
        SetStatus("Ready.");
    }

    private void ThemeToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.IsDarkMode = !_settings.IsDarkMode;
        ApplyTheme(_settings.IsDarkMode);
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_settingsPath)!);
            File.WriteAllText(_settingsPath, JsonSerializer.Serialize(
                _settings, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // ignore persist errors
        }
    }

    private void ApplyTheme(bool dark)
    {
        var app = Application.Current.Resources;

        void Set(string key, string hex) =>
            app[key] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)!);

        if (dark)
        {
            Set("AppBackground", "#0F1419");
            Set("SurfaceBrush", "#1A222D");
            Set("SurfaceAltBrush", "#151C26");
            Set("InkBrush", "#E8EEF5");
            Set("MutedBrush", "#8B9AAB");
            Set("SubtleBrush", "#6A7A8C");
            Set("AccentBrush", "#14B8A6");
            Set("AccentDarkBrush", "#0D9488");
            Set("AccentSoftBrush", "#134E4A");
            Set("AccentTextBrush", "#5EEAD4");
            Set("LineBrush", "#2A3544");
            Set("FieldBgBrush", "#121820");
            Set("FieldBorderBrush", "#2F3B4C");
            Set("QuietBtnBrush", "#243041");
            Set("QuietBtnTextBrush", "#C5D0DC");
            Set("SecondaryBtnBrush", "#134E4A");
            Set("SecondaryBtnTextBrush", "#5EEAD4");
            Set("DangerBtnBrush", "#3F1D1D");
            Set("DangerBtnTextBrush", "#FCA5A5");
            Set("SidebarBgBrush", "#0A0E14");
            Set("SidebarCardBrush", "#121820");
            Set("SidebarTextBrush", "#B8C5D4");
            Set("SidebarMutedBrush", "#6A7A8C");
            Set("SidebarHoverBrush", "#1E2A3A");
            Set("CanvasBgBrush", "#121820");
            Set("BadgeBgBrush", "#134E4A");
            Set("BadgeTextBrush", "#5EEAD4");
            ThemeIcon.Symbol = Wpf.Ui.Controls.SymbolRegular.WeatherSunny24;
        }
        else
        {
            Set("AppBackground", "#F0F2F5");
            Set("SurfaceBrush", "#FFFFFF");
            Set("SurfaceAltBrush", "#F5F7FA");
            Set("InkBrush", "#17212F");
            Set("MutedBrush", "#6B7A8D");
            Set("SubtleBrush", "#8B98A8");
            Set("AccentBrush", "#0D9488");
            Set("AccentDarkBrush", "#0F766E");
            Set("AccentSoftBrush", "#E6F5F3");
            Set("AccentTextBrush", "#176B65");
            Set("LineBrush", "#E0E6ED");
            Set("FieldBgBrush", "#FFFFFF");
            Set("FieldBorderBrush", "#D5DDE6");
            Set("QuietBtnBrush", "#E8EDF2");
            Set("QuietBtnTextBrush", "#344255");
            Set("SecondaryBtnBrush", "#E6F5F3");
            Set("SecondaryBtnTextBrush", "#176B65");
            Set("DangerBtnBrush", "#FDECEC");
            Set("DangerBtnTextBrush", "#B42318");
            Set("SidebarBgBrush", "#121A26");
            Set("SidebarCardBrush", "#1A2433");
            Set("SidebarTextBrush", "#C5D0DC");
            Set("SidebarMutedBrush", "#7A8B9E");
            Set("SidebarHoverBrush", "#243041");
            Set("CanvasBgBrush", "#E8ECF1");
            Set("BadgeBgBrush", "#E6F5F3");
            Set("BadgeTextBrush", "#176B65");
            ThemeIcon.Symbol = Wpf.Ui.Controls.SymbolRegular.WeatherMoon24;
        }

        try
        {
            Wpf.Ui.Appearance.ApplicationThemeManager.Apply(
                dark ? Wpf.Ui.Appearance.ApplicationTheme.Dark
                     : Wpf.Ui.Appearance.ApplicationTheme.Light);
        }
        catch
        {
            // Wpf.Ui theme swap is best-effort; our brushes still apply
        }
    }

    private void Ble_DeviceSeen(PrinterDevice device)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_closing)
                return;

            PrinterDevice? existing = _devices.FirstOrDefault(
                d => d.BluetoothAddress == device.BluetoothAddress);

            if (existing is null)
            {
                _devices.Add(device);
                if (DeviceCombo.SelectedItem is null &&
                    device.Name.Contains("4777", StringComparison.OrdinalIgnoreCase))
                {
                    DeviceCombo.SelectedItem = device;
                }
            }
            else
            {
                existing.Name = device.Name;
                existing.Rssi = device.Rssi;
            }

            SetStatus($"{_devices.Count} Bluetooth device(s) found. Select your printer to connect.");
        }));
    }

    private void Ble_DeviceNameReceived(string name)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_closing)
                return;

            ConnectionText.Text = $"Connected · {name}";
            SidebarConnectionText.Text = "On";
            SetStatus("Printer connected and ready.");
            UpdateConnectionUi();
        }));
    }

    private void ScanButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _closing)
            return;

        try
        {
            _devices.Clear();
            _ble.StartScan();
            SetStatus("Searching for Bluetooth printers…");
            ConnectionText.Text = "Scanning for devices…";
            UpdateConnectionUi();
        }
        catch (Exception ex)
        {
            SetStatus($"Could not start Bluetooth scanning: {ex.Message}", true);
        }
    }

    private async void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _closing)
            return;

        if (DeviceCombo.SelectedItem is not PrinterDevice selected)
        {
            SetStatus("Find and select your printer first.", true);
            return;
        }

        SetBusy(true, "Connecting to printer…");
        try
        {
            await _ble.ConnectAsync(selected);
            if (_closing)
                return;

            bool connected = _ble.IsConnected;
            ConnectionText.Text = connected ? $"Connected · {selected.Name}" : "Connection not confirmed";
            SidebarConnectionText.Text = connected ? "On" : "Off";
            SetStatus(connected
                ? "Printer connected. Your label is ready to print."
                : "Windows completed discovery, but the printer connection is not active.", !connected);
        }
        catch (Exception ex)
        {
            SetStatus($"Connection failed: {ex.Message}", true);
        }
        finally
        {
            SetBusy(false);
            UpdateConnectionUi();
        }
    }

    private async void DisconnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _closing)
            return;

        SetBusy(true, "Disconnecting…");
        try
        {
            await _ble.DisconnectAsync();
            SetStatus("Printer disconnected.");
        }
        catch (Exception ex)
        {
            SetStatus($"Could not disconnect cleanly: {ex.Message}", true);
        }
        finally
        {
            SetBusy(false);
            UpdateConnectionUi();
        }
    }

    private void DeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateConnectionUi();
    }

    private void AddText_Click(object sender, RoutedEventArgs e)
    {
        AddTextElement("New label text", 22, 24, 24, true);
        SetStatus("Text added. Edit it in the Selected element panel and drag it into position.");
    }

    private void AddTextElement(string text, double fontSize, double left, double top, bool bold)
    {
        var block = new TextBlock
        {
            Text = text,
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = fontSize,
            FontWeight = bold ? FontWeights.Bold : FontWeights.Normal,
            Foreground = Brushes.Black,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = PrinterWidthDots - 32
        };

        Canvas.SetLeft(block, left);
        Canvas.SetTop(block, top);
        AttachDesignerEvents(block);
        LabelCanvas.Children.Add(block);
        LabelCanvas.UpdateLayout();
        SelectElement(block);
    }

    private void AddImage_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Add artwork to your label",
            Filter = "Images|*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff;*.gif|All files|*.*",
            CheckFileExists = true
        };

        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(dialog.FileName);
            bitmap.EndInit();
            bitmap.Freeze();

            double width = Math.Min(320, PrinterWidthDots - 48);
            double height = width * bitmap.PixelHeight / (double)bitmap.PixelWidth;
            double maxHeight = Math.Max(64, LabelCanvas.Height - 48);
            if (height > maxHeight)
            {
                double scale = maxHeight / height;
                width *= scale;
                height *= scale;
            }

            var image = new Image
            {
                Source = bitmap,
                Width = width,
                Height = height,
                Stretch = Stretch.Uniform
            };

            Canvas.SetLeft(image, (PrinterWidthDots - width) / 2);
            Canvas.SetTop(image, 24);
            AttachDesignerEvents(image);
            LabelCanvas.Children.Add(image);
            LabelCanvas.UpdateLayout();
            SelectElement(image);
            SetStatus($"Added image: {System.IO.Path.GetFileName(dialog.FileName)}");
        }
        catch (Exception ex)
        {
            SetStatus($"Could not open that image: {ex.Message}", true);
        }
    }

    private void AttachDesignerEvents(FrameworkElement element)
    {
        element.MouseLeftButtonDown += DesignerElement_MouseLeftButtonDown;
        element.MouseMove += DesignerElement_MouseMove;
        element.MouseLeftButtonUp += DesignerElement_MouseLeftButtonUp;
    }

    private void DesignerElement_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement element || _busy)
            return;

        SelectElement(element);
        _dragging = true;
        _dragStart = e.GetPosition(LabelCanvas);
        _elementStartX = GetCanvasLeft(element);
        _elementStartY = GetCanvasTop(element);
        element.CaptureMouse();
        e.Handled = true;
    }

    private void DesignerElement_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging || _selectedElement is null || !_selectedElement.IsMouseCaptured)
            return;

        Point current = e.GetPosition(LabelCanvas);
        double nextX = _elementStartX + current.X - _dragStart.X;
        double nextY = _elementStartY + current.Y - _dragStart.Y;

        double maxX = Math.Max(0, PrinterWidthDots - _selectedElement.ActualWidth);
        double maxY = Math.Max(0, LabelCanvas.Height - _selectedElement.ActualHeight);

        Canvas.SetLeft(_selectedElement, Math.Clamp(nextX, 0, maxX));
        Canvas.SetTop(_selectedElement, Math.Clamp(nextY, 0, maxY));
        UpdateSelectionVisual();
    }

    private void DesignerElement_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _dragging = false;
        if (_selectedElement?.IsMouseCaptured == true)
            _selectedElement.ReleaseMouseCapture();
        e.Handled = true;
    }

    private static double GetCanvasLeft(FrameworkElement element)
    {
        double value = Canvas.GetLeft(element);
        return double.IsNaN(value) ? 0 : value;
    }

    private static double GetCanvasTop(FrameworkElement element)
    {
        double value = Canvas.GetTop(element);
        return double.IsNaN(value) ? 0 : value;
    }

    private void SelectElement(FrameworkElement? element)
    {
        _selectedElement = element;
        _updatingInspector = true;

        bool isText = element is TextBlock;
        ElementTypeText.Text = element switch
        {
            TextBlock => "TEXT ELEMENT · DRAG TO POSITION",
            Image => "IMAGE ELEMENT · DRAG TO POSITION",
            null => "Nothing selected",
            _ => "DESIGN ELEMENT"
        };

        ElementTextBox.IsEnabled = isText;
        FontSizeSlider.IsEnabled = isText;
        DeleteElementButton.IsEnabled = element is not null;

        if (element is TextBlock text)
        {
            ElementTextBox.Text = text.Text;
            FontSizeSlider.Value = Math.Clamp(text.FontSize, FontSizeSlider.Minimum, FontSizeSlider.Maximum);
        }
        else
        {
            ElementTextBox.Text = string.Empty;
        }

        FontSizeText.Text = $"{FontSizeSlider.Value:0} px";
        _updatingInspector = false;
        UpdateSelectionVisual();
    }

    private void UpdateSelectionVisual()
    {
        LabelCanvas.UpdateLayout();
        if (_selectedElement is null)
        {
            SelectionRect.Visibility = Visibility.Collapsed;
            return;
        }

        SelectionRect.Width = Math.Max(8, _selectedElement.ActualWidth);
        SelectionRect.Height = Math.Max(8, _selectedElement.ActualHeight);
        Canvas.SetLeft(SelectionRect, GetCanvasLeft(_selectedElement));
        Canvas.SetTop(SelectionRect, GetCanvasTop(_selectedElement));
        SelectionRect.Visibility = Visibility.Visible;
    }

    private void ElementTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_updatingInspector || _selectedElement is not TextBlock text)
            return;

        text.Text = ElementTextBox.Text;
        LabelCanvas.UpdateLayout();
        UpdateSelectionVisual();
    }

    private void FontSizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (FontSizeText is not null)
            FontSizeText.Text = $"{FontSizeSlider.Value:0} px";

        if (!_updatingInspector && _selectedElement is TextBlock text)
        {
            text.FontSize = FontSizeSlider.Value;
            LabelCanvas.UpdateLayout();
            UpdateSelectionVisual();
        }
    }

    private void DeleteElement_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedElement is null)
            return;

        LabelCanvas.Children.Remove(_selectedElement);
        SelectElement(null);
        SetStatus("Selected element removed.");
    }

    private void ClearCanvas_Click(object sender, RoutedEventArgs e)
    {
        LabelCanvas.Children.Clear();
        SelectElement(null);
        SetStatus("Canvas cleared. Add text or an image to create your label.");
    }

    private void NewLabel_Click(object sender, RoutedEventArgs e)
    {
        ClearCanvas_Click(sender, e);
        AddTextElement("YOUR LABEL", 28, 22, 28, true);
        AddTextElement("Add your own text and artwork", 15, 22, 88, false);
        AddTextElement("384 DOT THERMAL", 11, 22, 132, false);
        SetStatus("New label created.");
    }

    private void LabelHeightSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (LabelCanvas is null)
            return;

        int height = Math.Clamp((int)Math.Round(LabelHeightSlider.Value), 160, 1024);
        LabelCanvas.Height = height;
        SelectionLayer.Height = height;
        DesignSurface.Height = height;
        if (LabelHeightText is not null)
            LabelHeightText.Text = $"{height} dots";

        if (_selectedElement is not null)
            UpdateSelectionVisual();
    }

    private void PaperStockCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TopOffsetBox is null)
            return;

        UpdatePaperControls();
        LoadSelectedPaperProfile();
    }

    private void UpdatePaperControls()
    {
        bool labels = PaperStockCombo.SelectedIndex == 1;
        TopOffsetBox.IsEnabled = labels;
        AfterFeedBox.IsEnabled = labels;
        PitchBox.IsEnabled = labels;
    }

    private void CalibrationValue_LostFocus(object sender, RoutedEventArgs e)
    {
        try
        {
            SavePaperProfile();
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, true);
        }
    }

    private void LoadSettings()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                _settings = JsonSerializer.Deserialize<StudioSettings>(
                    File.ReadAllText(_settingsPath)) ?? new StudioSettings();
            }
        }
        catch
        {
            _settings = new StudioSettings();
        }
    }

    private void ApplyPaperProfile()
    {
        if (PaperStockCombo is null)
            return;

        PaperStockCombo.SelectedIndex =
            _settings.LastStock == PaperStockMode.DieCutStickyLabels ? 1 : 0;

        LoadSelectedPaperProfile();
    }

    private void LoadSelectedPaperProfile()
    {
        PaperCalibrationSettings profile = PaperStockCombo.SelectedIndex == 1
            ? _settings.Labels
            : _settings.Continuous;

        TopOffsetBox.Text = profile.LabelTopOffsetDots.ToString();
        AfterFeedBox.Text = profile.LabelAdvanceAfterPrintDots.ToString();
        PitchBox.Text = profile.LabelPitchDots.ToString();
    }

    private PaperCalibrationSettings ReadPaperProfile()
    {
        int top = PaperStockCombo.SelectedIndex == 1
            ? ReadDots(TopOffsetBox, "Top offset", 4096) : 0;
        int after = PaperStockCombo.SelectedIndex == 1
            ? ReadDots(AfterFeedBox, "After-print feed", 4096) : 0;
        int pitch = PaperStockCombo.SelectedIndex == 1
            ? ReadDots(PitchBox, "Label pitch", 8192) : 0;

        var profile = new PaperCalibrationSettings
        {
            StockMode = PaperStockCombo.SelectedIndex == 1
                ? PaperStockMode.DieCutStickyLabels
                : PaperStockMode.ContinuousPaper,
            LabelTopOffsetDots = top,
            LabelAdvanceAfterPrintDots = after,
            LabelPitchDots = pitch
        };
        profile.Validate();
        return profile;
    }

    private void SavePaperProfile()
    {
        PaperCalibrationSettings profile = ReadPaperProfile();

        if (profile.StockMode == PaperStockMode.DieCutStickyLabels)
            _settings.Labels = profile;
        else
            _settings.Continuous = profile;

        _settings.LastStock = profile.StockMode;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_settingsPath)!);
        File.WriteAllText(_settingsPath, JsonSerializer.Serialize(
            _settings, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static int ReadDots(TextBox box, string label, int max)
    {
        if (!int.TryParse(box.Text, out int value) || value < 0 || value > max)
            throw new InvalidOperationException($"{label} must be a whole number between 0 and {max} dots.");
        return value;
    }

    private BitmapSource RenderLabel()
    {
        int height = (int)LabelCanvas.Height;
        LabelCanvas.Measure(new Size(PrinterWidthDots, height));
        LabelCanvas.Arrange(new Rect(0, 0, PrinterWidthDots, height));
        LabelCanvas.UpdateLayout();

        var bitmap = new RenderTargetBitmap(
            PrinterWidthDots, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(LabelCanvas);
        bitmap.Freeze();
        return bitmap;
    }

    private async void Print_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;

        if (!_ble.IsConnected)
        {
            SetStatus("Connect your Crafts & Co printer before printing.", true);
            return;
        }

        if (LabelCanvas.Children.Count == 0)
        {
            SetStatus("Your label is empty. Add text or an image first.", true);
            return;
        }

        try
        {
            int copies = ReadDots(CopiesBox, "Copies", 20);
            if (copies < 1)
                throw new InvalidOperationException("Copies must be between 1 and 20.");

            PaperCalibrationSettings paper = ReadPaperProfile();
            SavePaperProfile();

            BitmapSource artwork = RenderLabel();
            var options = new ImageRasterOptions
            {
                PrintWidth = PrinterWidthDots,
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

            byte[] frame = ImageRasterEncoder.CreatePrinterFrame(artwork, options);
            int before = paper.StockMode == PaperStockMode.DieCutStickyLabels
                ? paper.LabelTopOffsetDots : 0;
            int after = paper.StockMode == PaperStockMode.DieCutStickyLabels
                ? paper.LabelAdvanceAfterPrintDots : 0;

            SetBusy(true, $"Preparing {copies} label(s)…");

            for (int copy = 1; copy <= copies; copy++)
            {
                SetStatus($"Printing label {copy} of {copies}…");
                bool success = await _ble.RunImagePrintTestAsync(
                    useFf03Pacing: false,
                    useStoredZlib: false,
                    suppliedFrame: frame,
                    feedBeforeDots: before,
                    feedAfterDots: after);

                if (!success)
                {
                    SetStatus($"Printer did not confirm label {copy}. Check the printer, then try again.", true);
                    return;
                }
            }

            SetStatus(copies == 1
                ? "Label printed successfully. The printer acknowledged the job."
                : $"All {copies} labels were acknowledged by the printer.");
        }
        catch (Exception ex)
        {
            SetStatus($"Print failed: {ex.Message}", true);
        }
        finally
        {
            SetBusy(false);
            UpdateConnectionUi();
        }
    }

    private async void FeedCalibration_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;

        if (!_ble.IsConnected)
        {
            SetStatus("Connect the printer before testing paper advance.", true);
            return;
        }

        SetBusy(true, "Advancing paper by 80 dots…");
        try
        {
            bool success = await _ble.RunPaperFeedTestAsync();
            SetStatus(success
                ? "Feed command sent. Check the physical movement and adjust the manual label offsets."
                : "The feed test was not accepted. Check the printer connection.", !success);
        }
        catch (Exception ex)
        {
            SetStatus($"Feed test failed: {ex.Message}", true);
        }
        finally
        {
            SetBusy(false);
            UpdateConnectionUi();
        }
    }

    private void SetBusy(bool busy, string? message = null)
    {
        _busy = busy;
        BusyBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (!string.IsNullOrWhiteSpace(message))
            SetStatus(message);
        UpdateConnectionUi();
    }

    private void UpdateConnectionUi()
    {
        bool connected = _ble.IsConnected;
        bool canInteract = !_busy && !_closing;

        ScanButton.IsEnabled = canInteract;
        ConnectButton.IsEnabled = canInteract && !connected &&
                                  DeviceCombo.SelectedItem is PrinterDevice;
        DisconnectButton.IsEnabled = canInteract && connected;
        PrintButton.IsEnabled = canInteract && connected;
        FeedCalibrationButton.IsEnabled = canInteract && connected;

        ConnectionDot.Fill = connected ? new SolidColorBrush(Color.FromRgb(13, 148, 136))
                                        : new SolidColorBrush(Color.FromRgb(245, 158, 11));
        SidebarConnectionDot.Fill = ConnectionDot.Fill;
        if (connected)
        {
            ConnectionText.Text = string.IsNullOrWhiteSpace(_ble.PrinterName)
                ? "Connected"
                : $"Connected · {_ble.PrinterName}";
            SidebarConnectionText.Text = "On";
        }
        else if (!_busy)
        {
            ConnectionText.Text = "Ready";
            SidebarConnectionText.Text = "Off";
        }
    }

    private void SetStatus(string message, bool error = false)
    {
        if (StatusText is null)
            return;

        StatusText.Text = message;
        StatusText.Foreground = error
            ? new SolidColorBrush(Color.FromRgb(180, 35, 24))
            : new SolidColorBrush(Color.FromRgb(115, 128, 146));
    }

    protected override void OnClosed(EventArgs e)
    {
        _closing = true;
        _ble.DeviceSeen -= Ble_DeviceSeen;
        _ble.DeviceNameReceived -= Ble_DeviceNameReceived;
        _ble.Dispose();
        base.OnClosed(e);
    }

    private sealed class StudioSettings
    {
        public bool IsDarkMode { get; set; }
        public PaperStockMode LastStock { get; set; } = PaperStockMode.ContinuousPaper;
        public PaperCalibrationSettings Continuous { get; set; } = new();
        public PaperCalibrationSettings Labels { get; set; } = new()
        {
            StockMode = PaperStockMode.DieCutStickyLabels
        };
    }
}
