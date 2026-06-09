using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.IO;
using System.IO.Ports;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace SerialHelperDesktop;

[SupportedOSPlatform("windows")]
public partial class MainWindow : Window
{
    private readonly string _configPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SerialHelperDesktop", "commands.json");
    private readonly string _protocolConfigPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SerialHelperDesktop", "protocols.json");
    private readonly List<CommandPreset> _commands = new();
    private readonly List<ProtocolPreset> _protocolPresets = new();
    private readonly ObservableCollection<LogEntry> _logItems = new();
    private readonly ConcurrentQueue<byte[]> _receiveQueue = new();
    private readonly DispatcherTimer _receiveFlushTimer;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private SerialPort? _serialPort;
    private TcpClient? _tcpClient;
    private TcpListener? _tcpListener;
    private UdpClient? _udpClient;
    private IPEndPoint? _udpRemoteEndPoint;
    private CancellationTokenSource? _networkCancellation;
    private TransportKind _activeTransport = TransportKind.None;
    private long _sentBytes;
    private long _recvBytes;
    private int _errorFrames;
    private CommandPreset? _selectedCommand;
    private ProtocolPreset? _selectedProtocolPreset;
    private bool _suppressModeConversion;
    private bool _suppressCommandModeConversion;
    private string _sendDisplayMode = "ASCII";
    private string _commandDisplayMode = "ASCII";
    private string _logDisplayMode = "ASCII";

