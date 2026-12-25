using System.Collections.Concurrent;
using System.Text;
using DmCanStudio.Contracts;
using HighTorqueMotorPlugin.Protocol;
using HighTorqueMotorPlugin.Transports;

namespace HighTorqueMotorPlugin.Services;

public sealed record OfflineDecodedRow(long Sequence, ulong TimestampUs, string CanIdHex, byte MotorId, string QueryName, string Summary);

public sealed record OfflineDecodePage(
    string Path,
    long TotalRecords,
    bool IsComplete,
    int Page,
    int PageSize,
    IReadOnlyList<OfflineDecodedRow> Rows);

public sealed record TransportEndpoint(
    string Key,
    PanelText Label,
    bool IsSerial,
    bool IsAvailable,
    SerialAdapterKind SerialKind = SerialAdapterKind.Unknown,
    string PortName = "");

public sealed record ControlCommandRequest(
    byte MotorId,
    MotorMode Mode,
    MotorQuery Query,
    float Position,
    float Velocity,
    float Torque,
    float Acceleration,
    float Vd,
    float Vq,
    float Cd,
    float Cq,
    float Kp,
    float Kd,
    HighTorqueUnit Unit);

public sealed class HighTorqueBusService : IAsyncDisposable
{
    private static readonly TimeSpan OnlineTimeout = TimeSpan.FromSeconds(3.0);

    private readonly IExtensionContext _context;
    private readonly Func<PluginSettingsModel> _getSettings;
    private readonly Func<HighTorqueFrameFormat> _getFormat;
    private readonly Func<HighTorqueDataType> _getDataType;
    private readonly Func<HighTorqueUnit> _getUnit;
    private readonly Action<byte> _onMotorDiscovered;
    private readonly Action? _onChannelsChanged;
    private readonly Action<PanelText>? _onTransportDisconnected;

    private readonly SemaphoreSlim _busLock = new(1, 1);
    private readonly ConcurrentDictionary<byte, MotorRuntimeState> _motors = new();
    private readonly TrendBuffer _trends = new();
    private readonly TelemetryTreeCoordinator _telemetryCoordinator;

    private readonly object _channelLock = new();
    private IReadOnlyList<MonitorChannel> _channels = [];
    private IReadOnlyList<SerialPortDescriptor> _serialPorts = [];
    private string _selectedEndpointKey = string.Empty;
    private MonitorChannel? _activeHostChannel;
    private IHighTorqueTransport? _activeSerial;
    private IMonitorFrameStream? _rxStreamFd;
    private IMonitorFrameStream? _rxStreamClassic;
    private IDisposable? _channelSubscription;

    private readonly object _waiterLock = new();
    private CmdWaiter? _cmdWaiter;
    private SystemAckWaiter? _ackWaiter;
    private ScanCollector? _scanCollector;

    private CancellationTokenSource? _cts;
    private Task? _rxLoopTask;
    private Task? _pollLoopTask;
    private volatile bool _isPolling;
    private volatile int _pollIntervalMs = 50;
    private volatile bool _isPeriodicControlActive;
    private long _txCount;
    private long _rxCount;
    private long _droppedCount;
    private volatile bool _trendsPaused;
    private int _pollCursor;

    private readonly object _calLock = new();
    private CancellationTokenSource? _calCts;
    private CalibrationStateSnapshot _calibrationState = CalibrationStateSnapshot.Idle;

    public HighTorqueBusService(
        IExtensionContext context,
        Func<PluginSettingsModel> getSettings,
        Func<HighTorqueFrameFormat> getFormat,
        Func<HighTorqueDataType> getDataType,
        Func<HighTorqueUnit> getUnit,
        Action<byte> onMotorDiscovered,
        Action? onChannelsChanged = null,
        Action<PanelText>? onTransportDisconnected = null)
    {
        _context = context;
        _getSettings = getSettings;
        _getFormat = getFormat;
        _getDataType = getDataType;
        _getUnit = getUnit;
        _onMotorDiscovered = onMotorDiscovered;
        _onChannelsChanged = onChannelsChanged;
        _onTransportDisconnected = onTransportDisconnected;
        _telemetryCoordinator = new TelemetryTreeCoordinator(
            RefreshTelemetrySubtreeForCoordinatorAsync,
            (motorId, path, value, stamp) =>
            {
                if (!_trendsPaused)
                    _trends.RecordTreeValue(motorId, path, value, stamp);
            },
            () => _onChannelsChanged?.Invoke());
    }

    public TrendBuffer Trends => _trends;
    public TelemetryTreeCoordinator TelemetryCoordinator => _telemetryCoordinator;
    public long TxCount => Interlocked.Read(ref _txCount);
    public long RxCount => Interlocked.Read(ref _rxCount);
    public long DroppedCount => Interlocked.Read(ref _droppedCount);
    public bool IsPolling => _isPolling;
    public bool IsPeriodicControlActive => _isPeriodicControlActive;
    public bool TrendsPaused { get => _trendsPaused; set => _trendsPaused = value; }

    public CalibrationStateSnapshot CalibrationState
    {
        get { lock (_calLock) return _calibrationState; }
    }

    public bool IsCalibrating
    {
        get { lock (_calLock) return _calibrationState.IsRunning; }
    }

    public bool IsSerialConnected
    {
        get
        {
            lock (_channelLock) return _activeSerial is { IsConnected: true };
        }
    }

    public bool IsSelectedEndpointSerial
    {
        get
        {
            lock (_channelLock) return IsSerialKey(_selectedEndpointKey);
        }
    }

    public bool IsSelectedEndpointKnownHighTorqueSerial
    {
        get
        {
            lock (_channelLock)
            {
                if (!IsSerialKey(_selectedEndpointKey)) return false;
                var match = _serialPorts.FirstOrDefault(p => string.Equals(FormatSerialKey(p), _selectedEndpointKey, StringComparison.OrdinalIgnoreCase));
                return match?.IsKnownHighTorque == true;
            }
        }
    }

    public string ActiveEndpointLabel
    {
        get
        {
            lock (_channelLock)
            {
                if (_activeSerial is { IsConnected: true } ser)
                    return ser.Name;
                if (_activeHostChannel is { } hc)
                    return hc.DisplayName;
                if (!string.IsNullOrEmpty(_selectedEndpointKey))
                    return _selectedEndpointKey;
                return "None";
            }
        }
    }

    public void Start()
    {
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        _cts = cts;
        var ports = OperatingSystem.IsWindows() ? Win32SerialPort.ListPorts() : [];
        lock (_channelLock) _serialPorts = ports;
        var initial = _context.ReadMonitorState();
        UpdateChannels(initial.Channels);
        _channelSubscription = _context.SubscribeChannels(UpdateChannels);
        _rxLoopTask = Task.Run(() => RxPumpLoopAsync(token));
        _pollLoopTask = Task.Run(() => PollLoopAsync(token));
        _telemetryCoordinator.Start();
        _context.Log(PluginLogLevel.Info, $"HighTorqueBusService started (serial ports found: {_serialPorts.Count}).");
    }

