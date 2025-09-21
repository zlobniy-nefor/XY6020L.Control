using System;
using System.Globalization;
using System.IO.Ports;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using XY6020L.Wpf.Modbus;

namespace XY6020L.Wpf;

public partial class MainWindow : Window
{
    private readonly DispatcherTimer _pollTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private readonly SemaphoreSlim _ioGate = new(1, 1);
    private XY6020LClient? _client;

    private Brush OkBrush => (Brush)FindResource("OkBrush");
    private Brush WarnBrush => (Brush)FindResource("WarnBrush");
    private Brush BadBrush => (Brush)FindResource("BadBrush");
    private Brush OffBrush => (Brush)FindResource("OffBrush");
    private Brush OnBrush  => (Brush)FindResource("OnBrush");

    public MainWindow()
    {
        InitializeComponent();
        FillComPorts();
        UpdateConnUiForMode();

        ModeCombo.SelectionChanged += (_, __) => UpdateConnUiForMode();
        _pollTimer.Tick += PollTimer_Tick;
        _pollTimer.Start();
    }

    private void FillComPorts()
    {
        var ports = SerialPort.GetPortNames().OrderBy(p => p).ToList();
        foreach (var p in ports) ComCombo.Items.Add(p);
        if (ports.Count > 0) ComCombo.SelectedIndex = 0;
        else ComCombo.Text = "COM3";
    }