    public MainWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            var source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            source?.AddHook(WindowMessageHook);
        };
        LogListBox.ItemsSource = _logItems;
        _receiveFlushTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(60)
        };
        _receiveFlushTimer.Tick += ReceiveFlushTimer_Tick;
        _receiveFlushTimer.Start();
        Closing += (_, _) =>
        {
            _receiveFlushTimer.Stop();
            Disconnect(false);
        };
        RefreshPortsButton_Click(null, null);
        LoadCommands();
        LoadProtocolPresets();
        RenderCommands();
        UpdateStats();
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        ConstrainWindowToWorkArea();
        UpdateWindowChrome();
        UpdateCrcControls();
        TransportModeComboBox_SelectionChanged(TransportModeComboBox, null!);
    }

    private void MainWindow_StateChanged(object? sender, EventArgs e)
    {
        UpdateWindowChrome();
    }

    private void RefreshPortsButton_Click(object? sender, RoutedEventArgs? e)
    {
        RefreshPorts();
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            e.Handled = true;
            return;
        }

        if (WindowState == WindowState.Maximized)
        {
            var mousePosition = e.GetPosition(this);
            var horizontalRatio = ActualWidth > 0 ? mousePosition.X / ActualWidth : 0.5;
            var screenPoint = PointToScreen(mousePosition);
            WindowState = WindowState.Normal;
            Left = screenPoint.X - RestoreBounds.Width * horizontalRatio;
            Top = Math.Max(SystemParameters.WorkArea.Top, screenPoint.Y - 20);
            DragMove();
            return;
        }

        DragMove();
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void MaximizeButton_Click(object sender, RoutedEventArgs e)
    {
        ToggleMaximize();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void TransportModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        var mode = GetSelectedTransport();
        SerialSettingsPanel.Visibility = mode == TransportKind.Serial ? Visibility.Visible : Visibility.Collapsed;
        NetworkSettingsPanel.Visibility = mode == TransportKind.Serial ? Visibility.Collapsed : Visibility.Visible;
        NetworkHostTextBox.IsEnabled = mode is TransportKind.TcpClient or TransportKind.Udp;
        RemotePortTextBox.IsEnabled = mode is TransportKind.TcpClient or TransportKind.Udp;
        LocalPortTextBox.IsEnabled = mode is TransportKind.TcpServer or TransportKind.Udp;
        NetworkModeHintText.Text = mode switch
        {
            TransportKind.TcpClient => "主动连接远程 TCP 服务",
            TransportKind.TcpServer => "监听本地端口，等待一个客户端连接",
            TransportKind.Udp => "绑定本地端口，并向远程地址发送数据",
            _ => string.Empty
        };
        ConnectButton.Content = mode switch
        {
            TransportKind.TcpServer => "开始监听",
            TransportKind.Udp => "打开 UDP",
            _ => "连接设备"
        };
    }

    private void UpdateWindowChrome()
    {
        var maximized = WindowState == WindowState.Maximized;
        MaximizeButton.Content = maximized ? "❐" : "□";
        MaximizeButton.ToolTip = maximized ? "还原" : "最大化";
        BorderThickness = maximized ? new Thickness(7) : new Thickness(0);
    }

    private void ConstrainWindowToWorkArea()
    {
        var workArea = SystemParameters.WorkArea;
        Width = Math.Min(Width, workArea.Width);
        Height = Math.Min(Height, workArea.Height);
        Left = workArea.Left + Math.Max(0, (workArea.Width - Width) / 2);
        Top = workArea.Top + Math.Max(0, (workArea.Height - Height) / 2);
    }

    private static IntPtr WindowMessageHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int wmGetMinMaxInfo = 0x0024;
        if (msg != wmGetMinMaxInfo)
        {
            return IntPtr.Zero;
        }

        var minMaxInfo = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        var monitor = MonitorFromWindow(hwnd, 2);
        if (monitor != IntPtr.Zero)
        {
            var monitorInfo = new MonitorInfo
            {
                Size = Marshal.SizeOf<MonitorInfo>()
            };
            if (GetMonitorInfo(monitor, ref monitorInfo))
            {
                var workArea = monitorInfo.WorkArea;
                var monitorArea = monitorInfo.MonitorArea;
                minMaxInfo.MaxPosition.X = Math.Abs(workArea.Left - monitorArea.Left);
                minMaxInfo.MaxPosition.Y = Math.Abs(workArea.Top - monitorArea.Top);
                minMaxInfo.MaxSize.X = Math.Abs(workArea.Right - workArea.Left);
                minMaxInfo.MaxSize.Y = Math.Abs(workArea.Bottom - workArea.Top);
            }
        }

        Marshal.StructureToPtr(minMaxInfo, lParam, true);
        handled = true;
        return IntPtr.Zero;
    }

    private void RefreshPorts()
    {
        try
        {
            var selectedPort = (PortComboBox.SelectedItem as SerialPortOption)?.PortName;
            var ports = SerialPort.GetPortNames().OrderBy(x => x).ToArray();
            var friendlyNames = ReadSerialFriendlyNames();
            PortComboBox.Items.Clear();
            foreach (var port in ports)
            {
                friendlyNames.TryGetValue(port, out var friendlyName);
                PortComboBox.Items.Add(new SerialPortOption(port, friendlyName ?? ClassifySerialPort(port)));
            }
            if (ports.Length > 0)
            {
                PortComboBox.SelectedItem = PortComboBox.Items
                    .OfType<SerialPortOption>()
                    .FirstOrDefault(x => x.PortName.Equals(selectedPort, StringComparison.OrdinalIgnoreCase))
                    ?? PortComboBox.Items[0];
            }
            else
            {
                PortComboBox.Items.Add(new SerialPortOption(string.Empty, "没有可用串口"));
                PortComboBox.SelectedIndex = 0;
            }

            AppendLog("系统", $"已刷新串口列表，共找到 {ports.Length} 个端口。", GetColor("蓝色"));
            if (!IsTransportConnected)
            {
                StatusPortText.Text = $"设备：{(ports.Length > 0 ? PortComboBox.SelectedItem : "未选择")}";
            }
        }
        catch (Exception ex)
        {
            AppendLog("错误", "刷新串口失败：" + ex.Message, GetColor("红色"));
        }
    }

    private async void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsTransportConnected)
        {
            Disconnect();
            return;
        }

        try
        {
            var mode = GetSelectedTransport();
            if (mode == TransportKind.Serial)
            {
                ConnectSerial();
            }
            else
            {
                await ConnectNetworkAsync(mode);
            }
            SetConnectionUi(true);
        }
        catch (Exception ex)
        {
            Disconnect(false);
            AppendLog("错误", "连接失败：" + ex.Message, GetColor("红色"));
        }
    }

    private void ConnectSerial()
    {
        if (PortComboBox.SelectedItem is not SerialPortOption option || string.IsNullOrWhiteSpace(option.PortName))
        {
            throw new InvalidOperationException("请先选择一个有效的串口设备。");
        }

        var baud = ReadComboInt(BaudRateComboBox, 115200);
        var dataBits = ReadComboInt(DataBitsComboBox, 8);
        var parity = Enum.TryParse<Parity>(ReadComboText(ParityComboBox, "None"), true, out var parityValue) ? parityValue : Parity.None;
        var stopBits = ReadComboText(StopBitsComboBox, "1") switch
        {
            "1.5" => StopBits.OnePointFive,
            "2" => StopBits.Two,
            _ => StopBits.One
        };
        var serialPort = new SerialPort(option.PortName, baud, parity, dataBits, stopBits)
        {
            ReadBufferSize = 64 * 1024,
            WriteBufferSize = 16 * 1024,
            ReadTimeout = 500,
            WriteTimeout = 1000,
            DtrEnable = DtrCheckBox.IsChecked == true,
            RtsEnable = RtsCheckBox.IsChecked == true
        };
        _serialPort = serialPort;
        serialPort.DataReceived += SerialPort_DataReceived;
        serialPort.ErrorReceived += SerialPort_ErrorReceived;
        serialPort.Open();
        _activeTransport = TransportKind.Serial;
        StatusBaudText.Text = $"参数：{baud} {dataBits}{ParityAbbreviation(parity)}{StopBitsText(stopBits)}";
        StatusPortText.Text = $"设备：{option.PortName}";
        AppendLog("系统", $"已连接 {option.DisplayName}，{baud} {dataBits}{ParityAbbreviation(parity)}{StopBitsText(stopBits)}。", GetColor("绿色"));
    }

    private async Task ConnectNetworkAsync(TransportKind mode)
    {
        var remotePort = ParsePort(RemotePortTextBox.Text, "远程端口");
        var localPort = ParsePort(LocalPortTextBox.Text, "本地端口");
        _networkCancellation = new CancellationTokenSource();

        if (mode == TransportKind.TcpClient)
        {
            _tcpClient = new TcpClient();
            await _tcpClient.ConnectAsync(NetworkHostTextBox.Text.Trim(), remotePort);
            _activeTransport = mode;
            _ = ReceiveTcpLoopAsync(_tcpClient, _networkCancellation.Token);
            StatusPortText.Text = $"TCP：{NetworkHostTextBox.Text.Trim()}:{remotePort}";
            StatusBaudText.Text = "模式：TCP 客户端";
            AppendLog("系统", $"TCP 已连接 {NetworkHostTextBox.Text.Trim()}:{remotePort}", GetColor("绿色"));
        }
        else if (mode == TransportKind.TcpServer)
        {
            _tcpListener = new TcpListener(IPAddress.Any, localPort);
            _tcpListener.Start();
            _activeTransport = mode;
            _ = AcceptTcpClientAsync(_networkCancellation.Token);
            StatusPortText.Text = $"监听：0.0.0.0:{localPort}";
            StatusBaudText.Text = "模式：TCP 服务端";
            AppendLog("系统", $"TCP 服务端正在监听端口 {localPort}", GetColor("绿色"));
        }
        else
        {
            _udpClient = new UdpClient(localPort);
            _udpRemoteEndPoint = new IPEndPoint(await ResolveAddressAsync(NetworkHostTextBox.Text.Trim()), remotePort);
            _activeTransport = mode;
            _ = ReceiveUdpLoopAsync(_networkCancellation.Token);
            StatusPortText.Text = $"UDP：{NetworkHostTextBox.Text.Trim()}:{remotePort}";
            StatusBaudText.Text = $"本地端口：{localPort}";
            AppendLog("系统", $"UDP 已打开，本地 {localPort} → {_udpRemoteEndPoint}", GetColor("绿色"));
        }
    }

    private void Disconnect(bool writeLog = true)
    {
        try
        {
            if (_serialPort != null)
            {
                _serialPort.DataReceived -= SerialPort_DataReceived;
                _serialPort.ErrorReceived -= SerialPort_ErrorReceived;
                _serialPort.Close();
            }
            _networkCancellation?.Cancel();
            _tcpClient?.Close();
            _tcpListener?.Stop();
            _udpClient?.Close();
        }
        catch { }
        finally
        {
            _serialPort?.Dispose();
            _serialPort = null;
            _tcpClient?.Dispose();
            _tcpClient = null;
            _tcpListener = null;
            _udpClient?.Dispose();
            _udpClient = null;
            _udpRemoteEndPoint = null;
            _networkCancellation?.Dispose();
            _networkCancellation = null;
            _activeTransport = TransportKind.None;
            while (_receiveQueue.TryDequeue(out _)) { }
            SetConnectionUi(false);
            StatusBaudText.Text = "参数：未连接";
            StatusPortText.Text = "设备：未选择";
            if (writeLog)
            {
                AppendLog("系统", "串口已断开。", GetColor("蓝色"));
            }
        }
    }

    private void SerialPort_DataReceived(object sender, SerialDataReceivedEventArgs e)
    {
        try
        {
            if (sender is not SerialPort port || !port.IsOpen)
            {
                return;
            }

            var bytesToRead = port.BytesToRead;
            if (bytesToRead <= 0)
            {
                return;
            }

            var bytes = new byte[bytesToRead];
            var read = port.Read(bytes, 0, bytes.Length);
            if (read <= 0)
            {
                return;
            }

            if (read != bytes.Length)
            {
                Array.Resize(ref bytes, read);
            }

            _receiveQueue.Enqueue(bytes);
            Interlocked.Add(ref _recvBytes, read);
        }
        catch (Exception ex)
        {
            if (_serialPort is { IsOpen: true })
            {
                Interlocked.Increment(ref _errorFrames);
                Dispatcher.BeginInvoke(new Action(() => AppendLog("错误", "接收失败：" + ex.Message, GetColor("红色"))));
            }
        }
    }

    private void SerialPort_ErrorReceived(object sender, SerialErrorReceivedEventArgs e)
    {
        Interlocked.Increment(ref _errorFrames);
        Dispatcher.BeginInvoke(new Action(() =>
        {
            UpdateStats();
            AppendLog("串口错误", e.EventType.ToString(), GetColor("红色"));
        }));
    }

    private async Task AcceptTcpClientAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var client = await _tcpListener!.AcceptTcpClientAsync(cancellationToken);
                _tcpClient?.Dispose();
                _tcpClient = client;
                await Dispatcher.BeginInvoke(new Action(() =>
                    AppendLog("系统", $"TCP 客户端已接入：{client.Client.RemoteEndPoint}", GetColor("绿色"))));
                await ReceiveTcpLoopAsync(client, cancellationToken);
                await Dispatcher.BeginInvoke(new Action(() =>
                    AppendLog("系统", "TCP 客户端已断开，继续等待连接。", GetColor("黄色"))));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ReportNetworkError("TCP 监听失败", ex);
        }
    }

    private async Task ReceiveTcpLoopAsync(TcpClient client, CancellationToken cancellationToken)
    {
        try
        {
            var stream = client.GetStream();
            var buffer = new byte[8192];
            while (!cancellationToken.IsCancellationRequested)
            {
                var read = await stream.ReadAsync(buffer, cancellationToken);
                if (read == 0)
                {
                    break;
                }
                QueueReceivedBytes(buffer.AsSpan(0, read).ToArray());
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ReportNetworkError("TCP 接收失败", ex);
        }
    }

    private async Task ReceiveUdpLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var result = await _udpClient!.ReceiveAsync(cancellationToken);
                QueueReceivedBytes(result.Buffer);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ReportNetworkError("UDP 接收失败", ex);
        }
    }

    private void QueueReceivedBytes(byte[] bytes)
    {
        _receiveQueue.Enqueue(bytes);
        Interlocked.Add(ref _recvBytes, bytes.Length);
    }

    private void ReportNetworkError(string message, Exception ex)
    {
        if (_activeTransport == TransportKind.None)
        {
            return;
        }
        Interlocked.Increment(ref _errorFrames);
        Dispatcher.BeginInvoke(new Action(() => AppendLog("错误", $"{message}：{ex.Message}", GetColor("红色"))));
    }

    private void ReceiveFlushTimer_Tick(object? sender, EventArgs e)
    {
        if (_receiveQueue.IsEmpty)
        {
            return;
        }

        using var stream = new MemoryStream();
        while (_receiveQueue.TryDequeue(out var chunk))
        {
            stream.Write(chunk);
        }

        var bytes = stream.ToArray();
        ProtocolInputTextBox.Text = FormatHex(bytes);
        AppendDataLog("接收", bytes, GetReceiveColor());
        UpdateStats();
    }

    private void SendModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressModeConversion || !IsLoaded || SendTextBox == null)
        {
            _sendDisplayMode = ReadComboText(SendModeComboBox, "ASCII");
            return;
        }

        var newMode = ReadComboText(SendModeComboBox, "ASCII");
        if (newMode.Equals(_sendDisplayMode, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            var bytes = _sendDisplayMode.Equals("HEX", StringComparison.OrdinalIgnoreCase)
                ? ParseHex(SendTextBox.Text)
                : GetSelectedEncoding().GetBytes(SendTextBox.Text);
            SendTextBox.Text = newMode.Equals("HEX", StringComparison.OrdinalIgnoreCase)
                ? FormatHex(bytes)
                : GetSelectedEncoding().GetString(bytes);
            SendTextBox.CaretIndex = SendTextBox.Text.Length;
            _sendDisplayMode = newMode;
        }
        catch (Exception ex)
        {
            _suppressModeConversion = true;
            SendModeComboBox.SelectedIndex = _sendDisplayMode.Equals("HEX", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            _suppressModeConversion = false;
            AppendLog("错误", "模式转换失败：" + ex.Message, GetColor("红色"));
        }
    }

    private void ReceiveModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressModeConversion || !IsLoaded)
        {
            _logDisplayMode = ReadComboText(ReceiveModeComboBox, "ASCII");
            return;
        }

        _logDisplayMode = ReadComboText(ReceiveModeComboBox, "ASCII");
        RefreshDataLogDisplay();
    }

    private void CommandModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressCommandModeConversion || !IsLoaded || CommandTextTextBox == null)
        {
            _commandDisplayMode = ReadComboText(CommandModeComboBox, "ASCII");
            return;
        }

        var newMode = ReadComboText(CommandModeComboBox, "ASCII");
        if (newMode.Equals(_commandDisplayMode, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            var bytes = _commandDisplayMode.Equals("HEX", StringComparison.OrdinalIgnoreCase)
                ? ParseHex(CommandTextTextBox.Text)
                : GetSelectedEncoding().GetBytes(CommandTextTextBox.Text);
            CommandTextTextBox.Text = newMode.Equals("HEX", StringComparison.OrdinalIgnoreCase)
                ? FormatHex(bytes)
                : GetSelectedEncoding().GetString(bytes);
            CommandTextTextBox.CaretIndex = CommandTextTextBox.Text.Length;
            _commandDisplayMode = newMode;
        }
        catch (Exception ex)
        {
            _suppressCommandModeConversion = true;
            CommandModeComboBox.SelectedIndex = _commandDisplayMode.Equals("HEX", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            _suppressCommandModeConversion = false;
            AppendLog("错误", "快捷命令模式转换失败：" + ex.Message, GetColor("红色"));
        }
    }

    private async void SendButton_Click(object sender, RoutedEventArgs e)
    {
        var text = SendTextBox.Text;
        var mode = ((ComboBoxItem)SendModeComboBox.SelectedItem)?.Content?.ToString() ?? "ASCII";
        var autoNewLine = QuickNewLineCheckBox.IsChecked == true;
        await SendCommandAsync(text, mode.Equals("HEX", StringComparison.OrdinalIgnoreCase), autoNewLine, 1, 0);
    }

    private async Task SendCommandAsync(string text, bool hexMode, bool autoNewLine, int repeatCount, int delayMs)
    {
        if (!IsTransportConnected)
        {
            AppendLog("错误", "当前通道未连接，无法发送。", GetColor("红色"));
            return;
        }

        await _sendLock.WaitAsync();
        try
        {
            var contentBytes = hexMode ? ParseHex(text) : GetSelectedEncoding().GetBytes(text);
            if (contentBytes.Length == 0)
            {
                AppendLog("提示", "发送内容为空。", GetColor("黄色"));
                return;
            }

            var output = new List<byte>(contentBytes);
            if (AppendCrcCheckBox.IsChecked == true)
            {
                var crcBytes = CalculateSelectedChecksum(contentBytes, out var description);
                output.AddRange(crcBytes);
                CrcPreviewText.Text = description;
            }
            if (autoNewLine)
            {
                output.AddRange(Encoding.ASCII.GetBytes(ReadLineEnding()));
            }
            var bytes = output.ToArray();
            repeatCount = Math.Clamp(repeatCount, 1, 10000);
            delayMs = Math.Clamp(delayMs, 0, 60000);

            for (var i = 0; i < repeatCount; i++)
            {
                if (!IsTransportConnected)
                {
                    break;
                }

                await WriteTransportAsync(bytes);
                Interlocked.Add(ref _sentBytes, bytes.Length);
                AppendDataLog("发送", bytes, GetSendColor());
                UpdateStats();
                if (i + 1 < repeatCount && delayMs > 0)
                {
                    await Task.Delay(delayMs);
                }
            }
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _errorFrames);
            UpdateStats();
            AppendLog("错误", "发送失败：" + ex.Message, GetColor("红色"));
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task WriteTransportAsync(byte[] bytes)
    {
        switch (_activeTransport)
        {
            case TransportKind.Serial when _serialPort is { IsOpen: true } port:
                port.Write(bytes, 0, bytes.Length);
                break;
            case TransportKind.TcpClient or TransportKind.TcpServer when _tcpClient is { Connected: true } client:
                await client.GetStream().WriteAsync(bytes);
                break;
            case TransportKind.TcpServer:
                throw new InvalidOperationException("TCP 服务端尚未有客户端接入。");
            case TransportKind.Udp when _udpClient != null && _udpRemoteEndPoint != null:
                await _udpClient.SendAsync(bytes, _udpRemoteEndPoint);
                break;
            default:
                throw new InvalidOperationException("当前通道未连接。");
        }
    }

    private static byte[] ParseHex(string text)
    {
        text = text.Replace("0x", "", StringComparison.OrdinalIgnoreCase);
        var cleanedBuilder = new StringBuilder(text.Length);
        foreach (var character in text)
        {
            if (char.IsWhiteSpace(character) || character is ',' or ';' or '-' or '_' or ':')
            {
                continue;
            }
            if (!Uri.IsHexDigit(character))
            {
                throw new FormatException($"HEX 数据包含无效字符“{character}”。");
            }
            cleanedBuilder.Append(character);
        }

        var cleaned = cleanedBuilder.ToString();
        if (cleaned.Length == 0)
        {
            return Array.Empty<byte>();
        }
        if (cleaned.Length % 2 != 0)
        {
            throw new FormatException("HEX 数据必须由完整的两位字节组成。");
        }
        var bytes = new byte[cleaned.Length / 2];
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] = Convert.ToByte(cleaned.Substring(i * 2, 2), 16);
        }
        return bytes;
    }

    private static string FormatHex(IEnumerable<byte> bytes) => string.Join(" ", bytes.Select(x => x.ToString("X2")));

    private void AppendCrcCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        UpdateCrcControls();
    }

    private void CrcToEndCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        UpdateCrcControls();
    }

    private void CrcSettings_Changed(object sender, EventArgs e)
    {
        if (IsLoaded)
        {
            UpdateCrcPreview();
        }
    }

    private void UpdateCrcControls()
    {
        if (!IsLoaded)
        {
            return;
        }

        var enabled = AppendCrcCheckBox.IsChecked == true;
        CrcAlgorithmComboBox.IsEnabled = enabled;
        CrcStartTextBox.IsEnabled = enabled;
        CrcToEndCheckBox.IsEnabled = enabled;
        CrcEndTextBox.IsEnabled = enabled && CrcToEndCheckBox.IsChecked != true;
        CrcByteOrderComboBox.IsEnabled = enabled;
        UpdateCrcPreview();
    }

    private void UpdateCrcPreview()
    {
        if (AppendCrcCheckBox.IsChecked != true)
        {
            CrcPreviewText.Text = "校验未启用";
            return;
        }

        try
        {
            var hexMode = ReadComboText(SendModeComboBox, "ASCII").Equals("HEX", StringComparison.OrdinalIgnoreCase);
            var bytes = hexMode ? ParseHex(SendTextBox.Text) : GetSelectedEncoding().GetBytes(SendTextBox.Text);
            if (bytes.Length == 0)
            {
                CrcPreviewText.Text = "请输入数据";
                return;
            }
            _ = CalculateSelectedChecksum(bytes, out var description);
            CrcPreviewText.Text = description;
        }
        catch (Exception ex)
        {
            CrcPreviewText.Text = "校验设置有误：" + ex.Message;
        }
    }

    private byte[] CalculateSelectedChecksum(byte[] source, out string description)
    {
        var start = int.TryParse(CrcStartTextBox.Text, out var startValue) ? startValue : 1;
        var end = CrcToEndCheckBox.IsChecked == true
            ? source.Length
            : int.TryParse(CrcEndTextBox.Text, out var endValue) ? endValue : source.Length;
        if (start < 1 || start > source.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(start), $"CRC 起始位应在 1 到 {source.Length} 之间。");
        }
        if (end < start || end > source.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(end), $"CRC 结束位应在 {start} 到 {source.Length} 之间。");
        }

        var span = source.AsSpan(start - 1, end - start + 1);
        var algorithm = ReadComboText(CrcAlgorithmComboBox, "CRC-16/MODBUS");
        var lowByteFirst = ReadComboText(CrcByteOrderComboBox, "低字节在前") == "低字节在前";
        byte[] result;
        switch (algorithm)
        {
            case "CRC-16/MODBUS":
                result = ToChecksumBytes(CalculateCrc16Reflected(span, 0xFFFF, 0xA001), lowByteFirst);
                break;
            case "CRC-16/CCITT-FALSE":
                result = ToChecksumBytes(CalculateCrc16Normal(span, 0xFFFF, 0x1021), lowByteFirst);
                break;
            case "CRC-16/XMODEM":
                result = ToChecksumBytes(CalculateCrc16Normal(span, 0x0000, 0x1021), lowByteFirst);
                break;
            case "CRC-16/ARC":
                result = ToChecksumBytes(CalculateCrc16Reflected(span, 0x0000, 0xA001), lowByteFirst);
                break;
            case "CRC-8/MAXIM":
                result = new[] { CalculateCrc8Reflected(span, 0x00, 0x8C) };
                break;
            case "CRC-8/ATM":
                result = new[] { CalculateCrc8Normal(span, 0x00, 0x07) };
                break;
            case "SUM8":
                result = new[] { unchecked((byte)span.ToArray().Sum(x => x)) };
                break;
            default:
                result = new[] { span.ToArray().Aggregate((byte)0, (value, item) => (byte)(value ^ item)) };
                break;
        }

        description = $"{algorithm} [{start}-{end}] = {FormatHex(result)}";
        return result;
    }

    private static byte[] ToChecksumBytes(ushort value, bool lowByteFirst) =>
        lowByteFirst
            ? new[] { (byte)(value & 0xFF), (byte)(value >> 8) }
            : new[] { (byte)(value >> 8), (byte)(value & 0xFF) };

    private static ushort CalculateCrc16Reflected(ReadOnlySpan<byte> data, ushort initial, ushort polynomial)
    {
        var crc = initial;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (ushort)((crc & 1) != 0 ? (crc >> 1) ^ polynomial : crc >> 1);
            }
        }
        return crc;
    }

    private static ushort CalculateCrc16Normal(ReadOnlySpan<byte> data, ushort initial, ushort polynomial)
    {
        var crc = initial;
        foreach (var value in data)
        {
            crc ^= (ushort)(value << 8);
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (ushort)((crc & 0x8000) != 0 ? (crc << 1) ^ polynomial : crc << 1);
            }
        }
        return crc;
    }

    private static byte CalculateCrc8Reflected(ReadOnlySpan<byte> data, byte initial, byte polynomial)
    {
        var crc = initial;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (byte)((crc & 1) != 0 ? (crc >> 1) ^ polynomial : crc >> 1);
            }
        }
        return crc;
    }

    private static byte CalculateCrc8Normal(ReadOnlySpan<byte> data, byte initial, byte polynomial)
    {
        var crc = initial;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (byte)((crc & 0x80) != 0 ? (crc << 1) ^ polynomial : crc << 1);
            }
        }
        return crc;
    }

    private void AddCommandButton_Click(object sender, RoutedEventArgs e)
    {
        var command = new CommandPreset { Id = Guid.NewGuid().ToString("N"), Name = "新按键", CommandText = "AT+TEST", Mode = "ASCII", DelayMs = 100, RepeatCount = 1, AutoNewLine = true };
        _commands.Insert(0, command);
        _selectedCommand = command;
        SaveCommands();
        RenderCommands();
        LoadForm(command);
        AppendLog("系统", "已新增自定义按键。", GetColor("蓝色"));
    }

    private void SaveCommandButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedCommand == null) return;
        _selectedCommand.Name = CommandNameTextBox.Text;
        _selectedCommand.CommandText = CommandTextTextBox.Text;
        _selectedCommand.Mode = ((ComboBoxItem)CommandModeComboBox.SelectedItem)?.Content?.ToString() ?? "ASCII";
        _selectedCommand.AutoNewLine = AutoLineCheckBox.IsChecked == true;
        _selectedCommand.DelayMs = int.TryParse(DelayTextBox.Text, out var d) ? d : 100;
        _selectedCommand.RepeatCount = int.TryParse(RepeatTextBox.Text, out var r) ? r : 1;
        SaveCommands();
        RenderCommands();
        AppendLog("系统", $"已保存按键：{_selectedCommand.Name}", GetColor("绿色"));
    }

    private void DeleteCommandButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedCommand == null) return;
        _commands.Remove(_selectedCommand);
        SaveCommands();
        _selectedCommand = _commands.FirstOrDefault();
        if (_selectedCommand != null) LoadForm(_selectedCommand);
        RenderCommands();
        AppendLog("系统", "已删除当前按键。", GetColor("黄色"));
    }

    private void LoadCommands()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_configPath)!);
            if (!File.Exists(_configPath))
            {
                _commands.AddRange(new[]
                {
                    new CommandPreset { Id = "cmd-1", Name = "读版本", CommandText = "AT+VER?", Mode = "ASCII", DelayMs = 100, RepeatCount = 1, AutoNewLine = true },
                    new CommandPreset { Id = "cmd-2", Name = "查询状态", CommandText = "AT+STATUS?", Mode = "ASCII", DelayMs = 120, RepeatCount = 1, AutoNewLine = true },
                    new CommandPreset { Id = "cmd-3", Name = "重启设备", CommandText = "AT+RESET", Mode = "ASCII", DelayMs = 200, RepeatCount = 1, AutoNewLine = true },
                    new CommandPreset { Id = "cmd-4", Name = "回读数据", CommandText = "AT+READ", Mode = "ASCII", DelayMs = 80, RepeatCount = 1, AutoNewLine = false },
                });
                SaveCommands();
                return;
            }

            var json = File.ReadAllText(_configPath);
            var loaded = JsonSerializer.Deserialize<List<CommandPreset>>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (loaded != null && loaded.Count > 0)
            {
                _commands.AddRange(loaded);
            }
        }
        catch (Exception ex)
        {
            AppendLog("错误", "读取按键配置失败：" + ex.Message, GetColor("红色"));
        }
        finally
        {
            _selectedCommand = _commands.FirstOrDefault();
            if (_selectedCommand != null) LoadForm(_selectedCommand);
        }
    }

    private void SaveCommands()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_configPath)!);
            File.WriteAllText(_configPath, JsonSerializer.Serialize(_commands, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            AppendLog("错误", "保存按键配置失败：" + ex.Message, GetColor("红色"));
        }
    }

    private void RenderCommands()
    {
        CommandButtonPanel.Children.Clear();
        CommandCountText.Text = $"命令组 {_commands.Count}";

        foreach (var item in _commands)
        {
            var btn = new Button
            {
                Content = item.Name,
                Margin = new Thickness(6),
                Padding = new Thickness(10),
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(item.Name.Contains("状态") ? "#164e63" : item.Name.Contains("重启") ? "#78350f" : "#1f2937")),
                Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#334155")),
                BorderThickness = new Thickness(1),
                Tag = item
            };
            btn.Click += async (s, e) =>
            {
                _selectedCommand = item;
                LoadForm(item);
                _suppressModeConversion = true;
                SendModeComboBox.SelectedIndex = item.Mode.Equals("HEX", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
                _sendDisplayMode = item.Mode;
                SendTextBox.Text = item.CommandText;
                _suppressModeConversion = false;
                await SendCommandAsync(item.CommandText, item.Mode.Equals("HEX", StringComparison.OrdinalIgnoreCase), item.AutoNewLine, item.RepeatCount, item.DelayMs);
                AppendLog("系统", $"已执行按键：{item.Name}", GetColor("蓝色"));
            };
            CommandButtonPanel.Children.Add(btn);
        }
    }

    private void LoadForm(CommandPreset item)
    {
        _suppressCommandModeConversion = true;
        CommandNameTextBox.Text = item.Name;
        CommandModeComboBox.SelectedIndex = item.Mode.Equals("HEX", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        _commandDisplayMode = item.Mode;
        CommandTextTextBox.Text = item.CommandText;
        _suppressCommandModeConversion = false;
        AutoLineCheckBox.IsChecked = item.AutoNewLine;
        DelayTextBox.Text = item.DelayMs.ToString();
        RepeatTextBox.Text = item.RepeatCount.ToString();
    }

    private void UpdateStats()
    {
        SentCountText.Text = $"发送字节 {Interlocked.Read(ref _sentBytes):N0}";
        RecvCountText.Text = $"接收字节 {Interlocked.Read(ref _recvBytes):N0}";
        ErrorCountText.Text = $"通信错误 {Volatile.Read(ref _errorFrames):N0}";
        CommandCountText.Text = $"命令组 {_commands.Count}";
    }

    private void AppendLog(string category, string msg, SolidColorBrush color)
    {
        AppendLogCore(category, msg, color, null);
    }

    private void LoadProtocolPresets()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_protocolConfigPath)!);
            if (File.Exists(_protocolConfigPath))
            {
                var json = File.ReadAllText(_protocolConfigPath);
                var loaded = JsonSerializer.Deserialize<List<ProtocolPreset>>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (loaded != null)
                {
                    _protocolPresets.AddRange(loaded.Where(x => !string.IsNullOrWhiteSpace(x.RuleText)));
                }
            }

            if (_protocolPresets.Count == 0)
            {
                _protocolPresets.Add(new ProtocolPreset
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Name = "通用示例仪器",
                    RuleText = "{\"separator\":\" \",\"fields\":[{\"name\":\"设备ID\",\"start\":0,\"length\":1,\"type\":\"hex\"},{\"name\":\"温度\",\"start\":1,\"length\":1,\"type\":\"int\"}]}"
                });
                SaveProtocolPresets();
            }

            RefreshProtocolPresetCombo(_protocolPresets[0]);
        }
        catch (Exception ex)
        {
            AppendLog("错误", "读取协议规则失败：" + ex.Message, GetColor("红色"));
        }
    }

    private void SaveProtocolPresets()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_protocolConfigPath)!);
        File.WriteAllText(_protocolConfigPath, JsonSerializer.Serialize(_protocolPresets, new JsonSerializerOptions { WriteIndented = true }));
    }

    private void RefreshProtocolPresetCombo(ProtocolPreset? selected)
    {
        ProtocolPresetComboBox.ItemsSource = null;
        ProtocolPresetComboBox.ItemsSource = _protocolPresets;
        ProtocolPresetComboBox.SelectedItem = selected ?? _protocolPresets.FirstOrDefault();
    }

    private void ProtocolPresetComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ProtocolPresetComboBox.SelectedItem is not ProtocolPreset preset)
        {
            return;
        }

        _selectedProtocolPreset = preset;
        ProtocolPresetNameTextBox.Text = preset.Name;
        ProtocolRuleTextBox.Text = preset.RuleText;
    }

    private void AddProtocolPresetButton_Click(object sender, RoutedEventArgs e)
    {
        var preset = new ProtocolPreset
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = $"新仪器规则 {_protocolPresets.Count + 1}",
            RuleText = ProtocolRuleTextBox.Text
        };
        _protocolPresets.Add(preset);
        SaveProtocolPresets();
        RefreshProtocolPresetCombo(preset);
        AppendLog("系统", $"已新增协议规则：{preset.Name}", GetColor("蓝色"));
    }

    private void SaveProtocolPresetButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProtocolPreset == null)
        {
            return;
        }

        try
        {
            _ = JsonSerializer.Deserialize<ProtocolRule>(ProtocolRuleTextBox.Text, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? throw new JsonException("规则内容不能为空。");
            _selectedProtocolPreset.Name = string.IsNullOrWhiteSpace(ProtocolPresetNameTextBox.Text)
                ? "未命名仪器"
                : ProtocolPresetNameTextBox.Text.Trim();
            _selectedProtocolPreset.RuleText = ProtocolRuleTextBox.Text;
            SaveProtocolPresets();
            RefreshProtocolPresetCombo(_selectedProtocolPreset);
            AppendLog("系统", $"已保存协议规则：{_selectedProtocolPreset.Name}", GetColor("绿色"));
        }
        catch (Exception ex)
        {
            AppendLog("错误", "协议规则无法保存：" + ex.Message, GetColor("红色"));
        }
    }

    private void DeleteProtocolPresetButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProtocolPreset == null)
        {
            return;
        }

        var deletedName = _selectedProtocolPreset.Name;
        _protocolPresets.Remove(_selectedProtocolPreset);
        if (_protocolPresets.Count == 0)
        {
            _protocolPresets.Add(new ProtocolPreset
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = "通用示例仪器",
                RuleText = "{\"separator\":\" \",\"fields\":[]}"
            });
        }
        SaveProtocolPresets();
        RefreshProtocolPresetCombo(_protocolPresets[0]);
        AppendLog("系统", $"已删除协议规则：{deletedName}", GetColor("黄色"));
    }

    private void ImportProtocolJsonButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "导入协议规则 JSON",
            Filter = "JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*",
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            var json = File.ReadAllText(dialog.FileName, Encoding.UTF8);
            var imported = ParseImportedProtocolJson(json, Path.GetFileNameWithoutExtension(dialog.FileName));
            if (imported.Count == 0)
            {
                throw new JsonException("文件中没有找到可用的协议规则。");
            }

            foreach (var preset in imported)
            {
                var existing = _protocolPresets.FirstOrDefault(x => x.Name.Equals(preset.Name, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    existing.RuleText = preset.RuleText;
                }
                else
                {
                    _protocolPresets.Add(preset);
                }
            }
            SaveProtocolPresets();
            var selected = _protocolPresets.First(x => x.Name.Equals(imported[0].Name, StringComparison.OrdinalIgnoreCase));
            RefreshProtocolPresetCombo(selected);
            AppendLog("系统", $"已从 {Path.GetFileName(dialog.FileName)} 导入 {imported.Count} 套协议规则。", GetColor("绿色"));
        }
        catch (Exception ex)
        {
            AppendLog("错误", "导入协议规则失败：" + ex.Message, GetColor("红色"));
        }
    }

    private void ExportProtocolJsonButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProtocolPreset == null)
        {
            return;
        }

        try
        {
            var rule = JsonSerializer.Deserialize<JsonElement>(ProtocolRuleTextBox.Text);
            var dialog = new SaveFileDialog
            {
                Title = "导出协议规则 JSON",
                Filter = "JSON 文件 (*.json)|*.json",
                FileName = MakeSafeFileName(ProtocolPresetNameTextBox.Text) + ".json",
                DefaultExt = ".json",
                AddExtension = true
            };
            if (dialog.ShowDialog(this) != true)
            {
                return;
            }

            var export = new ProtocolExportFile
            {
                Name = string.IsNullOrWhiteSpace(ProtocolPresetNameTextBox.Text) ? "未命名仪器" : ProtocolPresetNameTextBox.Text.Trim(),
                Rule = rule
            };
            File.WriteAllText(dialog.FileName, JsonSerializer.Serialize(export, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
            AppendLog("系统", $"协议规则已导出：{Path.GetFileName(dialog.FileName)}", GetColor("绿色"));
        }
        catch (Exception ex)
        {
            AppendLog("错误", "导出协议规则失败：" + ex.Message, GetColor("红色"));
        }
    }

    private static List<ProtocolPreset> ParseImportedProtocolJson(string json, string fallbackName)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var presets = new List<ProtocolPreset>();

        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in root.EnumerateArray())
            {
                presets.Add(ParseImportedProtocolElement(element, fallbackName));
            }
            return presets;
        }

        if (TryGetPropertyIgnoreCase(root, "protocols", out var protocolArray) && protocolArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in protocolArray.EnumerateArray())
            {
                presets.Add(ParseImportedProtocolElement(element, fallbackName));
            }
            return presets;
        }

        presets.Add(ParseImportedProtocolElement(root, fallbackName));
        return presets;
    }

    private static ProtocolPreset ParseImportedProtocolElement(JsonElement element, string fallbackName)
    {
        var name = TryGetPropertyIgnoreCase(element, "name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String
            ? nameElement.GetString()
            : fallbackName;
        JsonElement ruleElement;

        if (TryGetPropertyIgnoreCase(element, "rule", out var rule))
        {
            ruleElement = rule;
        }
        else if (TryGetPropertyIgnoreCase(element, "ruleText", out var ruleText))
        {
            if (ruleText.ValueKind != JsonValueKind.String)
            {
                throw new JsonException("ruleText 必须是 JSON 字符串。");
            }
            using var nestedDocument = JsonDocument.Parse(ruleText.GetString() ?? string.Empty);
            ruleElement = nestedDocument.RootElement.Clone();
        }
        else if (TryGetPropertyIgnoreCase(element, "fields", out _) || TryGetPropertyIgnoreCase(element, "cases", out _))
        {
            ruleElement = element;
        }
        else
        {
            throw new JsonException("规则必须包含 rule、ruleText 或 fields。");
        }

        _ = JsonSerializer.Deserialize<ProtocolRule>(ruleElement.GetRawText(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new JsonException("协议规则内容无效。");
        return new ProtocolPreset
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = string.IsNullOrWhiteSpace(name) ? fallbackName : name!,
            RuleText = JsonSerializer.Serialize(ruleElement, new JsonSerializerOptions { WriteIndented = true })
        };
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string propertyName, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name.Equals(propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    private static string MakeSafeFileName(string name)
    {
        var safeName = string.IsNullOrWhiteSpace(name) ? "protocol-rule" : name.Trim();
        foreach (var invalidCharacter in Path.GetInvalidFileNameChars())
        {
            safeName = safeName.Replace(invalidCharacter, '_');
        }
        return safeName;
    }

    private void AppendDataLog(string category, byte[] bytes, SolidColorBrush color)
    {
        AppendLogCore(category, FormatDataForLog(bytes), color, bytes.ToArray());
    }

    private void AppendLogCore(string category, string msg, SolidColorBrush color, byte[]? rawBytes)
    {
        var kind = category == "发送"
            ? LogKind.Send
            : category == "接收"
                ? LogKind.Receive
                : LogKind.System;
        var isSend = kind == LogKind.Send;
        var isReceive = kind == LogKind.Receive;
        var isSystem = kind == LogKind.System;
        var bubbleColor = isSend
            ? new SolidColorBrush(Color.FromRgb(37, 99, 235))
            : isReceive
                ? new SolidColorBrush(Color.FromRgb(30, 41, 59))
                : new SolidColorBrush(Color.FromRgb(15, 23, 42));

        _logItems.Add(new LogEntry
        {
            Time = DateTime.Now.ToString("HH:mm:ss"),
            Category = category,
            Message = msg,
            RawBytes = rawBytes,
            Alignment = isSend ? HorizontalAlignment.Right : isReceive ? HorizontalAlignment.Left : HorizontalAlignment.Center,
            CornerRadius = isSend ? new CornerRadius(14, 4, 14, 14) : isReceive ? new CornerRadius(4, 14, 14, 14) : new CornerRadius(12),
            BubblePadding = isSystem ? new Thickness(8, 4, 8, 4) : new Thickness(12, 8, 12, 8),
            ItemMargin = isSystem ? new Thickness(0, 2, 0, 2) : new Thickness(0, 4, 0, 4),
            MessageMargin = isSystem ? new Thickness(0, 2, 0, 0) : new Thickness(0, 4, 0, 0),
            MaxWidth = isSystem ? 420 : 680,
            MetaFontSize = isSystem ? 9 : 11,
            MessageFontSize = isSystem ? 11 : 13,
            BackColor = bubbleColor,
            BorderColor = isSend ? new SolidColorBrush(Color.FromRgb(59, 130, 246)) : new SolidColorBrush(Color.FromRgb(51, 65, 85)),
            MetaColor = color,
            ForeColor = Brushes.White
        });
        while (_logItems.Count > 1000) _logItems.RemoveAt(0);
        if (AutoScrollCheckBox.IsChecked == true && _logItems.Count > 0)
        {
            LogListBox.ScrollIntoView(_logItems[^1]);
        }
    }

    private void RefreshDataLogDisplay()
    {
        foreach (var entry in _logItems.Where(x => x.RawBytes != null))
        {
            entry.Message = FormatDataForLog(entry.RawBytes!);
        }
        LogListBox.Items.Refresh();
        if (AutoScrollCheckBox.IsChecked == true && _logItems.Count > 0)
        {
            LogListBox.ScrollIntoView(_logItems[^1]);
        }
    }

    private string FormatDataForLog(byte[] bytes)
    {
        if (_logDisplayMode.Equals("HEX", StringComparison.OrdinalIgnoreCase))
        {
            return FormatHex(bytes);
        }

        var text = GetSelectedEncoding().GetString(bytes);
        return ShowLineBreaksCheckBox.IsChecked == true
            ? text
            : text.Replace("\r", "\\r").Replace("\n", "\\n");
    }

    private Encoding GetSelectedEncoding() =>
        Encoding.GetEncoding(ReadComboText(EncodingComboBox, "UTF-8"));

    private void ClearLogButton_Click(object sender, RoutedEventArgs e)
    {
        _logItems.Clear();
    }

    private void ClearStatsButton_Click(object sender, RoutedEventArgs e)
    {
        Interlocked.Exchange(ref _sentBytes, 0);
        Interlocked.Exchange(ref _recvBytes, 0);
        Interlocked.Exchange(ref _errorFrames, 0);
        UpdateStats();
    }

    private void SetConnectionUi(bool connected)
    {
        StatusText.Text = connected
            ? _activeTransport switch
            {
                TransportKind.TcpServer => "监听中",
                TransportKind.Udp => "UDP 已打开",
                _ => "已连接"
            }
            : "未连接";
        ConnectButton.Content = connected ? "断开连接" : GetSelectedTransport() == TransportKind.TcpServer ? "开始监听" : "连接设备";
        TransportModeComboBox.IsEnabled = !connected;
        PortComboBox.IsEnabled = !connected;
        BaudRateComboBox.IsEnabled = !connected;
        DataBitsComboBox.IsEnabled = !connected;
        ParityComboBox.IsEnabled = !connected;
        StopBitsComboBox.IsEnabled = !connected;
        RefreshPortsButton.IsEnabled = !connected;
        NetworkHostTextBox.IsEnabled = !connected && GetSelectedTransport() is TransportKind.TcpClient or TransportKind.Udp;
        RemotePortTextBox.IsEnabled = !connected && GetSelectedTransport() is TransportKind.TcpClient or TransportKind.Udp;
        LocalPortTextBox.IsEnabled = !connected && GetSelectedTransport() is TransportKind.TcpServer or TransportKind.Udp;
    }

    private bool IsTransportConnected => _activeTransport switch
    {
        TransportKind.Serial => _serialPort is { IsOpen: true },
        TransportKind.TcpClient => _tcpClient is { Connected: true },
        TransportKind.TcpServer => _tcpListener != null,
        TransportKind.Udp => _udpClient != null,
        _ => false
    };

    private TransportKind GetSelectedTransport() => ReadComboText(TransportModeComboBox, "串口设备") switch
    {
        "TCP 客户端" => TransportKind.TcpClient,
        "TCP 服务端" => TransportKind.TcpServer,
        "UDP 调试" => TransportKind.Udp,
        _ => TransportKind.Serial
    };

    private static int ParsePort(string text, string label)
    {
        if (!int.TryParse(text, out var port) || port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(label, $"{label}必须在 1 到 65535 之间。");
        }
        return port;
    }

    private static async Task<IPAddress> ResolveAddressAsync(string host)
    {
        if (IPAddress.TryParse(host, out var address))
        {
            return address;
        }
        var addresses = await Dns.GetHostAddressesAsync(host);
        return addresses.FirstOrDefault(x => x.AddressFamily == AddressFamily.InterNetwork)
            ?? addresses.FirstOrDefault()
            ?? throw new InvalidOperationException($"无法解析地址：{host}");
    }

    private static Dictionary<string, string> ReadSerialFriendlyNames()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var enumKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum");
            if (enumKey != null)
            {
                ScanDeviceRegistry(enumKey, result, 0);
            }
        }
        catch { }
        return result;
    }

    private static void ScanDeviceRegistry(RegistryKey key, Dictionary<string, string> result, int depth)
    {
        if (depth > 4)
        {
            return;
        }
        try
        {
            using var parameters = key.OpenSubKey("Device Parameters");
            var portName = parameters?.GetValue("PortName")?.ToString();
            if (!string.IsNullOrWhiteSpace(portName) && portName.StartsWith("COM", StringComparison.OrdinalIgnoreCase))
            {
                var friendlyName = key.GetValue("FriendlyName")?.ToString()
                    ?? key.GetValue("DeviceDesc")?.ToString()?.Split(';').LastOrDefault()
                    ?? ClassifySerialPort(portName);
                result[portName] = friendlyName.Replace($"({portName})", "", StringComparison.OrdinalIgnoreCase).Trim();
            }
            foreach (var subKeyName in key.GetSubKeyNames())
            {
                using var subKey = key.OpenSubKey(subKeyName);
                if (subKey != null)
                {
                    ScanDeviceRegistry(subKey, result, depth + 1);
                }
            }
        }
        catch { }
    }

    private static string ClassifySerialPort(string portName) => portName switch
    {
        _ when portName.Contains("BTH", StringComparison.OrdinalIgnoreCase) => "蓝牙标准串行端口",
        _ => "标准串行端口"
    };

    private static int ReadComboInt(ComboBox comboBox, int fallback) =>
        int.TryParse(ReadComboText(comboBox, fallback.ToString()), out var value) ? value : fallback;

    private static string ReadComboText(ComboBox comboBox, string fallback) =>
        (comboBox.SelectedItem as ComboBoxItem)?.Content?.ToString()
        ?? comboBox.SelectedItem?.ToString()
        ?? fallback;

    private string ReadLineEnding() => ReadComboText(LineEndingComboBox, "CRLF") switch
    {
        "CR" => "\r",
        "LF" => "\n",
        _ => "\r\n"
    };

    private static string ParityAbbreviation(Parity parity) => parity switch
    {
        Parity.Even => "E",
        Parity.Odd => "O",
        Parity.Mark => "M",
        Parity.Space => "S",
        _ => "N"
    };

    private static string StopBitsText(StopBits stopBits) => stopBits switch
    {
        StopBits.OnePointFive => "1.5",
        StopBits.Two => "2",
        _ => "1"
    };

    private SolidColorBrush GetSendColor()
    {
        return GetColor((SendColorComboBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "蓝色");
    }

    private SolidColorBrush GetReceiveColor()
    {
        return GetColor((ReceiveColorComboBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "绿色");
    }

    private static SolidColorBrush GetColor(string name)
    {
        return name switch
        {
            "绿色" => Brushes.LightGreen,
            "黄色" => Brushes.Khaki,
            "红色" => Brushes.OrangeRed,
            "青色" => Brushes.Cyan,
            "紫色" => Brushes.MediumPurple,
            "白色" => Brushes.White,
            _ => Brushes.SkyBlue,
        };
    }

    private void ParseButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var rule = JsonSerializer.Deserialize<ProtocolRule>(ProtocolRuleTextBox.Text, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new ProtocolRule();
            var bytes = ParseHex(ProtocolInputTextBox.Text);
            var sb = new StringBuilder();
            var fields = rule.Fields;
            if (rule.Cases is { Count: > 0 })
            {
                var matchedCase = rule.Cases.FirstOrDefault(item =>
                    item.Matches is { Count: > 0 } && item.Matches.All(match => ProtocolMatchIsValid(match, bytes)));
                if (matchedCase == null)
                {
                    throw new InvalidDataException("当前报文未匹配任何状态或测试数据类型。");
                }
                fields = matchedCase.Fields;
            }

            foreach (var field in fields ?? new List<ProtocolField>())
            {
                var value = ReadProtocolValue(bytes, field.Start, field.Length, field.Type);
                if (field.Trim)
                {
                    value = value.Trim();
                }
                if (field.Map != null && field.Map.TryGetValue(value, out var mappedValue))
                {
                    value = mappedValue;
                }
                if (!string.IsNullOrWhiteSpace(field.Unit))
                {
                    value += field.Unit;
                }
                sb.AppendLine($"{field.Name}: {value}");
            }
            ProtocolResultText.Text = sb.ToString();
        }
        catch (Exception ex)
        {
            ProtocolResultText.Text = "规则格式错误，请检查 JSON。" + ex.Message;
        }
    }

    private static bool ProtocolMatchIsValid(ProtocolMatch match, byte[] bytes)
    {
        var actualValue = ReadProtocolValue(bytes, match.Start, match.Length, match.Type);
        return actualValue.Equals(match.Value ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    private static string ReadProtocolValue(byte[] bytes, int start, int length, string? type)
    {
        if (start < 0 || length < 1 || start + length > bytes.Length)
        {
            throw new InvalidDataException($"字段范围 {start}-{start + length - 1} 超出报文长度 {bytes.Length}。");
        }

        var chunk = bytes.AsSpan(start, length).ToArray();
        if (type?.Equals("hex", StringComparison.OrdinalIgnoreCase) == true)
        {
            return FormatHex(chunk);
        }
        if (type?.Equals("int", StringComparison.OrdinalIgnoreCase) == true)
        {
            return chunk.Aggregate(0, (acc, value) => acc * 256 + value).ToString();
        }
        if (type?.Equals("ascii", StringComparison.OrdinalIgnoreCase) == true)
        {
            return Encoding.ASCII.GetString(chunk);
        }
        if (type?.Equals("mmss", StringComparison.OrdinalIgnoreCase) == true)
        {
            var timeText = Encoding.ASCII.GetString(chunk).Trim();
            return timeText.Length == 4 ? $"{timeText[..2]}分{timeText[2..]}秒" : timeText;
        }
        return string.Join(", ", chunk);
    }

    private sealed class LogEntry
    {
        public string Time { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public byte[]? RawBytes { get; set; }
        public HorizontalAlignment Alignment { get; set; }
        public CornerRadius CornerRadius { get; set; }
        public Thickness BubblePadding { get; set; }
        public Thickness ItemMargin { get; set; }
        public Thickness MessageMargin { get; set; }
        public double MaxWidth { get; set; }
        public double MetaFontSize { get; set; }
        public double MessageFontSize { get; set; }
        public SolidColorBrush BackColor { get; set; } = Brushes.Transparent;
        public SolidColorBrush BorderColor { get; set; } = Brushes.Transparent;
        public SolidColorBrush MetaColor { get; set; } = Brushes.LightGray;
        public SolidColorBrush ForeColor { get; set; } = Brushes.White;
    }

    private enum LogKind
    {
        Receive,
        Send,
        System
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint Reserved;
        public NativePoint MaxSize;
        public NativePoint MaxPosition;
        public NativePoint MinTrackSize;
        public NativePoint MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect MonitorArea;
        public NativeRect WorkArea;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo monitorInfo);

    private sealed class CommandPreset
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string CommandText { get; set; } = "";
        public string Mode { get; set; } = "ASCII";
        public bool AutoNewLine { get; set; }
        public int DelayMs { get; set; }
        public int RepeatCount { get; set; }
    }

    private sealed class ProtocolRule
    {
        public string? Separator { get; set; }
        public List<ProtocolField>? Fields { get; set; }
        public List<ProtocolCase>? Cases { get; set; }
    }

    private sealed class ProtocolCase
    {
        public string? Name { get; set; }
        public List<ProtocolMatch>? Matches { get; set; }
        public List<ProtocolField>? Fields { get; set; }
    }

    private sealed class ProtocolMatch
    {
        public int Start { get; set; }
        public int Length { get; set; }
        public string? Type { get; set; }
        public string? Value { get; set; }
    }

    private sealed class ProtocolPreset
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string RuleText { get; set; } = string.Empty;
    }

    private sealed class ProtocolExportFile
    {
        public string Name { get; set; } = string.Empty;
        public JsonElement Rule { get; set; }
    }

    private sealed class SerialPortOption
    {
        public SerialPortOption(string portName, string friendlyName)
        {
            PortName = portName;
            FriendlyName = friendlyName;
        }

        public string PortName { get; }
        public string FriendlyName { get; }
        public string DisplayName => string.IsNullOrWhiteSpace(PortName) ? FriendlyName : $"{PortName}  ·  {FriendlyName}";
        public override string ToString() => DisplayName;
    }

    private enum TransportKind
    {
        None,
        Serial,
        TcpClient,
        TcpServer,
        Udp
    }

    private sealed class ProtocolField
    {
        public string? Name { get; set; }
        public int Start { get; set; }
        public int Length { get; set; }
        public string? Type { get; set; }
        public bool Trim { get; set; }
        public Dictionary<string, string>? Map { get; set; }
        public string? Unit { get; set; }
    }
}