    public async Task StopAsync()
    {
        _isPolling = false;
        _isPeriodicControlActive = false;
        CancelCalibrationInternal();

        await _telemetryCoordinator.StopAsync().ConfigureAwait(false);

        try { await _context.StopPeriodicAsync(CancellationToken.None).ConfigureAwait(false); }
        catch { /* ignore during shutdown */ }

        await DisconnectSerialAsync().ConfigureAwait(false);

        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            if (_rxLoopTask is not null)
            {
                try { await _rxLoopTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
            }
            if (_pollLoopTask is not null)
            {
                try { await _pollLoopTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
            }
            _cts.Dispose();
            _cts = null;
        }

        _channelSubscription?.Dispose();
        _channelSubscription = null;
        DisposeRxStreams();
        _context.Log(PluginLogLevel.Info, "HighTorqueBusService stopped.");
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _busLock.Dispose();
    }

    public static string FormatHostKey(CanAddress address) => $"host:{address.DeviceId}:{address.Channel}";

    public static string FormatSerialKey(SerialPortDescriptor port) => port.Kind switch
    {
        SerialAdapterKind.CommFdcan => $"commfdcan:{port.PortName}",
        _ => $"usbfdcan:{port.PortName}"
    };

    private static bool IsSerialKey(string key) =>
        key.StartsWith("usbfdcan:", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith("commfdcan:", StringComparison.OrdinalIgnoreCase);

    public IReadOnlyList<TransportEndpoint> GetEndpoints()
    {
        lock (_channelLock)
        {
            var list = new List<TransportEndpoint>();
            foreach (var c in _channels)
            {
                var fd = c.Info.Fd ? "FD" : "CAN";
                var on = c.Info.Enabled == true ? "ON" : "OFF";
                list.Add(new TransportEndpoint(
                    FormatHostKey(c.Info.Address),
                    new($"[Host] {c.DisplayName} ({fd}, {on})", $"[宿主] {c.DisplayName} ({(c.Info.Fd ? "FD" : "经典")}, {(c.Info.Enabled == true ? "已启用" : "未启用")})"),
                    IsSerial: false,
                    IsAvailable: c.Info.Connected && c.Info.Enabled == true));
            }

            foreach (var p in _serialPorts)
            {
                var key = FormatSerialKey(p);
                var isConn = _activeSerial is { IsConnected: true } && string.Equals(_selectedEndpointKey, key, StringComparison.OrdinalIgnoreCase);
                var suffix = isConn ? " [Connected]" : string.Empty;
                var suffixZh = isConn ? " [已连接]" : string.Empty;
                list.Add(new TransportEndpoint(
                    key,
                    new($"[COM] {p.DisplayLabelEn}{suffix}", $"[直连] {p.DisplayLabelZh}{suffixZh}"),
                    IsSerial: true,
                    IsAvailable: true,
                    SerialKind: p.Kind,
                    PortName: p.PortName));
            }

            return list;
        }
    }

    public string GetSelectedEndpointKey()
    {
        lock (_channelLock) return _selectedEndpointKey;
    }

    public int RefreshSerialPorts() => RefreshSerialPortsCore(notify: true);

    private int RefreshSerialPortsCore(bool notify)
    {
        var ports = OperatingSystem.IsWindows() ? Win32SerialPort.ListPorts() : [];
        lock (_channelLock)
        {
            _serialPorts = ports;
            var connected = _activeSerial is { IsConnected: true };
            if (string.IsNullOrEmpty(_selectedEndpointKey))
            {
                AutoSelectEndpointLocked();
            }
            else if (!connected && IsSerialKey(_selectedEndpointKey))
            {
                // If current selection disappeared or is a generic COM while a HighTorque adapter is now present, prefer the HighTorque adapter.
                var cur = ports.FirstOrDefault(p => string.Equals(FormatSerialKey(p), _selectedEndpointKey, StringComparison.OrdinalIgnoreCase));
                var preferred = ports.FirstOrDefault(p => p.IsKnownHighTorque);
                if (cur is null || (!cur.IsKnownHighTorque && preferred is not null))
                {
                    AutoSelectEndpointLocked();
                }
            }
        }
        if (notify) _onChannelsChanged?.Invoke();
        return ports.Count;
    }

    public void SelectEndpointByKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return;

        lock (_channelLock)
        {
            _selectedEndpointKey = key;
            if (key.StartsWith("host:", StringComparison.Ordinal))
            {
                var match = _channels.FirstOrDefault(c => string.Equals(FormatHostKey(c.Info.Address), key, StringComparison.Ordinal));
                if (match is not null)
                    RebindHostStreamsLocked(match);
            }
            else
            {
                _activeHostChannel = null;
                DisposeRxStreamsLocked();
            }
        }
        _onChannelsChanged?.Invoke();
    }

    public async Task ConnectSelectedSerialAsync(CancellationToken ct)
    {
        string key;
        SerialPortDescriptor? port;
        lock (_channelLock)
        {
            key = _selectedEndpointKey;
            if (!IsSerialKey(key))
                throw new LocalizedPluginException("Select a [COM] serial adapter endpoint first.", "请先在顶部选择一个 [直连] 串口设备。");
            port = _serialPorts.FirstOrDefault(p => string.Equals(FormatSerialKey(p), key, StringComparison.OrdinalIgnoreCase));
        }

        if (port is null)
        {
            var idx = key.IndexOf(':');
            var portName = idx >= 0 ? key[(idx + 1)..] : key;
            var kind = key.StartsWith("commfdcan:", StringComparison.OrdinalIgnoreCase)
                ? SerialAdapterKind.CommFdcan
                : SerialAdapterKind.UsbFdcan;
            port = new SerialPortDescriptor(portName, string.Empty, string.Empty, kind);
        }

        await DisconnectSerialAsync().ConfigureAwait(false);

        IHighTorqueTransport transport;
        if (key.StartsWith("commfdcan:", StringComparison.OrdinalIgnoreCase))
        {
            var comm = new CommFdcanSerialTransport(port.PortName);
            comm.FrameReceived += OnSerialFrameReceived;
            comm.Disconnected += reason => OnSerialUnexpectedDisconnect(comm, reason);
            try { await comm.OpenAsync(ct).ConfigureAwait(false); }
            catch
            {
                await comm.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            transport = comm;
        }
        else
        {
            var usb = new UsbFdcanSerialTransport(port.PortName);
            usb.FrameReceived += OnSerialFrameReceived;
            usb.Disconnected += reason => OnSerialUnexpectedDisconnect(usb, reason);
            try { usb.Open(); }
            catch
            {
                await usb.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            transport = usb;
        }

        lock (_channelLock)
        {
            _activeSerial = transport;
            _activeHostChannel = null;
            DisposeRxStreamsLocked();
        }
        _context.Log(PluginLogLevel.Info, $"Connected direct serial transport: {transport.Name}");
        _onChannelsChanged?.Invoke();
    }

    public async Task DisconnectSerialAsync()
    {
        IHighTorqueTransport? old;
        lock (_channelLock)
        {
            old = _activeSerial;
            _activeSerial = null;
        }
        if (old is not null)
        {
            old.FrameReceived -= OnSerialFrameReceived;
            await old.DisposeAsync().ConfigureAwait(false);
            _onChannelsChanged?.Invoke();
        }
    }

    private void OnSerialUnexpectedDisconnect(IHighTorqueTransport transport, string reason)
    {
        bool wasActive;
        lock (_channelLock)
        {
            wasActive = ReferenceEquals(_activeSerial, transport);
            if (wasActive) _activeSerial = null;
        }
        if (!wasActive) return;

        _isPolling = false;
        _isPeriodicControlActive = false;
        transport.FrameReceived -= OnSerialFrameReceived;
        _ = Task.Run(async () =>
        {
            try { await transport.DisposeAsync().ConfigureAwait(false); } catch { }
        });

        _context.Log(PluginLogLevel.Warning, $"Serial transport disconnected unexpectedly ({transport.Name}): {reason}");
        RefreshSerialPortsCore(notify: false);
        _onTransportDisconnected?.Invoke(new PanelText(
            $"Serial adapter {transport.Name} disconnected unexpectedly. Check USB cable and click Refresh Ports.",
            $"串口设备 {transport.Name} 已意外断开（可能已拔出 USB）。请检查连接后点击「刷新端口」。"));
        _onChannelsChanged?.Invoke();
    }

    private void OnSerialFrameReceived(CanRecord record)
    {
        ProcessRxRecord(record);
    }

    private void UpdateChannels(IReadOnlyList<MonitorChannel> channels)
    {
        lock (_channelLock)
        {
            _channels = channels;
            if (IsSerialKey(_selectedEndpointKey))
            {
                // Keep user's explicit serial selection (or connected serial port)
                _onChannelsChanged?.Invoke();
                return;
            }

            MonitorChannel? target = null;
            if (_selectedEndpointKey.StartsWith("host:", StringComparison.Ordinal))
            {
                target = channels.FirstOrDefault(c => string.Equals(FormatHostKey(c.Info.Address), _selectedEndpointKey, StringComparison.Ordinal));
            }
            target ??= channels.FirstOrDefault(c => c.Info.Connected && c.Info.Enabled == true);

            if (target is not null)
            {
                _selectedEndpointKey = FormatHostKey(target.Info.Address);
                if (_activeHostChannel?.ConnectionToken != target.ConnectionToken
                    || _activeHostChannel?.Info.Address != target.Info.Address
                    || _activeHostChannel?.Info.Fd != target.Info.Fd
                    || _activeHostChannel?.Info.Enabled != target.Info.Enabled)
                {
                    RebindHostStreamsLocked(target);
                }
            }
            else
            {
                _activeHostChannel = null;
                DisposeRxStreamsLocked();
                AutoSelectEndpointLocked();
            }
        }
        _onChannelsChanged?.Invoke();
    }

    private void AutoSelectEndpointLocked()
    {
        var enabledHost = _channels.FirstOrDefault(c => c.Info.Connected && c.Info.Enabled == true);
        if (enabledHost is not null)
        {
            _selectedEndpointKey = FormatHostKey(enabledHost.Info.Address);
            RebindHostStreamsLocked(enabledHost);
            return;
        }

        // Prefer known HighTorque adapters (UsbFdcan 0483:5740 or CommFdcan CAF1:FFFF)
        var preferredSerial = _serialPorts.FirstOrDefault(p => p.Kind is SerialAdapterKind.UsbFdcan or SerialAdapterKind.CommFdcan);
        if (preferredSerial is not null)
        {
            _selectedEndpointKey = FormatSerialKey(preferredSerial);
            return;
        }

        var anyHost = _channels.FirstOrDefault();
        if (anyHost is not null)
        {
            _selectedEndpointKey = FormatHostKey(anyHost.Info.Address);
            RebindHostStreamsLocked(anyHost);
            return;
        }

        var anySerial = _serialPorts.FirstOrDefault();
        if (anySerial is not null)
            _selectedEndpointKey = FormatSerialKey(anySerial);
    }

    private void RebindHostStreamsLocked(MonitorChannel channel)
    {
        _activeHostChannel = channel;
        DisposeRxStreamsLocked();

        if (!channel.Info.Connected)
            return;

        var watermark = _context.ReadMonitorState().Watermark;
        var addr = channel.Info.Address;
        var token = channel.ConnectionToken;

        if (channel.Info.Fd)
        {
            var qFd = new FrameMaskQuery(
                addr, token,
                Id: 0x00000000u, Mask: HighTorqueProtocol.IdSendFlag,
                Extended: true, Fd: true, Kind: FrameKind.Rx,
                AfterSequence: watermark, MinimumLength: 1, Capacity: 4096);
            _rxStreamFd = _context.ObserveFrames(qFd);
        }

        var qClassic = new FrameMaskQuery(
            addr, token,
            Id: 0x00000000u, Mask: HighTorqueProtocol.IdSendFlag,
            Extended: true, Fd: false, Kind: FrameKind.Rx,
            AfterSequence: watermark, MinimumLength: 1, Capacity: 4096);
        _rxStreamClassic = _context.ObserveFrames(qClassic);
    }

    private void DisposeRxStreams()
    {
        lock (_channelLock) DisposeRxStreamsLocked();
    }

    private void DisposeRxStreamsLocked()
    {
        (_rxStreamFd as IDisposable)?.Dispose();
        _rxStreamFd = null;
        (_rxStreamClassic as IDisposable)?.Dispose();
        _rxStreamClassic = null;
    }

    public MotorRuntimeState EnsureMotor(byte motorId, string alias = "")
    {
        var state = _motors.GetOrAdd(motorId, id => new MotorRuntimeState(id, alias));
        if (!string.IsNullOrEmpty(alias))
            state.SetAlias(alias);
        return state;
    }

    public void RemoveMotor(byte motorId)
    {
        _motors.TryRemove(motorId, out _);
        _telemetryCoordinator.ClearMotor(motorId);
    }

    public IReadOnlyList<MotorStateSnapshot> GetMotorSnapshots()
    {
        var now = DateTimeOffset.UtcNow;
        return _motors.Values
            .OrderBy(m => m.MotorId)
            .Select(m => m.Snapshot(now, OnlineTimeout))
            .ToList();
    }

    public MotorStateSnapshot? GetMotorSnapshot(byte motorId)
    {
        return _motors.TryGetValue(motorId, out var m)
            ? m.Snapshot(DateTimeOffset.UtcNow, OnlineTimeout)
            : null;
    }

    private (IHighTorqueTransport? Serial, MonitorChannel? Host, bool UseFd, bool UseBrs, HighTorqueDataType DataType) ResolveTxProfile()
    {
        IHighTorqueTransport? serial;
        MonitorChannel? host;
        string selKey;
        lock (_channelLock)
        {
            serial = _activeSerial;
            host = _activeHostChannel;
            selKey = _selectedEndpointKey;
        }

        if (serial is { IsConnected: true })
        {
            var fmt = _getFormat();
            var useFd = fmt != HighTorqueFrameFormat.ClassicCan && serial.SupportsFd;
            var useBrs = fmt == HighTorqueFrameFormat.CanFdBrs && useFd;
            var dt = useFd ? _getDataType() : HighTorqueDataType.TInt16;
            if (dt == HighTorqueDataType.TInt16NoHdr) dt = HighTorqueDataType.TInt16;
            return (serial, null, useFd, useBrs, dt);
        }

        if (IsSerialKey(selKey))
            throw new LocalizedPluginException(
                $"Serial adapter {selKey} is not connected. Select your HighTorque COM port and click 'Connect COM' first.",
                $"串口 {selKey} 尚未连接。请先选择高擎调试器串口并点击「连接串口」。");

        if (host is null)
            throw new LocalizedPluginException(
                "No CAN channel available. Connect a DmCanStudio device or select a [COM] adapter and click 'Connect COM'.",
                "当前没有可用的 CAN 通道。请在「设备与通道」启用宿主设备，或在顶部选择 [直连] 高擎串口后点击「连接串口」。");
        if (!host.Info.Connected)
            throw new LocalizedPluginException(
                $"Channel {host.DisplayName} is disconnected.",
                $"通道 {host.DisplayName} 已断开连接。");
        if (host.Info.Enabled != true)
            throw new LocalizedPluginException(
                $"Channel {host.DisplayName} is disabled. Enable it in Devices & Channels.",
                $"通道 {host.DisplayName} 尚未启用，请先在「设备与通道」中启用。");

        var hFmt = _getFormat();
        var hUseFd = hFmt switch
        {
            HighTorqueFrameFormat.CanFd => true,
            HighTorqueFrameFormat.CanFdBrs => true,
            HighTorqueFrameFormat.ClassicCan => false,
            _ => host.Info.Fd
        };
        if (hUseFd && !host.Info.Fd)
            throw new LocalizedPluginException(
                $"Channel {host.DisplayName} is configured for Classic CAN. Switch format to Classic CAN or enable CAN FD on the channel.",
                $"通道 {host.DisplayName} 当前为经典 CAN 模式，请将帧格式切换为「经典 CAN」或在通道设置中启用 CAN FD。");

        var hUseBrs = hFmt == HighTorqueFrameFormat.CanFdBrs && hUseFd;
        var hDt = hUseFd ? _getDataType() : HighTorqueDataType.TInt16;
        if (hDt == HighTorqueDataType.TInt16NoHdr) hDt = HighTorqueDataType.TInt16;
        return (null, host, hUseFd, hUseBrs, hDt);
    }

    private async Task SendFrameAsync(
        IHighTorqueTransport? serial,
        MonitorChannel? host,
        EncodedCanFrame frame,
        CancellationToken ct)
    {
        if (serial is not null)
        {
            await serial.SendAsync(frame, ct).ConfigureAwait(false);
            Interlocked.Increment(ref _txCount);
            return;
        }

        var draft = frame.ToDraft(host!.Info.Address, host.ConnectionToken);
        var receipt = await _context.SendWithReceiptAsync(draft, ct).ConfigureAwait(false);
        if (receipt.Accepted)
        {
            Interlocked.Increment(ref _txCount);
            return;
        }
        throw new LocalizedPluginException(
            $"TX rejected ({receipt.Reason}): {receipt.Detail}",
            $"报文发送被宿主拒绝（{receipt.Reason}）：{receipt.Detail}");
    }

    private async Task SendBatchAsync(
        IHighTorqueTransport? serial,
        MonitorChannel? host,
        IReadOnlyList<EncodedCanFrame> frames,
        CancellationToken ct)
    {
        if (serial is not null)
        {
            var accepted = await serial.SendBatchAsync(frames, ct).ConfigureAwait(false);
            Interlocked.Add(ref _txCount, accepted);
            return;
        }

        var drafts = frames.Select(f => f.ToDraft(host!.Info.Address, host.ConnectionToken)).ToList();
        var batch = await _context.SendBatchAsync(drafts, ct).ConfigureAwait(false);
        Interlocked.Add(ref _txCount, batch.Accepted);
    }

    private void ValidateSafetyLimits(ControlCommandRequest req)
    {
        var settings = _getSettings();
        var velRps = Math.Abs(HighTorqueConverter.ToTurns(req.Velocity, req.Unit));

        switch (req.Mode)
        {
            case MotorMode.Tqe:
                if (Math.Abs(req.Torque) > settings.MaxTorqueNm)
                    throw new LocalizedPluginException(
                        $"Torque {req.Torque:F2} Nm exceeds safety limit ±{settings.MaxTorqueNm:F2} Nm.",
                        $"目标力矩 {req.Torque:F2} Nm 超出安全限幅 ±{settings.MaxTorqueNm:F2} Nm。");
                break;

            case MotorMode.PosVelTqe:
            case MotorMode.PosVelTqeKpKd:
                if (Math.Abs(req.Torque) > settings.MaxTorqueNm)
                    throw new LocalizedPluginException(
                        $"Torque {req.Torque:F2} Nm exceeds safety limit ±{settings.MaxTorqueNm:F2} Nm.",
                        $"目标力矩 {req.Torque:F2} Nm 超出安全限幅 ±{settings.MaxTorqueNm:F2} Nm。");
                if (velRps > settings.MaxVelocityRps)
                    throw new LocalizedPluginException(
                        $"Velocity {velRps:F2} rps exceeds safety limit ±{settings.MaxVelocityRps:F2} rps.",
                        $"目标速度 {velRps:F2} rps 超出安全限幅 ±{settings.MaxVelocityRps:F2} rps。");
                break;

            case MotorMode.Vel:
            case MotorMode.VelAcc:
            case MotorMode.PosVelAcc:
                if (velRps > settings.MaxVelocityRps)
                    throw new LocalizedPluginException(
                        $"Velocity {velRps:F2} rps exceeds safety limit ±{settings.MaxVelocityRps:F2} rps.",
                        $"目标速度 {velRps:F2} rps 超出安全限幅 ±{settings.MaxVelocityRps:F2} rps。");
                break;

            case MotorMode.Volt:
                if (Math.Abs(req.Vd) > settings.MaxVoltageV || Math.Abs(req.Vq) > settings.MaxVoltageV)
                    throw new LocalizedPluginException(
                        $"Voltage (Vd={req.Vd:F2}, Vq={req.Vq:F2}) exceeds safety limit ±{settings.MaxVoltageV:F2} V.",
                        $"目标电压（Vd={req.Vd:F2}，Vq={req.Vq:F2}）超出安全限幅 ±{settings.MaxVoltageV:F2} V。");
                break;
        }
    }

    public EncodedCanFrame BuildControlFrame(ControlCommandRequest req, bool useFd, bool useBrs, HighTorqueDataType dt)
    {
        ValidateSafetyLimits(req);
        var posTurns = HighTorqueConverter.ToTurns(req.Position, req.Unit);
        var velRps = HighTorqueConverter.ToTurns(req.Velocity, req.Unit);
        var accRev = HighTorqueConverter.ToTurns(req.Acceleration, req.Unit);
        var kpTurns = HighTorqueConverter.KpKdToTurns(req.Kp, req.Unit);
        var kdTurns = HighTorqueConverter.KpKdToTurns(req.Kd, req.Unit);

        return req.Mode switch
        {
            MotorMode.Stop => HighTorqueProtocol.BuildStopFrame(req.MotorId, dt, useFd, useBrs, req.Query),
            MotorMode.Brake => HighTorqueProtocol.BuildBrakeFrame(req.MotorId, dt, useFd, useBrs, req.Query),
            MotorMode.Volt => HighTorqueProtocol.BuildDqVoltFrame(req.MotorId, req.Vd, req.Vq, dt, useFd, useBrs, req.Query),
            MotorMode.Cur => HighTorqueProtocol.BuildDqCurrentFrame(req.MotorId, req.Cd, req.Cq, dt, useFd, useBrs, req.Query),
            MotorMode.Tqe => HighTorqueProtocol.BuildTorqueFrame(req.MotorId, req.Torque, dt, useFd, useBrs, req.Query),
            MotorMode.Vel => HighTorqueProtocol.BuildVelocityFrame(req.MotorId, velRps, dt, useFd, useBrs, req.Query),
            MotorMode.Pos => HighTorqueProtocol.BuildPositionFrame(req.MotorId, posTurns, dt, useFd, useBrs, req.Query),
            MotorMode.VelAcc => HighTorqueProtocol.BuildVelAccFrame(req.MotorId, velRps, accRev, dt, useFd, useBrs, req.Query),
            MotorMode.PosVelTqe => HighTorqueProtocol.BuildPosVelTqeFrame(req.MotorId, posTurns, velRps, req.Torque, dt, useFd, useBrs, req.Query),
            MotorMode.PosVelAcc => HighTorqueProtocol.BuildPosVelAccFrame(req.MotorId, posTurns, velRps, accRev, dt, useFd, useBrs, req.Query),
            MotorMode.PosVelTqeKpKd => HighTorqueProtocol.BuildMitFrame(req.MotorId, posTurns, velRps, req.Torque, kpTurns, kdTurns, dt, useFd, useBrs, req.Query),
            _ => throw new NotSupportedException($"Control mode {req.Mode} is not supported directly.")
        };
    }

    public async Task SendControlOnceAsync(ControlCommandRequest req, CancellationToken ct)
    {
        var (serial, host, useFd, useBrs, dt) = ResolveTxProfile();
        var frame = BuildControlFrame(req, useFd, useBrs, dt);
        await SendFrameAsync(serial, host, frame, ct).ConfigureAwait(false);
    }

    public async Task StopMotorAsync(byte motorId, CancellationToken ct)
    {
        var (serial, host, useFd, useBrs, dt) = ResolveTxProfile();
        var frame = HighTorqueProtocol.BuildStopFrame(motorId, dt, useFd, useBrs);
        await SendFrameAsync(serial, host, frame, ct).ConfigureAwait(false);
    }

    public async Task BrakeMotorAsync(byte motorId, CancellationToken ct)
    {
        var (serial, host, useFd, useBrs, dt) = ResolveTxProfile();
        var frame = HighTorqueProtocol.BuildBrakeFrame(motorId, dt, useFd, useBrs);
        await SendFrameAsync(serial, host, frame, ct).ConfigureAwait(false);
    }

    public async Task EmergencyStopAllAsync(CancellationToken ct)
    {
        _isPolling = false;
        _isPeriodicControlActive = false;
        CancelCalibrationInternal();

        try { await StopPeriodicAsync(ct).ConfigureAwait(false); }
        catch { /* continue sending STOP frames */ }

        var (serial, host, useFd, useBrs, dt) = ResolveTxProfile();
        var ids = _motors.Keys.OrderBy(id => id).ToList();
        var frames = new List<EncodedCanFrame>(ids.Count + 1);
        foreach (var id in ids)
            frames.Add(HighTorqueProtocol.BuildStopFrame(id, dt, useFd, useBrs));

        var bcast = useFd ? HighTorqueProtocol.BroadcastIdFd : HighTorqueProtocol.BroadcastIdClassic;
        frames.Add(HighTorqueProtocol.BuildStopFrame(bcast, dt, useFd, useBrs));

        await SendBatchAsync(serial, host, frames, ct).ConfigureAwait(false);
        _context.Log(PluginLogLevel.Warning, $"Emergency STOP sent ({frames.Count} frames).");
    }

    public async Task StartPeriodicControlAsync(ControlCommandRequest req, uint intervalMs, CancellationToken ct)
    {
        var (serial, host, useFd, useBrs, dt) = ResolveTxProfile();
        var frame = BuildControlFrame(req, useFd, useBrs, dt);
        _isPolling = false;

        if (serial is not null)
        {
            await serial.StartPeriodicAsync(frame, Math.Max(1u, intervalMs), ct).ConfigureAwait(false);
        }
        else
        {
            await _context.StartPeriodicAsync(frame.ToDraft(host!.Info.Address, host.ConnectionToken), Math.Max(1u, intervalMs), 0, ct)
                .ConfigureAwait(false);
        }
        _isPeriodicControlActive = true;
    }

    public async Task StopPeriodicAsync(CancellationToken ct)
    {
        IHighTorqueTransport? serial;
        lock (_channelLock) serial = _activeSerial;
        if (serial is not null)
            await serial.StopPeriodicAsync(ct).ConfigureAwait(false);
        try { await _context.StopPeriodicAsync(ct).ConfigureAwait(false); }
        catch { /* host may have no active periodic */ }
        _isPeriodicControlActive = false;
    }

    public void StartPolling(int intervalMs)
    {
        _pollIntervalMs = Math.Clamp(intervalMs, 10, 5000);
        _isPolling = true;
    }

    public void StopPolling() => _isPolling = false;

    public async Task QueryStateOnceAsync(byte motorId, MotorQuery query, CancellationToken ct)
    {
        var (serial, host, useFd, useBrs, dt) = ResolveTxProfile();
        var effectiveQuery = !useFd ? MotorQuery.FaultPosVelTqe : query;
        var frame = HighTorqueProtocol.BuildQueryFrame(motorId, effectiveQuery, dt, useFd, useBrs);
        await SendFrameAsync(serial, host, frame, ct).ConfigureAwait(false);
    }

    public async Task QueryMotorInfoAsync(byte motorId, CancellationToken ct)
    {
        var (serial, host, useFd, useBrs, dt) = ResolveTxProfile();
        EnsureMotor(motorId);
        var stateQuery = useFd ? MotorQuery.ModeFaultTempPosVelTqe : MotorQuery.FaultPosVelTqe;
        var frames = new List<EncodedCanFrame>
        {
            HighTorqueProtocol.BuildQueryFrame(motorId, MotorQuery.FwVersion, dt, useFd, useBrs),
            HighTorqueProtocol.BuildQueryFrame(motorId, MotorQuery.HwVersion, dt, useFd, useBrs),
            HighTorqueProtocol.BuildQueryFrame(motorId, MotorQuery.Model, dt, useFd, useBrs),
            HighTorqueProtocol.BuildQueryFrame(motorId, stateQuery, dt, useFd, useBrs)
        };
        if (useFd)
        {
            frames.Add(HighTorqueProtocol.BuildQueryFrame(motorId, MotorQuery.MechVersion, dt, useFd, useBrs));
            frames.Add(HighTorqueProtocol.BuildQueryFrame(motorId, MotorQuery.VbusTmosTmotor, dt, useFd, useBrs));
        }
        await SendBatchAsync(serial, host, frames, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<byte>> ScanMotorsAsync(int timeoutMs, CancellationToken ct)
    {
        await _busLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (serial, host, useFd, useBrs, _) = ResolveTxProfile();
            var collector = new ScanCollector();
            lock (_waiterLock) _scanCollector = collector;

            try
            {
                if (useFd)
                    await SendFrameAsync(serial, host, HighTorqueProtocol.BuildScanFrame(useFd: true, useBrs), ct).ConfigureAwait(false);
                await SendFrameAsync(serial, host, HighTorqueProtocol.BuildScanFrame(useFd: false, useBrs: false), ct).ConfigureAwait(false);

                await Task.Delay(Math.Clamp(timeoutMs, 100, 5000), ct).ConfigureAwait(false);
            }
            finally
            {
                lock (_waiterLock) _scanCollector = null;
            }

            var found = collector.GetIds();
            foreach (var id in found)
            {
                EnsureMotor(id);
                _onMotorDiscovered(id);
                try { await QueryMotorInfoAsync(id, ct).ConfigureAwait(false); }
                catch { /* best effort metadata query */ }
            }
            return found;
        }
        finally
        {
            _busLock.Release();
        }
    }

    public async Task<bool> RunSystemActionAsync(byte motorId, MotorModeSystem action, byte newId, uint timedReturnUs, MotorQuery timedQuery, CancellationToken ct)
    {
        await _busLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (serial, host, useFd, useBrs, dt) = ResolveTxProfile();
            EncodedCanFrame frame = action switch
            {
                MotorModeSystem.Reset => HighTorqueProtocol.BuildSystemResetFrame(motorId, dt, useFd, useBrs),
                MotorModeSystem.ConfigWrite => HighTorqueProtocol.BuildSystemConfigWriteFrame(motorId, dt, useFd, useBrs),
                MotorModeSystem.PosReset => HighTorqueProtocol.BuildSystemPosResetFrame(motorId, dt, useFd, useBrs),
                MotorModeSystem.IdSet => HighTorqueProtocol.BuildSystemIdSetFrame(motorId, newId, dt, useFd, useBrs),
                MotorModeSystem.TimedReturn => HighTorqueProtocol.BuildSystemTimedReturnFrame(motorId, timedQuery, timedReturnUs, dt, useFd, useBrs),
                _ => throw new ArgumentOutOfRangeException(nameof(action))
            };

            if (action == MotorModeSystem.Reset)
            {
                await SendFrameAsync(serial, host, frame, ct).ConfigureAwait(false);
                return true;
            }

            // Match vendor/motor_can_h730/src/motor_config/motor_config.c:
            // Stop motor first before zero position reset, and use closed-loop retries.
            if (action == MotorModeSystem.PosReset)
            {
                var stopFrame = HighTorqueProtocol.BuildStopFrame(motorId, dt, useFd, useBrs);
                await SendFrameAsync(serial, host, stopFrame, ct).ConfigureAwait(false);
                await Task.Delay(120, ct).ConfigureAwait(false);
            }

            var maxAttempts = action == MotorModeSystem.PosReset ? 5 : 3;
            var perAttemptTimeoutMs = action == MotorModeSystem.PosReset ? 400 : 500;
            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                var waiter = new SystemAckWaiter(motorId);
                lock (_waiterLock) _ackWaiter = waiter;
                try
                {
                    await SendFrameAsync(serial, host, frame, ct).ConfigureAwait(false);
                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeoutCts.CancelAfter(perAttemptTimeoutMs);
                    var ok = await waiter.Tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                    if (ok && action == MotorModeSystem.IdSet)
                    {
                        RemoveMotor(motorId);
                        EnsureMotor(newId);
                        _onMotorDiscovered(newId);
                    }
                    return ok;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    if (attempt >= maxAttempts)
                    {
                        throw new LocalizedPluginException(
                            $"System command {action} timed out waiting for Motor #{motorId} ACK after {maxAttempts} attempts.",
                            $"系统命令 {action} 在重试 {maxAttempts} 次后仍未收到电机 #{motorId} 的应答。");
                    }
                }
                finally
                {
                    lock (_waiterLock)
                    {
                        if (ReferenceEquals(_ackWaiter, waiter)) _ackWaiter = null;
                    }
                }
            }

            throw new TimeoutException($"System command {action} timed out waiting for Motor {motorId} ACK.");
        }
        finally
        {
            _busLock.Release();
        }
    }

    public async Task<string> ExecuteTextCommandAsync(byte motorId, string command, int timeoutMs, CancellationToken ct)
    {
        await _busLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await ExecuteTextCommandUnlockedAsync(motorId, command, timeoutMs, ct).ConfigureAwait(false);
        }
        finally
        {
            _busLock.Release();
        }
    }

    private async Task<string> ExecuteTextCommandUnlockedAsync(byte motorId, string command, int timeoutMs, CancellationToken ct)
    {
        var (serial, host, useFd, useBrs, dt) = ResolveTxProfile();
        var frame = HighTorqueProtocol.BuildTextCommandFrame(motorId, command, dt, useFd, useBrs);

        var waiter = new CmdWaiter(motorId);
        lock (_waiterLock) _cmdWaiter = waiter;

        try
        {
            await SendFrameAsync(serial, host, frame, ct).ConfigureAwait(false);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(Math.Clamp(timeoutMs, 100, 10000));
            var reply = await waiter.Tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            EnsureMotor(motorId).SetLastCmdResponse(reply);
            return reply;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            var partial = waiter.GetPartialText();
            if (!string.IsNullOrEmpty(partial))
                return partial;
            throw new LocalizedPluginException(
                $"CLI command '{command}' timed out on Motor #{motorId}.",
                $"命令行指令「{command}」等待电机 #{motorId} 响应超时。");
        }
        finally
        {
            lock (_waiterLock)
            {
                if (ReferenceEquals(_cmdWaiter, waiter)) _cmdWaiter = null;
            }
        }
    }

    public async Task<MotorTreeNode> LoadTreeAsync(byte motorId, string rootName, CancellationToken ct, bool fetchInitialValues = true)
    {
        await _busLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var root = new MotorTreeNode(rootName, rootName, MotorTreeType.Struct);
            var editable = string.Equals(rootName, "conf", StringComparison.OrdinalIgnoreCase);
            await LoadTreeNodeRecursiveAsync(motorId, root, editable, depth: 0, ct).ConfigureAwait(false);

            var state = EnsureMotor(motorId);
            if (editable) state.SetConfigTree(root);
            else state.SetTelemetryTree(root);

            if (fetchInitialValues)
            {
                await RefreshTreeValuesUnlockedAsync(motorId, root, ct).ConfigureAwait(false);
            }

            _onChannelsChanged?.Invoke();
            return root;
        }
        finally
        {
            _busLock.Release();
        }
    }