    private void UpdateConnUiForMode()
    {
        var mode = (ModeCombo.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Content?.ToString() ?? "RTU";
        bool isRtu = mode.Equals("RTU", StringComparison.OrdinalIgnoreCase);

        RTUPanel.Visibility = isRtu ? Visibility.Visible : Visibility.Collapsed;
        TCPPanel.Visibility = isRtu ? Visibility.Collapsed : Visibility.Visible;
    }

    private XY6020LClient? BuildClientOrNull()
    {
        try
        {
            var mode = (ModeCombo.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Content?.ToString() ?? "RTU";
            int slave = int.Parse(SlaveBox.Text.Trim());
            if (mode.Equals("RTU", StringComparison.OrdinalIgnoreCase))
            {
                string port = string.IsNullOrWhiteSpace(ComCombo.Text) ? "COM3" : ComCombo.Text.Trim();
                int baud = int.Parse(BaudBox.Text.Trim());
                return new XY6020LClient(new DevConfig
                {
                    Mode = DevMode.RTU,
                    SerialPortName = port,
                    Baud = baud,
                    SlaveId = (byte)slave
                });
            }
            else
            {
                string host = string.IsNullOrWhiteSpace(HostBox.Text) ? "192.168.1.50" : HostBox.Text.Trim();
                int tcpPort = int.Parse(TcpPortBox.Text.Trim());
                return new XY6020LClient(new DevConfig
                {
                    Mode = DevMode.TCP,
                    TcpHost = host,
                    TcpPort = tcpPort,
                    SlaveId = (byte)slave
                });
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Статус: ошибка конфигурации — {ex.Message}";
            return null;
        }
    }

    private static double? ParseInput(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var s = text.Trim().Replace(',', '.');
        if (s.EndsWith(".")) s += "0";
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
            return val;
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out val))
            return val;
        throw new FormatException("Неверный формат числа. Пример: 12.34 или 12,34");
    }

    private async Task WithDeviceAsync(Func<XY6020LClient, Task> action, bool readAfter = true)
    {
        _pollTimer.Stop();
        await _ioGate.WaitAsync();
        try
        {
            _client ??= BuildClientOrNull();
            if (_client is null) return;

            await action(_client);
            await Task.Delay(80);

            if (readAfter)
            {
                var s = await _client.ReadSnapshotAsync();
                UpdateUi(s);
            }

            StatusText.Text = "Статус: OK";
        }
        catch (SocketException se) { StatusText.Text = $"TCP ошибка — {se.Message}"; _client = null; SetIndicatorsOff(); }
        catch (TimeoutException te) { StatusText.Text = $"Таймаут — {te.Message}"; _client = null; SetIndicatorsOff(); }
        catch (Exception ex)       { StatusText.Text = ex.Message; _client = null; SetIndicatorsOff(); }
        finally
        {
            _ioGate.Release();
            _pollTimer.Start();
        }
    }

    private async void PollTimer_Tick(object? sender, EventArgs e)
    {
        if (!await _ioGate.WaitAsync(0)) return;
        try
        {
            _client ??= BuildClientOrNull();
            if (_client is null) return;

            var s = await _client.ReadSnapshotAsync();
            UpdateUi(s);
            StatusText.Text = "Статус: OK";
        }
        catch (SocketException se) { StatusText.Text = $"TCP ошибка — {se.Message}"; _client = null; SetIndicatorsOff(); }
        catch (TimeoutException te) { StatusText.Text = $"Таймаут — {te.Message}"; _client = null; SetIndicatorsOff(); }
        catch (Exception ex)       { StatusText.Text = ex.Message; _client = null; SetIndicatorsOff(); }
        finally
        {
            _ioGate.Release();
        }
    }

    private void UpdateUi(Snapshot s)
    {
        UsetText.Text = s.Vset.ToString("F2", CultureInfo.InvariantCulture);
        IsetText.Text = s.Iset.ToString("F2", CultureInfo.InvariantCulture);
        PText.Text    = s.PowerW.ToString("F1", CultureInfo.InvariantCulture);
        UoutText.Text = s.Vout.ToString("F2", CultureInfo.InvariantCulture);
        IoutText.Text = s.Iout.ToString("F2", CultureInfo.InvariantCulture);
        VinText.Text  = s.Vin.ToString("F2", CultureInfo.InvariantCulture);

        ModeText.Text = s.Mode;
        ModeText.Foreground = s.Mode == "CV" ? OkBrush : WarnBrush;

        ProtText.Text = s.Protection;
        ProtText.Foreground = s.Protection == "OK" ? OkBrush : BadBrush;

        OnText.Text = s.On ? "ВКЛ" : "ВЫКЛ";
        OnText.Foreground = s.On ? OnBrush : OffBrush;
    }

    private void SetIndicatorsOff()
    {
        ModeText.Foreground = OffBrush;
        ProtText.Foreground = OffBrush;
        OnText.Foreground   = OffBrush;
    }

    private async void ApplyBtn_Click(object sender, RoutedEventArgs e)
    {
        await WithDeviceAsync(async c =>
        {
            double? v = ParseInput(UsetInput.Text);
            double? i = ParseInput(IsetInput.Text);

            if (v is null && i is null)
            {
                MessageBox.Show("Введите напряжение и/или ток.", "Инфо",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (v is not null && (v < 0 || v > 60)) throw new ArgumentOutOfRangeException(nameof(v), "Диапазон 0..60 В");
            if (i is not null && (i < 0 || i > 20)) throw new ArgumentOutOfRangeException(nameof(i), "Диапазон 0..20 А");

            await c.ApplySetpointsAsync(v, i);
        });
    }

    private async void OnBtn_Click(object sender, RoutedEventArgs e)
        => await WithDeviceAsync(c => c.SetOutputAsync(true));

    private async void OffBtn_Click(object sender, RoutedEventArgs e)
        => await WithDeviceAsync(c => c.SetOutputAsync(false));

    private async void RecallM_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button b && int.TryParse(b.Tag?.ToString(), out int slot))
            await WithDeviceAsync(c => c.RecallMemoryAsync(slot));
    }

    private async void SaveSlotBtn_Click(object sender, RoutedEventArgs e)
    {
        await WithDeviceAsync(async c =>
        {
            var s = await c.ReadSnapshotAsync();
            var sel = (SaveSlotCombo.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Content?.ToString() ?? "M0";
            if (!int.TryParse(sel.AsSpan(1), out int slot)) slot = 0;
            await c.WriteMemoryBasicAsync(slot, s.Vset, s.Iset);
        });
    }
}