    private async Task LoadTreeNodeRecursiveAsync(byte motorId, MotorTreeNode parent, bool editable, int depth, CancellationToken ct)
    {
        if (depth > 6) return;

        var namesRaw = await ExecuteRawCommandUnlockedAsync(motorId, $"name {parent.FullPath}", "name ", 1500, maxRetries: 2, ct).ConfigureAwait(false);
        var typesRaw = await ExecuteRawCommandUnlockedAsync(motorId, $"type {parent.FullPath}", "type ", 1500, maxRetries: 2, ct).ConfigureAwait(false);
        var numsRaw = await ExecuteRawCommandUnlockedAsync(motorId, $"num {parent.FullPath}", "num ", 1500, maxRetries: 2, ct).ConfigureAwait(false);

        var children = MotorTreeNode.ParseChildMetadata(namesRaw, typesRaw, numsRaw);
        foreach (var (childName, nodeType, numVal) in children)
        {
            var childPath = $"{parent.FullPath}.{childName}";
            var child = new MotorTreeNode(childName, childPath, nodeType, numVal, editable && nodeType != MotorTreeType.Struct);
            parent.Children.Add(child);

            if (child.IsStruct)
            {
                try
                {
                    await LoadTreeNodeRecursiveAsync(motorId, child, editable, depth + 1, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _context.Log(PluginLogLevel.Warning, $"Skipped subtree '{childPath}' on Motor {motorId}: {ex.Message}");
                }
            }
        }
    }

    public async Task<int> RefreshTreeValuesAsync(byte motorId, string rootName, CancellationToken ct)
    {
        await _busLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var snap = GetMotorSnapshot(motorId);
            var root = string.Equals(rootName, "conf", StringComparison.OrdinalIgnoreCase)
                ? snap?.ConfigTree
                : snap?.TelemetryTree;
            if (root is null)
                throw new LocalizedPluginException(
                    $"Tree '{rootName}' is not loaded yet for Motor #{motorId}. Click Load first.",
                    $"电机 #{motorId} 尚未加载 {rootName} 树，请先点击「加载」。");

            var failed = await RefreshTreeValuesUnlockedAsync(motorId, root, ct).ConfigureAwait(false);
            _onChannelsChanged?.Invoke();
            return failed;
        }
        finally
        {
            _busLock.Release();
        }
    }

    /// <summary>
    /// Refreshes a single top-level subtree (e.g. "servo" under "tel" or "conf") on demand.
    /// </summary>
    public async Task<MotorTreeNode?> RefreshSubtreeAsync(byte motorId, string rootName, string topNodeName, CancellationToken ct)
    {
        await _busLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var snap = GetMotorSnapshot(motorId);
            var root = string.Equals(rootName, "conf", StringComparison.OrdinalIgnoreCase)
                ? snap?.ConfigTree
                : snap?.TelemetryTree;
            var target = root?.Children.FirstOrDefault(c => string.Equals(c.Name, topNodeName, StringComparison.Ordinal));
            if (target is null)
                return null;

            await RefreshSingleNodeUnlockedAsync(motorId, target, throwOnFailure: true, ct).ConfigureAwait(false);
            _onChannelsChanged?.Invoke();
            return target;
        }
        finally
        {
            _busLock.Release();
        }
    }

    private Task<MotorTreeNode?> RefreshTelemetrySubtreeForCoordinatorAsync(byte motorId, string topNodeName, CancellationToken ct)
        => RefreshSubtreeAsync(motorId, "tel", topNodeName, ct);

    private async Task<int> RefreshTreeValuesUnlockedAsync(byte motorId, MotorTreeNode root, CancellationToken ct)
    {
        var failures = 0;
        foreach (var child in root.Children)
        {
            try
            {
                await RefreshSingleNodeUnlockedAsync(motorId, child, throwOnFailure: false, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                failures++;
                _context.Log(PluginLogLevel.Warning, $"Refresh failed for '{child.FullPath}' on Motor {motorId}: {ex.Message}");
            }
        }
        return failures;
    }

    private async Task RefreshSingleNodeUnlockedAsync(byte motorId, MotorTreeNode node, bool throwOnFailure, CancellationToken ct)
    {
        if (node.IsStruct)
        {
            var totalLen = node.TotalDataLength;
            if (!HasNonStringArrayDescendant(node) && totalLen is > 0 and <= 240)
            {
                var raw = await ExecuteRawCommandUnlockedAsync(motorId, $"data_g {node.FullPath}", "data_g ", 1500, maxRetries: 2, ct).ConfigureAwait(false);
                var payload = MotorTreeNode.StripCommandPrefix(raw, "data_g");
                if (payload.Length >= totalLen)
                {
                    MotorTreeNode.PopulateFromBinary(node, payload);
                    return;
                }
            }

            foreach (var child in node.Children)
            {
                try
                {
                    await RefreshSingleNodeUnlockedAsync(motorId, child, throwOnFailure, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (throwOnFailure) throw;
                    _context.Log(PluginLogLevel.Warning, $"Refresh failed for '{child.FullPath}' on Motor {motorId}: {ex.Message}");
                }
            }
            return;
        }

        if (node.IsArray && node.VarType != MotorTreeType.String)
        {
            var elemSize = Math.Max(1, node.ElementByteSize);
            var maxPerChunk = Math.Max(1, 240 / elemSize);
            var idx = 0;
            while (idx < node.Count)
            {
                var take = Math.Min(maxPerChunk, node.Count - idx);
                var raw = await ExecuteRawCommandUnlockedAsync(motorId, $"data_gg {node.FullPath} {idx} {take}", "data_gg ", 1500, maxRetries: 2, ct).ConfigureAwait(false);
                var payload = MotorTreeNode.StripCommandPrefix(raw, "data_gg");
                MotorTreeNode.PopulateArraySlice(node, payload, idx, take);
                idx += take;
            }
        }
        else
        {
            var raw = await ExecuteRawCommandUnlockedAsync(motorId, $"data_g {node.FullPath}", "data_g ", 1500, maxRetries: 2, ct).ConfigureAwait(false);
            var payload = MotorTreeNode.StripCommandPrefix(raw, "data_g");
            MotorTreeNode.PopulateFromBinary(node, payload);
        }
    }

    private static bool HasNonStringArrayDescendant(MotorTreeNode node)
    {
        if (node.IsLeaf)
            return node.IsArray && node.VarType != MotorTreeType.String;
        foreach (var c in node.Children)
        {
            if (HasNonStringArrayDescendant(c))
                return true;
        }
        return false;
    }

    private async Task<byte[]> ExecuteRawCommandUnlockedAsync(
        byte motorId,
        string command,
        string? expectedPrefix,
        int timeoutMs,
        int maxRetries,
        CancellationToken ct)
    {
        var (serial, host, useFd, useBrs, dt) = ResolveTxProfile();
        var frame = HighTorqueProtocol.BuildTextCommandFrame(motorId, command, dt, useFd, useBrs);
        var totalAttempts = Math.Max(1, maxRetries + 1);

        for (var attempt = 1; attempt <= totalAttempts; attempt++)
        {
            var waiter = new CmdWaiter(motorId, expectedPrefix);
            lock (_waiterLock) _cmdWaiter = waiter;
            try
            {
                await SendFrameAsync(serial, host, frame, ct).ConfigureAwait(false);
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(Math.Clamp(timeoutMs, 100, 10000));
                return await waiter.RawTcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                if (attempt >= totalAttempts)
                {
                    throw new LocalizedPluginException(
                        $"Command '{command}' timed out on Motor #{motorId} after {totalAttempts} attempts.",
                        $"指令「{command}」重试 {totalAttempts} 次后仍超时（电机 #{motorId}）。");
                }
                await Task.Delay(30, ct).ConfigureAwait(false);
            }
            finally
            {
                lock (_waiterLock)
                {
                    if (ReferenceEquals(_cmdWaiter, waiter)) _cmdWaiter = null;
                }
            }
        }

        throw new TimeoutException($"Command '{command}' timed out on Motor {motorId}.");
    }

    public async Task<string> SetConfigNodeAsync(byte motorId, string fullPath, string value, CancellationToken ct)
    {
        var raw = await ExecuteTextCommandAsync(motorId, $"data_s {fullPath} {value}", 1000, ct).ConfigureAwait(false);
        var reply = raw.StartsWith("data_s ", StringComparison.Ordinal) ? raw["data_s ".Length..] : raw;
        if (reply.Contains("ERR", StringComparison.OrdinalIgnoreCase))
            throw new LocalizedPluginException(
                $"Motor #{motorId} rejected {fullPath}={value}: {reply}",
                $"电机 #{motorId} 拒绝写入 {fullPath}={value}：{reply}");

        var node = GetMotorSnapshot(motorId)?.ConfigTree?.FindByPath(fullPath);
        if (node is not null && node.IsLeaf && !node.IsArray)
        {
            try { node.SetValueFromString(value); } catch { /* keep raw reply */ }
        }
        return reply;
    }

    public async Task StartCalibrationModeAsync(byte motorId, MotorMode mode, CancellationToken ct)
    {
        var (serial, host, useFd, useBrs, dt) = ResolveTxProfile();
        var frame = HighTorqueProtocol.BuildCalibrationFrame(motorId, mode, dt, useFd, useBrs);
        await SendFrameAsync(serial, host, frame, ct).ConfigureAwait(false);
    }

    public async Task<float?> QueryPositionTurnsAsync(byte motorId, int timeoutMs, CancellationToken ct)
    {
        var beforeCount = GetMotorSnapshot(motorId)?.RxFrameCount ?? 0;
        await QueryStateOnceAsync(motorId, MotorQuery.FaultPosVelTqe, ct).ConfigureAwait(false);

        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs, 50, 2000));
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var snap = GetMotorSnapshot(motorId);
            if (snap is not null && snap.RxFrameCount > beforeCount && snap.PositionTurns.HasValue)
                return snap.PositionTurns.Value;
            await Task.Delay(25, ct).ConfigureAwait(false);
        }

        return GetMotorSnapshot(motorId)?.PositionTurns;
    }

    public void CancelCalibration()
    {
        CancelCalibrationInternal();
    }

    private void CancelCalibrationInternal()
    {
        CancellationTokenSource? cts;
        lock (_calLock) cts = _calCts;
        try { cts?.Cancel(); } catch { }
    }

    private void SetCalibrationState(CalibrationStateSnapshot snapshot)
    {
        lock (_calLock) _calibrationState = snapshot;
        _onChannelsChanged?.Invoke();
    }

    public async Task<CalibrationStateSnapshot> RunCalibrationSequenceAsync(
        byte motorId,
        IReadOnlyList<MotorMode> steps,
        bool saveToFlash,
        CancellationToken ct)
    {
        if (steps is null || steps.Count == 0)
            throw new ArgumentException("At least one calibration step is required.", nameof(steps));

        CancellationTokenSource linkedCts;
        CancellationTokenSource localCts;
        lock (_calLock)
        {
            if (_calibrationState.IsRunning)
                throw new LocalizedPluginException(
                    "A calibration sequence is already running. Cancel it first.",
                    "当前已有校准流程正在运行，请先取消或等待完成。");
            localCts = new CancellationTokenSource();
            _calCts = localCts;
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, localCts.Token);
            _calibrationState = new CalibrationStateSnapshot(
                IsRunning: true,
                MotorId: motorId,
                ActiveMode: steps[0],
                Phase: CalibrationPhase.Preparing,
                Progress: 0,
                FaultCode: null,
                StepIndex: 1,
                TotalSteps: steps.Count,
                Message: new($"Preparing calibration for Motor #{motorId}...", $"正在准备电机 #{motorId} 校准..."));
        }
        _onChannelsChanged?.Invoke();

        var calToken = linkedCts.Token;
        _isPolling = false;
        _isPeriodicControlActive = false;

        try
        {
            try { await StopPeriodicAsync(calToken).ConfigureAwait(false); } catch { }
            await StopMotorAsync(motorId, calToken).ConfigureAwait(false);
            await Task.Delay(150, calToken).ConfigureAwait(false);

            for (var i = 0; i < steps.Count; i++)
            {
                var step = steps[i];
                var stepIdx = i + 1;
                var stepLabel = MotorErrorInfo.DescribeMode((byte)step);
                var tracker = new CalibrationStepTracker(step);

                SetCalibrationState(new CalibrationStateSnapshot(
                    true, motorId, step, CalibrationPhase.Running, 0, null, stepIdx, steps.Count,
                    new($"Step {stepIdx}/{steps.Count}: {stepLabel.English} (0%)", $"步骤 {stepIdx}/{steps.Count}：{stepLabel.Chinese} (0%)")));

                var (serial, host, useFd, useBrs, dt) = ResolveTxProfile();
                var startFrame = HighTorqueProtocol.BuildCalibrationFrame(motorId, step, dt, useFd, useBrs);
                await SendFrameAsync(serial, host, startFrame, calToken).ConfigureAwait(false);

                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (true)
                {
                    await Task.Delay(150, calToken).ConfigureAwait(false);

                    var (s2, h2, fd2, brs2, dt2) = ResolveTxProfile();
                    var queryFrame = HighTorqueProtocol.BuildQueryFrame(motorId, MotorQuery.ModeFaultNum, dt2, fd2, brs2);
                    await SendFrameAsync(s2, h2, queryFrame, calToken).ConfigureAwait(false);
                    await Task.Delay(40, calToken).ConfigureAwait(false);

                    var snap = GetMotorSnapshot(motorId);
                    var outcome = tracker.Observe(snap?.Mode, snap?.FaultCode, snap?.CalibrationProgress, sw.Elapsed);

                    if (outcome == CalibrationStepOutcome.Running || outcome == CalibrationStepOutcome.Pending)
                    {
                        SetCalibrationState(new CalibrationStateSnapshot(
                            true, motorId, step, CalibrationPhase.Running, tracker.LastProgress, null, stepIdx, steps.Count,
                            new($"Step {stepIdx}/{steps.Count}: {stepLabel.English} ({tracker.LastProgress}%)", $"步骤 {stepIdx}/{steps.Count}：{stepLabel.Chinese} ({tracker.LastProgress}%)")));
                        continue;
                    }

                    if (outcome == CalibrationStepOutcome.Completed)
                    {
                        SetCalibrationState(new CalibrationStateSnapshot(
                            true, motorId, step, CalibrationPhase.Running, 100, null, stepIdx, steps.Count,
                            new($"Step {stepIdx}/{steps.Count}: {stepLabel.English} done", $"步骤 {stepIdx}/{steps.Count}：{stepLabel.Chinese} 完成")));
                        break;
                    }

                    try { await StopMotorAsync(motorId, CancellationToken.None).ConfigureAwait(false); } catch { }

                    if (outcome == CalibrationStepOutcome.Faulted)
                    {
                        var fc = tracker.LastFaultCode ?? (byte)MotorError.Drv;
                        var faultDesc = MotorErrorInfo.Describe(fc);
                        var faultState = new CalibrationStateSnapshot(
                            false, motorId, step, CalibrationPhase.Faulted, tracker.LastProgress, fc, stepIdx, steps.Count,
                            new($"Calibration faulted at {stepLabel.English}: {faultDesc.English}", $"校准在 {stepLabel.Chinese} 阶段故障：{faultDesc.Chinese}"));
                        SetCalibrationState(faultState);
                        throw new LocalizedPluginException(faultState.Message.English, faultState.Message.Chinese ?? faultState.Message.English);
                    }

                    var timeoutState = new CalibrationStateSnapshot(
                        false, motorId, step, CalibrationPhase.TimedOut, tracker.LastProgress, null, stepIdx, steps.Count,
                        new($"Calibration timed out at {stepLabel.English} (Motor #{motorId}).", $"电机 #{motorId} 校准在 {stepLabel.Chinese} 阶段超时。"));
                    SetCalibrationState(timeoutState);
                    throw new LocalizedPluginException(timeoutState.Message.English, timeoutState.Message.Chinese ?? timeoutState.Message.English);
                }

                if (i + 1 < steps.Count)
                    await Task.Delay(250, calToken).ConfigureAwait(false);
            }

            if (saveToFlash)
            {
                SetCalibrationState(new CalibrationStateSnapshot(
                    true, motorId, null, CalibrationPhase.Saving, 100, null, steps.Count, steps.Count,
                    new($"Saving calibration to Flash (Motor #{motorId})...", $"正在保存校准结果到 Flash（电机 #{motorId}）...")));
                var saved = await RunSystemActionAsync(motorId, MotorModeSystem.ConfigWrite, 0, 0, MotorQuery.FaultPosVelTqe, calToken).ConfigureAwait(false);
                if (!saved)
                {
                    var failSave = new CalibrationStateSnapshot(
                        false, motorId, null, CalibrationPhase.Faulted, 100, null, steps.Count, steps.Count,
                        new($"Calibration finished, but Flash save was rejected by Motor #{motorId}.", $"校准已完成，但电机 #{motorId} 拒绝了保存 Flash 指令。"));
                    SetCalibrationState(failSave);
                    throw new LocalizedPluginException(failSave.Message.English, failSave.Message.Chinese ?? failSave.Message.English);
                }
            }

            var doneState = new CalibrationStateSnapshot(
                false, motorId, null, CalibrationPhase.Completed, 100, null, steps.Count, steps.Count,
                saveToFlash
                    ? new($"Calibration completed & saved to Flash (Motor #{motorId}).", $"电机 #{motorId} 校准完成并已保存到 Flash。")
                    : new($"Calibration step completed (Motor #{motorId}). Remember to Save to Flash.", $"电机 #{motorId} 校准步骤完成（请记得点击「保存到 Flash」）。"));
            SetCalibrationState(doneState);
            return doneState;
        }
        catch (OperationCanceledException)
        {
            try { await StopMotorAsync(motorId, CancellationToken.None).ConfigureAwait(false); } catch { }
            var cancelled = new CalibrationStateSnapshot(
                false, motorId, null, CalibrationPhase.Cancelled, 0, null, 0, steps.Count,
                new($"Calibration cancelled for Motor #{motorId} (STOP sent).", $"已取消电机 #{motorId} 的校准并发送停止指令。"));
            SetCalibrationState(cancelled);
            return cancelled;
        }
        catch (Exception ex)
        {
            if (IsCalibrating)
            {
                SetCalibrationState(new CalibrationStateSnapshot(
                    false, motorId, null, CalibrationPhase.Faulted, 0, null, 0, steps.Count,
                    PluginText.FromException(ex)));
            }
            throw;
        }
        finally
        {
            lock (_calLock)
            {
                if (ReferenceEquals(_calCts, localCts))
                    _calCts = null;
            }
            linkedCts.Dispose();
            localCts.Dispose();
        }
    }

    public async Task<OfflineDecodePage> DecodeOfflineRecordingAsync(string path, int page, int pageSize, CancellationToken ct)
    {
        var source = await _context.OpenRecordingAsync(path, ct).ConfigureAwait(false);
        try
        {
            var safePageSize = Math.Clamp(pageSize, 10, 500);
            var safePage = Math.Max(1, page);
            var start = (long)(safePage - 1) * safePageSize;
            if (start >= source.Count && source.Count > 0)
            {
                safePage = (int)Math.Max(1, (source.Count + safePageSize - 1) / safePageSize);
                start = (long)(safePage - 1) * safePageSize;
            }

            var entries = await source.ReadAsync(start, safePageSize, ct).ConfigureAwait(false);
            var rows = new List<OfflineDecodedRow>();
            foreach (var entry in entries)
            {
                var r = entry.Frame;
                if (HighTorqueProtocol.TryDecodeRxFrame(r, out var decoded))
                {
                    rows.Add(new OfflineDecodedRow(
                        entry.Sequence, r.TimestampUs, $"0x{r.Id:X}",
                        decoded.MotorId, decoded.Query.ToString(),
                        decoded.Summary ?? string.Empty));
                }
                else
                {
                    rows.Add(new OfflineDecodedRow(
                        entry.Sequence, r.TimestampUs, $"0x{r.Id:X}",
                        0, (r.Flags & FrameFlags.Extended) != 0 ? "EXT" : "STD",
                        $"{r.WireLength}B {r.Kind}"));
                }
            }

            return new OfflineDecodePage(source.Path, source.Count, source.IsComplete, safePage, safePageSize, rows);
        }
        finally
        {
            if (source is IAsyncDisposable ad) await ad.DisposeAsync().ConfigureAwait(false);
            else if (source is IDisposable d) d.Dispose();
        }
    }

    private async Task RxPumpLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(10));
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            IMonitorFrameStream? fdStream;
            IMonitorFrameStream? classicStream;
            lock (_channelLock)
            {
                fdStream = _rxStreamFd;
                classicStream = _rxStreamClassic;
            }

            if (fdStream is not null) DrainStream(fdStream);
            if (classicStream is not null) DrainStream(classicStream);
        }
    }

    private void DrainStream(IMonitorFrameStream stream)
    {
        var batch = stream.Drain();
        if (batch.Dropped > 0)
            Interlocked.Add(ref _droppedCount, batch.Dropped);

        if (batch.Frames.Count == 0)
            return;

        foreach (var latest in batch.Frames)
            ProcessRxRecord(latest.Frame);
    }

    private void ProcessRxRecord(CanRecord record)
    {
        if (!HighTorqueProtocol.TryDecodeRxFrame(record, out var decoded))
            return;

        var now = DateTimeOffset.UtcNow;
        var unit = _getUnit();
        Interlocked.Increment(ref _rxCount);
        var state = EnsureMotor(decoded.MotorId);
        state.Apply(decoded, now);

        if (!_trendsPaused)
            _trends.Record(decoded.MotorId, decoded, now);

        DispatchWaiters(decoded);
    }

    private void DispatchWaiters(DecodedHighTorqueFrame decoded)
    {
        lock (_waiterLock)
        {
            if (_scanCollector is not null && decoded.Query == MotorQuery.Scan)
            {
                _scanCollector.Add(decoded.MotorId);
            }
            if (_ackWaiter is not null && decoded.Query == MotorQuery.System
                && decoded.MotorId == _ackWaiter.MotorId && decoded.SystemAckOk.HasValue)
            {
                _ackWaiter.Tcs.TrySetResult(decoded.SystemAckOk.Value);
            }
            if (_cmdWaiter is not null && decoded.Query == MotorQuery.Cmd
                && decoded.MotorId == _cmdWaiter.MotorId && decoded.CmdPayload is not null)
            {
                _cmdWaiter.Append(decoded.CmdPayload);
            }
        }
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var delayMs = Math.Clamp(_pollIntervalMs, 10, 5000);
            try { await Task.Delay(delayMs, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }

            if (!_isPolling) continue;

            var ids = _motors.Keys.OrderBy(id => id).ToList();
            if (ids.Count == 0) continue;

            // Yield bus to tree loads, scans, system actions, and console commands
            if (!await _busLock.WaitAsync(0, ct).ConfigureAwait(false))
                continue;

            try
            {
                var (serial, host, useFd, useBrs, dt) = ResolveTxProfile();
                var id = ids[_pollCursor % ids.Count];
                _pollCursor = (_pollCursor + 1) % ids.Count;
                var q = useFd ? MotorQuery.ModeFaultTempPosVelTqe : MotorQuery.FaultPosVelTqe;
                var frame = HighTorqueProtocol.BuildQueryFrame(id, q, dt, useFd, useBrs);
                await SendFrameAsync(serial, host, frame, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch { /* keep polling silently if channel temporarily unavailable */ }
            finally
            {
                _busLock.Release();
            }
        }
    }

    private sealed class ScanCollector
    {
        private readonly HashSet<byte> _ids = [];
        public void Add(byte id) => _ids.Add(id);
        public IReadOnlyList<byte> GetIds() => _ids.OrderBy(x => x).ToList();
    }

    private sealed class SystemAckWaiter(byte motorId)
    {
        public byte MotorId { get; } = motorId;
        public TaskCompletionSource<bool> Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class CmdWaiter(byte motorId, string? expectedPrefix = null)
    {
        private static readonly byte[][] KnownPrefixes =
        [
            Encoding.Latin1.GetBytes("name "),
            Encoding.Latin1.GetBytes("type "),
            Encoding.Latin1.GetBytes("num "),
            Encoding.Latin1.GetBytes("data_gg "),
            Encoding.Latin1.GetBytes("data_g "),
            Encoding.Latin1.GetBytes("data_s ")
        ];

        private readonly MemoryStream _buffer = new();
        private readonly byte[]? _expectedPrefixBytes = string.IsNullOrEmpty(expectedPrefix)
            ? null
            : Encoding.Latin1.GetBytes(expectedPrefix);

        public byte MotorId { get; } = motorId;
        public TaskCompletionSource<string> Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<byte[]> RawTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Append(byte[] chunk)
        {
            if (chunk.Length == 0) return;
            _buffer.Write(chunk, 0, chunk.Length);
            var bytes = _buffer.ToArray();
            // Check trailing CRLF only (matching motor_tools._cmd_dispatcher) so binary bytes
            // containing 0x0D 0x0A inside type/num/data_g payloads do not prematurely truncate.
            if (bytes.Length < 2 || bytes[^2] != (byte)'\r' || bytes[^1] != (byte)'\n')
                return;

            var body = bytes.AsSpan(0, bytes.Length - 2);
            if (_expectedPrefixBytes is not null && !body.StartsWith(_expectedPrefixBytes))
            {
                // If a stale reply from a different known tree command arrived late, drop it and keep waiting.
                foreach (var known in KnownPrefixes)
                {
                    if (body.StartsWith(known))
                    {
                        _buffer.SetLength(0);
                        return;
                    }
                }

                // If a stray tail fragment ended in CRLF before our expected prefix, resync at expectedPrefix.
                var prefixIdx = body.IndexOf(_expectedPrefixBytes);
                if (prefixIdx > 0)
                {
                    body = body[prefixIdx..];
                }
            }

            var finalBody = body.ToArray();
            RawTcs.TrySetResult(finalBody);
            Tcs.TrySetResult(Encoding.Latin1.GetString(finalBody));
        }

        public string GetPartialText()
        {
            var bytes = _buffer.ToArray();
            return bytes.Length == 0 ? string.Empty : Encoding.Latin1.GetString(bytes);
        }
    }
}
