using System.Globalization;
using System.Text;
using System.Text.Json;
using DmCanStudio.Contracts;
using HighTorqueMotorPlugin.Protocol;
using HighTorqueMotorPlugin.Services;

namespace HighTorqueMotorPlugin;

/// <summary>
/// DmCanStudio extension entry point for HighTorque (高擎) CAN/CAN-FD motors.
/// Implements IStudioExtension, IExtensionSettings, and IProjectExtension.
/// </summary>
public sealed class HighTorqueMotorExtension : IStudioExtension, IExtensionSettings, IProjectExtension
{
    public const string PanelId = "extension.hightorque.motor.workbench";
    public const int ProjectStateVersion = 1;

    private readonly object _stateLock = new();
    private long _revision = 1;

    private IExtensionContext? _context;
    private HighTorqueBusService? _bus;
    private PluginSettingsModel _settings = new();

    private PluginLanguage _language = PluginLanguage.Auto;
    private HighTorqueFrameFormat _format = HighTorqueFrameFormat.Auto;
    private HighTorqueDataType _dataType = HighTorqueDataType.TInt16;
    private HighTorqueUnit _unit = HighTorqueUnit.Turns;
    private byte _selectedMotorId = 1;
    private string _addMotorIdText = "1";
    private string _motorAliasText = string.Empty;

    private MotorMode _controlMode = MotorMode.PosVelTqeKpKd;
    private MotorQuery _queryType = MotorQuery.FaultPosVelTqe;
    private string _posText = "0";
    private string _velText = "0";
    private string _tqeText = "0";
    private string _accText = "1";
    private string _vdText = "0";
    private string _vqText = "0";
    private string _cdText = "0";
    private string _cqText = "0";
    private string _kpText = "0";
    private string _kdText = "0";
    private string _periodicMsText = "20";

    private string _newIdText = "2";
    private string _timedReturnUsText = "0";
    private string _confPathText = string.Empty;
    private string _confValueText = string.Empty;
    private string _selectedConfPath = string.Empty;
    private string _confGroupFilter = "*";
    private string _selectedTelRowId = string.Empty;
    private string _selectedTelTopNode = string.Empty;
    private string _telNodeHzText = "5";
    private bool _hexDisplay;
    private string _pollHzText = "20";
    private string _consoleCmdText = string.Empty;

    private TrendGroup _trendGroup = TrendGroup.Motion;
    private string _trendWindowText = "10";
    private readonly HashSet<string> _hiddenSeriesIds = new(StringComparer.Ordinal);

    private readonly List<ConsoleLogEntry> _consoleLog = [];
    private readonly List<WatchlistEntry> _watchlist = [];
    private OfflineDecodePage? _offlinePage;
    private string _offlinePageText = "1";
    private PanelNotice? _notice;

    public event EventHandler? ProjectChanged;

    /// <summary>
    /// Exposes the live bus service for the optional native Avalonia workspace (HighTorqueMotorPlugin.View).
    /// </summary>
    public HighTorqueBusService? Bus => _bus;

    /// <summary>
    /// Monotonic revision bumped on every state/tree/channel/log mutation; views poll this cheaply.
    /// </summary>
    public long Revision
    {
        get { lock (_stateLock) return _revision; }
    }

    public PluginLanguage Language
    {
        get { lock (_stateLock) return _language; }
    }

    /// <summary>
    /// Reads the current PanelChart snapshot for embedding in the host's native time chart.
    /// Non-blocking; performs no I/O or CAN operations.
    /// </summary>
    public PanelChart ReadHostTimeChart()
    {
        var bus = _bus;
        if (bus is null) return new PanelChart(1, []);

        byte selectedMotor;
        TrendGroup group;
        double winSec;
        HighTorqueUnit unit;
        HashSet<string>? visible;
        lock (_stateLock)
        {
            selectedMotor = _selectedMotorId;
            group = _trendGroup;
            winSec = ParseDoubleSafe(_trendWindowText, _settings.TrendWindowSeconds, 1.0, 120.0);
            unit = _unit;
            if (_hiddenSeriesIds.Count == 0)
            {
                visible = null;
            }
            else
            {
                var allSeries = bus.Trends.ListSeries(unit);
                visible = allSeries
                    .Select(s => s.Id)
                    .Where(id => !_hiddenSeriesIds.Contains(id))
                    .ToHashSet(StringComparer.Ordinal);
            }
        }

        return bus.Trends.BuildChart(selectedMotor, group, winSec, bus.TrendsPaused, unit, visible);
    }

    public bool IsSeriesVisible(string seriesId)
    {
        lock (_stateLock) return !_hiddenSeriesIds.Contains(seriesId);
    }

    public void SetSeriesVisible(string seriesId, bool visible)
    {
        lock (_stateLock)
        {
            if (visible) _hiddenSeriesIds.Remove(seriesId);
            else _hiddenSeriesIds.Add(seriesId);
            _revision++;
        }
    }

    public void SetTelemetryNodeExpanded(byte motorId, string topNodeName, bool expanded)
    {
        _bus?.TelemetryCoordinator.SetExpanded(motorId, topNodeName, expanded);
        BumpRevision();
    }

    public void SetTelemetryNodeFrequency(byte motorId, string topNodeName, double hz)
    {
        _bus?.TelemetryCoordinator.SetNodeFrequency(motorId, topNodeName, hz);
        lock (_stateLock)
        {
            if (motorId == _selectedMotorId && string.Equals(topNodeName, _selectedTelTopNode, StringComparison.Ordinal))
                _telNodeHzText = hz.ToString("0.#", CultureInfo.InvariantCulture);
            _revision++;
        }
        RaiseProjectChanged();
    }

    public bool ToggleTelemetryPlotPath(byte motorId, string fullPath)
    {
        var bus = _bus;
        if (bus is null) return false;
        var added = bus.TelemetryCoordinator.TogglePlotPath(motorId, fullPath);
        lock (_stateLock)
        {
            if (added && _trendGroup != TrendGroup.All)
                _trendGroup = TrendGroup.All;
            _revision++;
        }
        RaiseProjectChanged();
        return added;
    }

    public async Task RefreshTelemetryNodeAsync(byte motorId, string topNodeName, CancellationToken ct)
    {
        var bus = _bus ?? throw new LocalizedPluginException("Plugin is not started.", "插件尚未启动。");
        try
        {
            await bus.RefreshSubtreeAsync(motorId, "tel", topNodeName, ct).ConfigureAwait(false);
            BumpRevision();
        }
        catch (Exception ex)
        {
            SetNotice(PluginText.FromException(ex), isError: true);
            throw;
        }
    }

    public async Task<string> WriteConfigNodeDirectAsync(byte motorId, string fullPath, string value, CancellationToken ct)
    {
        var bus = _bus ?? throw new LocalizedPluginException("Plugin is not started.", "插件尚未启动。");
        try
        {
            var reply = await bus.SetConfigNodeAsync(motorId, fullPath, value, ct).ConfigureAwait(false);
            SetNotice(new($"Wrote {fullPath}: {reply}", $"已写入 {fullPath}：{reply}"), isError: false);
            return reply;
        }
        catch (Exception ex)
        {
            SetNotice(PluginText.FromException(ex), isError: true);
            throw;
        }
    }

    public Task StartAsync(IExtensionContext context, CancellationToken token)
    {
        _context = context;
        _language = _settings.Language;
        _format = _settings.DefaultFormat;
        _dataType = _settings.DefaultDataType;
        _unit = _settings.DefaultUnit;
        _trendWindowText = _settings.TrendWindowSeconds.ToString(CultureInfo.InvariantCulture);

        _bus = new HighTorqueBusService(
            context,
            () => _settings,
            () => _format,
            () => _dataType,
            () => _unit,
            OnMotorDiscovered,
            BumpRevision,
            msg => SetNotice(msg, isError: true));
        _bus.EnsureMotor(1);
        _bus.Start();

        context.RegisterPanel(new ExtensionPanel(
            PanelId,
            "HighTorque Motor",
            ReadPanel,
            ExecuteActionAsync));

        SetNotice(new("Ready. Select a host channel or [COM] adapter (click Connect COM), then Scan Motors.", "已就绪。请选择宿主通道或 [直连] 串口（点「连接串口」），再点击「扫描电机」。"), isError: false);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken token)
    {
        if (_bus is not null)
        {
            await _bus.DisposeAsync().ConfigureAwait(false);
            _bus = null;
        }
        _context = null;
    }

    public PluginSettingsLayout DescribeSettings() => PluginSettingsModel.DescribeLayout();

    public PluginSettingsPreparation PrepareSettings(IReadOnlyDictionary<string, string> values)
    {
        var (model, errors) = PluginSettingsModel.TryParse(values, _settings);
        if (model is null || errors.Count > 0)
            return new PluginSettingsPreparation(null!, errors);

        return new PluginSettingsPreparation(() =>
        {
            lock (_stateLock)
            {
                _settings = model;
                _language = model.Language;
                _trendWindowText = model.TrendWindowSeconds.ToString(CultureInfo.InvariantCulture);
                _revision++;
            }
        });
    }

    public Task<ExtensionProjectState> CaptureProjectAsync(CancellationToken token)
    {
        PersistedProjectData data;
        lock (_stateLock)
        {
            var motors = _bus?.GetMotorSnapshots()
                .Select(m => new PersistedMotor(m.MotorId, m.Alias))
                .ToList() ?? [];

            var expandedTel = _bus?.TelemetryCoordinator.GetExpandedNodes()
                .Select(x => new PersistedTelNode(x.MotorId, x.TopNode)).ToList();
            var plottedTel = _bus?.TelemetryCoordinator.GetPlottedPaths()
                .Select(x => new PersistedTelPath(x.MotorId, x.FullPath)).ToList();
            var telFreqs = _bus?.TelemetryCoordinator.ExportFrequencies();

            data = new PersistedProjectData(
                _format,
                _dataType,
                _unit,
                _selectedMotorId,
                _controlMode,
                _queryType,
                _posText, _velText, _tqeText, _accText,
                _vdText, _vqText, _cdText, _cqText,
                _kpText, _kdText, _periodicMsText,
                _pollHzText, _hexDisplay, _trendGroup, _trendWindowText,
                motors,
                _watchlist.ToList(),
                _consoleLog.TakeLast(100).ToList(),
                expandedTel,
                plottedTel,
                telFreqs,
                _language);
        }

        var json = JsonSerializer.SerializeToUtf8Bytes(data);
        return Task.FromResult(new ExtensionProjectState(ProjectStateVersion, json, []));
    }

    public Task<IPreparedProjectState> PrepareProjectAsync(ExtensionProjectState? state, CancellationToken token)
    {
        if (state is null || state.Json is null || state.Json.Length == 0)
        {
            return Task.FromResult<IPreparedProjectState>(new PreparedProjectState(() => ApplyProject(null)));
        }

        var parsed = JsonSerializer.Deserialize<PersistedProjectData>(state.Json);
        return Task.FromResult<IPreparedProjectState>(new PreparedProjectState(() => ApplyProject(parsed)));
    }

    private void ApplyProject(PersistedProjectData? data)
    {
        lock (_stateLock)
        {
            _watchlist.Clear();
            _consoleLog.Clear();
            _offlinePage = null;
            _offlinePageText = "1";

            if (data is null)
            {
                _language = _settings.Language;
                _format = _settings.DefaultFormat;
                _dataType = _settings.DefaultDataType;
                _unit = _settings.DefaultUnit;
                _selectedMotorId = 1;
                _bus?.EnsureMotor(1);
                _revision++;
                return;
            }

            _language = data.Language ?? _settings.Language;
            _format = data.Format;
            _dataType = data.DataType;
            _unit = data.Unit;
            _selectedMotorId = data.SelectedMotorId is >= 1 and <= 126 ? data.SelectedMotorId : (byte)1;
            _controlMode = data.ControlMode;
            _queryType = data.QueryType;
            _posText = data.PosText ?? "0";
            _velText = data.VelText ?? "0";
            _tqeText = data.TqeText ?? "0";
            _accText = data.AccText ?? "1";
            _vdText = data.VdText ?? "0";
            _vqText = data.VqText ?? "0";
            _cdText = data.CdText ?? "0";
            _cqText = data.CqText ?? "0";
            _kpText = data.KpText ?? "0";
            _kdText = data.KdText ?? "0";
            _periodicMsText = data.PeriodicMsText ?? "20";
            _pollHzText = data.PollHzText ?? "20";
            _hexDisplay = data.HexDisplay;
            _trendGroup = data.TrendGroup;
            _trendWindowText = data.TrendWindowText ?? "10";

            if (data.Watchlist is not null) _watchlist.AddRange(data.Watchlist);
            if (data.ConsoleLog is not null) _consoleLog.AddRange(data.ConsoleLog);

            if (_bus is not null)
            {
                if (data.Motors is not null)
                {
                    foreach (var m in data.Motors)
                    {
                        if (m.Id is >= 1 and <= 126)
                            _bus.EnsureMotor(m.Id, m.Alias ?? string.Empty);
                    }
                }
                _bus.TelemetryCoordinator.RestoreState(
                    data.ExpandedTelNodes?.Select(x => (x.MotorId, x.TopNode)),
                    data.PlottedTelPaths?.Select(x => (x.MotorId, x.FullPath)),
                    data.TelNodeFrequencies);
            }
            _revision++;
        }
    }

    public UiSnapshot BuildUiSnapshot()
    {
        var bus = _bus;
        if (bus is null)
        {
            var emptyChart = new PanelChart(1, []);
            return new UiSnapshot(
                _revision, _language, "", _format, _dataType, _unit, _selectedMotorId,
                _addMotorIdText, _motorAliasText, _controlMode, _queryType,
                _posText, _velText, _tqeText, _accText, _vdText, _vqText, _cdText, _cqText,
                _kpText, _kdText, _periodicMsText, _newIdText, _timedReturnUsText,
                _confPathText, _confValueText, _selectedConfPath, _confGroupFilter,
                _selectedTelRowId, _selectedTelTopNode, _telNodeHzText,
                _hexDisplay, _pollHzText,
                _consoleCmdText, _trendGroup, _trendWindowText, false,
                [], [], false, false, [], [], [], new HashSet<string>(), true, 0,
                null, "1", 0, 0, 0, false, false, "N/A", emptyChart, _notice);
                // Calibration defaults to null
        }

        var motors = bus.GetMotorSnapshots();
        var endpoints = bus.GetEndpoints();
        var winSec = ParseDoubleSafe(_trendWindowText, _settings.TrendWindowSeconds, 1.0, 120.0);

        lock (_stateLock)
        {
            var selectedMotor = motors.FirstOrDefault(m => m.MotorId == _selectedMotorId);
            var schedules = new List<TelemetryNodeScheduleSnapshot>();
            if (selectedMotor?.TelemetryTree is not null)
            {
                foreach (var top in selectedMotor.TelemetryTree.Children)
                    schedules.Add(bus.TelemetryCoordinator.GetNodeSnapshot(_selectedMotorId, top.Name));
            }

            var plottedForSelected = bus.TelemetryCoordinator.GetPlottedPaths()
                .Where(p => p.MotorId == _selectedMotorId)
                .Select(p => p.FullPath)
                .ToHashSet(StringComparer.Ordinal);

            var chart = bus.Trends.BuildChart(_selectedMotorId, _trendGroup, winSec, bus.TrendsPaused, _unit);
            return new UiSnapshot(
                _revision,
                _language,
                bus.GetSelectedEndpointKey(),
                _format, _dataType, _unit,
                _selectedMotorId, _addMotorIdText, _motorAliasText,
                _controlMode, _queryType,
                _posText, _velText, _tqeText, _accText, _vdText, _vqText, _cdText, _cqText,
                _kpText, _kdText, _periodicMsText,
                _newIdText, _timedReturnUsText,
                _confPathText, _confValueText, _selectedConfPath, _confGroupFilter,
                _selectedTelRowId, _selectedTelTopNode, _telNodeHzText,
                _hexDisplay, _pollHzText, _consoleCmdText,
                _trendGroup, _trendWindowText, bus.TrendsPaused,
                motors, endpoints, bus.IsSelectedEndpointSerial, bus.IsSerialConnected,
                _consoleLog.ToList(),
                _watchlist.ToList(),
                schedules,
                plottedForSelected,
                bus.TelemetryCoordinator.IsEnabled,
                bus.TelemetryCoordinator.ActiveNodeCount,
                _offlinePage, _offlinePageText,
                bus.TxCount, bus.RxCount, bus.DroppedCount,
                bus.IsPolling, bus.IsPeriodicControlActive,
                bus.ActiveEndpointLabel,
                chart,
                _notice,
                bus.CalibrationState);
        }
    }

    public PanelContent ReadPanel() => PanelBuilder.Build(BuildUiSnapshot());

    public async Task ExecuteActionAsync(string actionId, IReadOnlyDictionary<string, string> fields, CancellationToken token)
    {
        SyncFields(fields);
        var bus = _bus;
        if (bus is null)
        {
            SetNotice(new("Plugin is not started.", "插件尚未启动。"), isError: true);
            return;
        }

        try
        {
            switch (actionId)
            {
                case "set_language":
                    if (fields.TryGetValue("language", out var langStr) && Enum.TryParse<PluginLanguage>(langStr, ignoreCase: true, out var lang))
                    {
                        lock (_stateLock) { _language = lang; _revision++; }
                        RaiseProjectChanged();
                    }
                    break;

                case "set_channel":
                    if (fields.TryGetValue("channel", out var chKey))
                    {
                        bus.SelectEndpointByKey(chKey);
                        BumpRevision();
                        RaiseProjectChanged();
                    }
                    break;

                case "refresh_ports":
                {
                    var count = bus.RefreshSerialPorts();
                    SetNotice(new($"Refreshed serial ports: found {count} COM port(s).", $"已刷新串口：发现 {count} 个 COM 端口。"), isError: false);
                    break;
                }

                case "connect_port":
                    await bus.ConnectSelectedSerialAsync(token).ConfigureAwait(false);
                    SetNotice(new($"Connected {bus.ActiveEndpointLabel}.", $"已连接 {bus.ActiveEndpointLabel}。"), isError: false);
                    break;

                case "disconnect_port":
                    await bus.DisconnectSerialAsync().ConfigureAwait(false);
                    SetNotice(new("Serial port disconnected.", "已断开串口连接。"), isError: false);
                    break;

                case "set_format":
                    if (fields.TryGetValue("format", out var fStr) && Enum.TryParse<HighTorqueFrameFormat>(fStr, out var fmt))
                    {
                        lock (_stateLock) { _format = fmt; _revision++; }
                        RaiseProjectChanged();
                    }
                    break;

                case "set_data_type":
                    if (fields.TryGetValue("data_type", out var dtStr) && Enum.TryParse<HighTorqueDataType>(dtStr, out var dt))
                    {
                        lock (_stateLock) { _dataType = dt; _revision++; }
                        RaiseProjectChanged();
                    }
                    break;

                case "set_unit":
                    if (fields.TryGetValue("unit", out var uStr) && Enum.TryParse<HighTorqueUnit>(uStr, out var u))
                    {
                        lock (_stateLock) { _unit = u; _revision++; }
                        bus.Trends.NotifyUnitChanged();
                        RaiseProjectChanged();
                    }
                    break;

                case "set_conf_group":
                    if (fields.TryGetValue("conf_group", out var cg) && !string.IsNullOrWhiteSpace(cg))
                    {
                        lock (_stateLock) { _confGroupFilter = cg; _revision++; }
                    }
                    break;

                case "set_ctrl_mode":
                    if (fields.TryGetValue("ctrl_mode", out var cmStr) && Enum.TryParse<MotorMode>(cmStr, out var cm))
                    {
                        lock (_stateLock) { _controlMode = cm; _revision++; }
                        RaiseProjectChanged();
                    }
                    break;

                case "set_query_type":
                    if (fields.TryGetValue("query_type", out var qtStr) && Enum.TryParse<MotorQuery>(qtStr, out var qt))
                    {
                        lock (_stateLock) { _queryType = qt; _revision++; }
                        RaiseProjectChanged();
                    }
                    break;

                case "set_trend_group":
                    if (fields.TryGetValue("trend_group", out var tgStr) && Enum.TryParse<TrendGroup>(tgStr, out var tg))
                    {
                        lock (_stateLock) { _trendGroup = tg; _revision++; }
                        RaiseProjectChanged();
                    }
                    break;

                case "set_poll_hz":
                    if (fields.TryGetValue("poll_hz", out var hzStr) && int.TryParse(hzStr, out var hz) && hz > 0)
                    {
                        lock (_stateLock) { _pollHzText = hz.ToString(CultureInfo.InvariantCulture); _revision++; }
                        if (bus.IsPolling)
                            bus.StartPolling(Math.Max(10, 1000 / hz));
                        RaiseProjectChanged();
                    }
                    break;

                case "select_motor":
                    if (fields.TryGetValue("motor_list", out var midStr) && byte.TryParse(midStr, out var mid))
                    {
                        var alias = bus.GetMotorSnapshot(mid)?.Alias ?? string.Empty;
                        lock (_stateLock) { _selectedMotorId = mid; _motorAliasText = alias; _revision++; }
                        RaiseProjectChanged();
                    }
                    break;

                case "add_motor":
                {
                    var id = ParseMotorId(_addMotorIdText);
                    bus.EnsureMotor(id);
                    lock (_stateLock) { _selectedMotorId = id; _revision++; }
                    SetNotice(new($"Added Motor #{id}.", $"已添加电机 #{id}。"), isError: false);
                    RaiseProjectChanged();
                    break;
                }

                case "rename_motor":
                {
                    var alias = _motorAliasText.Trim();
                    bus.EnsureMotor(_selectedMotorId, alias);
                    SetNotice(new($"Updated alias for Motor #{_selectedMotorId}.", $"已更新电机 #{_selectedMotorId} 的别名。"), isError: false);
                    RaiseProjectChanged();
                    break;
                }

                case "remove_motor":
                {
                    var targetId = ResolveTargetMotorId(fields);
                    bus.RemoveMotor(targetId);
                    var next = bus.GetMotorSnapshots().FirstOrDefault()?.MotorId ?? (byte)1;
                    lock (_stateLock)
                    {
                        if (_selectedMotorId == targetId) _selectedMotorId = next;
                        _revision++;
                    }
                    SetNotice(new($"Removed Motor #{targetId} from list.", $"已从列表移除电机 #{targetId}。"), isError: false);
                    RaiseProjectChanged();
                    break;
                }

                case "scan_motors":
                {
                    // Convenience: if a recognized HighTorque COM adapter is selected but not yet connected, connect automatically.
                    if (bus.IsSelectedEndpointKnownHighTorqueSerial && !bus.IsSerialConnected)
                    {
                        await bus.ConnectSelectedSerialAsync(token).ConfigureAwait(false);
                    }
                    var found = await bus.ScanMotorsAsync(_settings.ScanTimeoutMs, token).ConfigureAwait(false);
                    if (found.Count > 0)
                    {
                        lock (_stateLock) { _selectedMotorId = found[0]; _revision++; }
                        SetNotice(new($"Found {found.Count} motor(s): {string.Join(", ", found)}.", $"扫描到 {found.Count} 台电机：{string.Join(", ", found)}。"), isError: false);
                        RaiseProjectChanged();
                    }
                    else
                    {
                        SetNotice(new("No motors responded to SCAN broadcast.", "未收到任何电机的扫描应答。"), isError: false);
                    }
                    break;
                }

                case "query_info":
                {
                    var targetId = ResolveTargetMotorId(fields);
                    await bus.QueryMotorInfoAsync(targetId, token).ConfigureAwait(false);
                    SetNotice(new($"Queried Motor #{targetId} info.", $"已查询电机 #{targetId} 信息。"), isError: false);
                    break;
                }

                case "motor_stop":
                {
                    var targetId = ResolveTargetMotorId(fields);
                    await bus.StopMotorAsync(targetId, token).ConfigureAwait(false);
                    SetNotice(new($"Sent STOP to Motor #{targetId}.", $"已向电机 #{targetId} 发送停止指令。"), isError: false);
                    break;
                }

                case "motor_brake":
                {
                    var targetId = ResolveTargetMotorId(fields);
                    await bus.BrakeMotorAsync(targetId, token).ConfigureAwait(false);
                    SetNotice(new($"Sent BRAKE to Motor #{targetId}.", $"已向电机 #{targetId} 发送刹车指令。"), isError: false);
                    break;
                }

                case "estop_all":
                    await bus.EmergencyStopAllAsync(token).ConfigureAwait(false);
                    SetNotice(new("E-STOP ALL executed.", "已执行全部急停。"), isError: false);
                    break;

                case "send_once":
                {
                    var req = BuildControlRequest();
                    var modeLabel = MotorErrorInfo.DescribeMode((byte)req.Mode);
                    await bus.SendControlOnceAsync(req, token).ConfigureAwait(false);
                    SetNotice(new($"Sent {modeLabel.English} to Motor #{req.MotorId}.", $"已发送 {modeLabel.Chinese} 到电机 #{req.MotorId}。"), isError: false);
                    break;
                }

                case "read_current_pos":
                {
                    var targetId = ResolveTargetMotorId(fields);
                    var posTurns = await bus.QueryPositionTurnsAsync(targetId, 400, token).ConfigureAwait(false);
                    if (!posTurns.HasValue)
                        throw new LocalizedPluginException(
                            $"No position telemetry received from Motor #{targetId}.",
                            $"尚未收到电机 #{targetId} 的位置反馈，请确认电机在线。");
                    HighTorqueUnit curUnit;
                    lock (_stateLock) curUnit = _unit;
                    var converted = HighTorqueConverter.FromTurns(posTurns.Value, curUnit);
                    var text = converted.ToString("F4", CultureInfo.InvariantCulture);
                    var unitLabel = HighTorqueConverter.PositionUnitLabel(curUnit);
                    lock (_stateLock)
                    {
                        _posText = text;
                        _revision++;
                    }
                    SetNotice(
                        new($"Filled Pos from Motor #{targetId}: {text} {unitLabel}.", $"已读取电机 #{targetId} 当前位置：{text} {unitLabel}。"),
                        isError: false);
                    break;
                }

                case "start_periodic":
                {
                    var req = BuildControlRequest();
                    var modeLabel = MotorErrorInfo.DescribeMode((byte)req.Mode);
                    var ms = (uint)Math.Clamp(ParseIntSafe(_periodicMsText, 20), 1, 10000);
                    await bus.StartPeriodicControlAsync(req, ms, token).ConfigureAwait(false);
                    SetNotice(new($"Started periodic {modeLabel.English} every {ms} ms.", $"已启动周期发送 {modeLabel.Chinese}（{ms} ms）。"), isError: false);
                    break;
                }

                case "stop_periodic":
                    await bus.StopPeriodicAsync(token).ConfigureAwait(false);
                    SetNotice(new("Periodic TX stopped.", "已停止周期发送。"), isError: false);
                    break;

                case "poll_once":
                    await bus.QueryStateOnceAsync(_selectedMotorId, _queryType, token).ConfigureAwait(false);
                    break;

                case "start_poll":
                {
                    var pollHz = Math.Clamp(ParseIntSafe(_pollHzText, 20), 1, 100);
                    bus.StartPolling(Math.Max(10, 1000 / pollHz));
                    SetNotice(new($"Started polling at {pollHz} Hz.", $"已开始 {pollHz} Hz 轮询。"), isError: false);
                    break;
                }

                case "stop_poll":
                    bus.StopPolling();
                    SetNotice(new("Polling stopped.", "已停止轮询。"), isError: false);
                    break;

                case "sys_pos_reset":
                {
                    var targetId = ResolveTargetMotorId(fields);
                    var ok = await bus.RunSystemActionAsync(targetId, MotorModeSystem.PosReset, 0, 0, _queryType, token).ConfigureAwait(false);
                    SetNotice(ok ? new("Zero position reset OK.", "重设零点成功。") : new("Zero position reset rejected.", "重设零点被电机拒绝。"), !ok);
                    break;
                }

                case "sys_config_write":
                {
                    var targetId = ResolveTargetMotorId(fields);
                    var ok = await bus.RunSystemActionAsync(targetId, MotorModeSystem.ConfigWrite, 0, 0, _queryType, token).ConfigureAwait(false);
                    SetNotice(ok ? new("Config saved to Flash.", "配置已保存到 Flash。") : new("Config save rejected.", "保存配置被电机拒绝。"), !ok);
                    break;
                }

                case "sys_reset":
                {
                    var targetId = ResolveTargetMotorId(fields);
                    await bus.RunSystemActionAsync(targetId, MotorModeSystem.Reset, 0, 0, _queryType, token).ConfigureAwait(false);
                    SetNotice(new($"Soft reset sent to Motor #{targetId}.", $"已向电机 #{targetId} 发送软重启。"), isError: false);
                    break;
                }

                case "sys_id_set":
                {
                    var newId = ParseMotorId(_newIdText);
                    var ok = await bus.RunSystemActionAsync(_selectedMotorId, MotorModeSystem.IdSet, newId, 0, _queryType, token).ConfigureAwait(false);
                    if (ok)
                    {
                        lock (_stateLock) { _selectedMotorId = newId; _revision++; }
                        RaiseProjectChanged();
                    }
                    SetNotice(ok ? new($"Motor ID changed to {newId}.", $"电机 ID 已修改为 {newId}。") : new("ID change rejected.", "修改 ID 被电机拒绝。"), !ok);
                    break;
                }

                case "sys_timed_return":
                {
                    var us = (uint)Math.Max(0, ParseLongSafe(_timedReturnUsText, 0));
                    var ok = await bus.RunSystemActionAsync(_selectedMotorId, MotorModeSystem.TimedReturn, 0, us, _queryType, token).ConfigureAwait(false);
                    SetNotice(ok ? new($"Timed return set to {us} µs.", $"周期上报已设为 {us} µs。") : new("Timed return rejected.", "周期上报设置被拒绝。"), !ok);
                    break;
                }

                case "cal_full":
                {
                    var targetId = ResolveTargetMotorId(fields);
                    var res = await bus.RunCalibrationSequenceAsync(targetId, CalibrationStepTracker.FullCalibrationSequence, saveToFlash: true, token).ConfigureAwait(false);
                    SetNotice(res.Message, isError: res.Phase is CalibrationPhase.Faulted or CalibrationPhase.TimedOut);
                    break;
                }

                case "cal_enc_in":
                {
                    var targetId = ResolveTargetMotorId(fields);
                    var res = await bus.RunCalibrationSequenceAsync(targetId, [MotorMode.MeasEncIn], saveToFlash: false, token).ConfigureAwait(false);
                    SetNotice(res.Message, isError: res.Phase is CalibrationPhase.Faulted or CalibrationPhase.TimedOut);
                    break;
                }

                case "cal_res":
                {
                    var targetId = ResolveTargetMotorId(fields);
                    var res = await bus.RunCalibrationSequenceAsync(targetId, [MotorMode.MeasRes], saveToFlash: false, token).ConfigureAwait(false);
                    SetNotice(res.Message, isError: res.Phase is CalibrationPhase.Faulted or CalibrationPhase.TimedOut);
                    break;
                }

                case "cal_ind":
                {
                    var targetId = ResolveTargetMotorId(fields);
                    var res = await bus.RunCalibrationSequenceAsync(targetId, [MotorMode.MeasInd], saveToFlash: false, token).ConfigureAwait(false);
                    SetNotice(res.Message, isError: res.Phase is CalibrationPhase.Faulted or CalibrationPhase.TimedOut);
                    break;
                }

                case "cal_kv":
                {
                    var targetId = ResolveTargetMotorId(fields);
                    var res = await bus.RunCalibrationSequenceAsync(targetId, [MotorMode.MeasKv], saveToFlash: false, token).ConfigureAwait(false);
                    SetNotice(res.Message, isError: res.Phase is CalibrationPhase.Faulted or CalibrationPhase.TimedOut);
                    break;
                }

                case "cal_cancel":
                    bus.CancelCalibration();
                    SetNotice(new("Cancelling calibration and sending STOP...", "正在取消校准并发送停止指令..."), isError: false);
                    break;

                case "conf_load":
                {
                    var tree = await bus.LoadTreeAsync(_selectedMotorId, "conf", token).ConfigureAwait(false);
                    var count = tree.EnumerateLeaves().Count();
                    SetNotice(new($"Loaded conf tree ({count} leaves).", $"已加载 conf 配置树（{count} 个参数）。"), isError: false);
                    break;
                }

                case "conf_refresh":
                {
                    var failedCount = await bus.RefreshTreeValuesAsync(_selectedMotorId, "conf", token).ConfigureAwait(false);
                    SetNotice(failedCount == 0
                        ? new("Refreshed conf values.", "已刷新 conf 参数值。")
                        : new($"Refreshed conf with {failedCount} skipped group(s).", $"已刷新 conf，跳过 {failedCount} 个超时分组。"),
                        isError: failedCount > 0);
                    break;
                }

                case "select_conf_node":
                    if (fields.TryGetValue("conf_table", out var path) && !string.IsNullOrWhiteSpace(path))
                    {
                        var val = bus.GetMotorSnapshot(_selectedMotorId)?.ConfigTree?.FindByPath(path)?.FormatValue(false) ?? string.Empty;
                        lock (_stateLock)
                        {
                            _selectedConfPath = path;
                            _confPathText = path;
                            _confValueText = val;
                            _revision++;
                        }
                    }
                    break;

                case "conf_write_node":
                {
                    if (string.IsNullOrWhiteSpace(_confPathText))
                        throw new InvalidOperationException("Enter a parameter path first.");
                    var reply = await bus.SetConfigNodeAsync(_selectedMotorId, _confPathText.Trim(), _confValueText.Trim(), token).ConfigureAwait(false);
                    SetNotice(new($"Wrote {_confPathText}: {reply}", $"已写入 {_confPathText}：{reply}"), isError: false);
                    break;
                }

                case "conf_export_json":
                {
                    if (!fields.TryGetValue("path", out var savePath) || string.IsNullOrWhiteSpace(savePath))
                        break;
                    var snap = bus.GetMotorSnapshot(_selectedMotorId);
                    if (snap?.ConfigTree is null && snap?.TelemetryTree is null)
                        throw new LocalizedPluginException(
                            "Load the config or telemetry tree before exporting JSON.",
                            "请先加载配置树或状态树，再导出 JSON。");
                    var json = MotorTreeNode.ExportJson(snap?.ConfigTree, snap?.TelemetryTree);
                    await File.WriteAllTextAsync(savePath, json, Encoding.UTF8, token).ConfigureAwait(false);
                    SetNotice(new($"Exported JSON to {savePath}.", $"已导出 JSON 到 {savePath}。"), isError: false);
                    break;
                }

                case "conf_import_json":
                {
                    if (!fields.TryGetValue("path", out var openPath) || string.IsNullOrWhiteSpace(openPath))
                        break;
                    var json = await File.ReadAllTextAsync(openPath, Encoding.UTF8, token).ConfigureAwait(false);
                    var pairs = MotorTreeNode.ParseConfigJson(json);
                    var okCount = 0;
                    var failCount = 0;
                    foreach (var (p, v) in pairs)
                    {
                        try
                        {
                            await bus.SetConfigNodeAsync(_selectedMotorId, p, v, token).ConfigureAwait(false);
                            okCount++;
                        }
                        catch { failCount++; }
                    }
                    SetNotice(new($"Imported {okCount} params ({failCount} failed).", $"已回写 {okCount} 项参数（失败 {failCount} 项）。"), failCount > 0);
                    break;
                }

                case "toggle_hex":
                    lock (_stateLock) { _hexDisplay = !_hexDisplay; _revision++; }
                    RaiseProjectChanged();
                    break;

                case "tel_load":
                {
                    // Build tel skeleton first without bulk-polling all values (on-demand polling starts when a group is expanded).
                    var tree = await bus.LoadTreeAsync(_selectedMotorId, "tel", token, fetchInitialValues: false).ConfigureAwait(false);
                    var count = tree.EnumerateLeaves().Count();
                    var firstTop = tree.Children.FirstOrDefault()?.Name ?? string.Empty;
                    lock (_stateLock)
                    {
                        if (!string.IsNullOrEmpty(firstTop) && string.IsNullOrEmpty(_selectedTelTopNode))
                        {
                            _selectedTelTopNode = firstTop;
                            _selectedTelRowId = $"group:{firstTop}";
                            _telNodeHzText = bus.TelemetryCoordinator.GetNodeFrequency(_selectedMotorId, firstTop).ToString("0.#", CultureInfo.InvariantCulture);
                        }
                        _revision++;
                    }
                    SetNotice(new(
                        $"Loaded tel tree ({tree.Children.Count} groups, {count} leaves). Expand a group to start on-demand polling.",
                        $"已加载 tel 状态树（{tree.Children.Count} 个分组，{count} 项）。展开任意分组即自动按需轮询。"), isError: false);
                    break;
                }

                case "select_tel_node":
                    if (fields.TryGetValue("tel_tree_table", out var telRowId) && !string.IsNullOrWhiteSpace(telRowId))
                    {
                        var topName = string.Empty;
                        if (telRowId.StartsWith("group:", StringComparison.Ordinal))
                            topName = telRowId["group:".Length..];
                        else if (telRowId.StartsWith("leaf:", StringComparison.Ordinal)
                            && TelemetryTreeCoordinator.TryExtractTopNode(telRowId["leaf:".Length..], out var extracted))
                            topName = extracted;

                        var hzText = !string.IsNullOrEmpty(topName)
                            ? bus.TelemetryCoordinator.GetNodeFrequency(_selectedMotorId, topName).ToString("0.#", CultureInfo.InvariantCulture)
                            : _telNodeHzText;

                        lock (_stateLock)
                        {
                            _selectedTelRowId = telRowId;
                            if (!string.IsNullOrEmpty(topName)) _selectedTelTopNode = topName;
                            _telNodeHzText = hzText;
                            _revision++;
                        }
                    }
                    break;

                case "tel_toggle_expand":
                {
                    var top = _selectedTelTopNode;
                    if (string.IsNullOrWhiteSpace(top))
                        throw new LocalizedPluginException("Select a telemetry group row first.", "请先选择一个状态树分组。");
                    var expanded = bus.TelemetryCoordinator.ToggleExpanded(_selectedMotorId, top);
                    if (expanded)
                    {
                        await bus.RefreshSubtreeAsync(_selectedMotorId, "tel", top, token).ConfigureAwait(false);
                    }
                    SetNotice(expanded
                        ? new($"Expanded tel.{top} (on-demand polling active).", $"已展开 tel.{top}（按需轮询已启动）。")
                        : new($"Collapsed tel.{top} (polling stopped).", $"已折叠 tel.{top}（已停止该分组轮询）。"), isError: false);
                    RaiseProjectChanged();
                    break;
                }

                case "tel_set_node_hz":
                    if (fields.TryGetValue("tel_node_hz", out var nodeHzStr)
                        && double.TryParse(nodeHzStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var nodeHz)
                        && !string.IsNullOrWhiteSpace(_selectedTelTopNode))
                    {
                        SetTelemetryNodeFrequency(_selectedMotorId, _selectedTelTopNode, nodeHz);
                        SetNotice(new($"Set tel.{_selectedTelTopNode} poll rate to {nodeHz:0.#} Hz.", $"已将 tel.{_selectedTelTopNode} 更新频率设为 {nodeHz:0.#} Hz。"), isError: false);
                    }
                    break;

                case "tel_refresh_node":
                {
                    var top = _selectedTelTopNode;
                    if (string.IsNullOrWhiteSpace(top))
                        throw new LocalizedPluginException("Select a telemetry group first.", "请先选择一个状态树分组。");
                    await bus.RefreshSubtreeAsync(_selectedMotorId, "tel", top, token).ConfigureAwait(false);
                    SetNotice(new($"Refreshed tel.{top}.", $"已刷新 tel.{top}。"), isError: false);
                    break;
                }

                case "tel_toggle_plot":
                {
                    if (!_selectedTelRowId.StartsWith("leaf:", StringComparison.Ordinal))
                        throw new LocalizedPluginException("Select a leaf row inside an expanded telemetry group first.", "请先展开状态树分组并选择一个叶子参数。");
                    var leafPath = _selectedTelRowId["leaf:".Length..];
                    var added = ToggleTelemetryPlotPath(_selectedMotorId, leafPath);
                    SetNotice(added
                        ? new($"Added {leafPath} to waveform plot.", $"已将 {leafPath} 添加到实时波形。")
                        : new($"Removed {leafPath} from waveform plot.", $"已将 {leafPath} 移出实时波形。"), isError: false);
                    break;
                }

                case "tel_toggle_coordinator":
                    bus.TelemetryCoordinator.IsEnabled = !bus.TelemetryCoordinator.IsEnabled;
                    SetNotice(bus.TelemetryCoordinator.IsEnabled
                        ? new("Telemetry tree auto-polling resumed.", "已恢复状态树按需轮询。")
                        : new("Telemetry tree auto-polling paused.", "已暂停状态树按需轮询。"), isError: false);
                    break;

                case "tel_refresh":
                {
                    var failedCount = await bus.RefreshTreeValuesAsync(_selectedMotorId, "tel", token).ConfigureAwait(false);
                    SetNotice(failedCount == 0
                        ? new("Refreshed all tel values.", "已全量刷新 tel 状态值。")
                        : new($"Refreshed tel with {failedCount} skipped group(s).", $"已刷新 tel，跳过 {failedCount} 个超时分组。"),
                        isError: failedCount > 0);
                    break;
                }

                case "watch_pos": AddWatch("pos"); break;
                case "watch_vel": AddWatch("vel"); break;
                case "watch_tqe": AddWatch("tqe"); break;
                case "watch_temp": AddWatch("temp"); break;
                case "watch_clear":
                    lock (_stateLock) { _watchlist.Clear(); _revision++; }
                    RaiseProjectChanged();
                    break;

                case "console_exec":
                    await RunConsoleInputAsync(_consoleCmdText, bus, token).ConfigureAwait(false);
                    break;

                case "console_help":
                    await RunConsoleInputAsync("help", bus, token).ConfigureAwait(false);
                    break;

                case "console_name_conf":
                    await RunConsoleInputAsync("name conf", bus, token).ConfigureAwait(false);
                    break;

                case "console_name_tel":
                    await RunConsoleInputAsync("name tel", bus, token).ConfigureAwait(false);
                    break;

                case "console_clear":
                    lock (_stateLock) { _consoleLog.Clear(); _revision++; }
                    RaiseProjectChanged();
                    break;

                case "trend_apply_window":
                    BumpRevision();
                    RaiseProjectChanged();
                    break;

                case "trend_toggle_pause":
                    bus.TrendsPaused = !bus.TrendsPaused;
                    BumpRevision();
                    break;

                case "trend_clear":
                    bus.Trends.Clear();
                    BumpRevision();
                    break;

                case "offline_open":
                {
                    if (!fields.TryGetValue("path", out var recPath) || string.IsNullOrWhiteSpace(recPath))
                        break;
                    var page = await bus.DecodeOfflineRecordingAsync(recPath, 1, 200, token).ConfigureAwait(false);
                    lock (_stateLock) { _offlinePage = page; _offlinePageText = "1"; _revision++; }
                    break;
                }

                case "offline_prev":
                case "offline_next":
                {
                    if (_offlinePage is null) break;
                    var cur = ParseIntSafe(_offlinePageText, _offlinePage.Page);
                    var target = actionId == "offline_prev" ? Math.Max(1, cur - 1) : cur + 1;
                    var page = await bus.DecodeOfflineRecordingAsync(_offlinePage.Path, target, 200, token).ConfigureAwait(false);
                    lock (_stateLock) { _offlinePage = page; _offlinePageText = page.Page.ToString(CultureInfo.InvariantCulture); _revision++; }
                    break;
                }
            }
        }
        catch (PeriodicChannelReservedException)
        {
            SetNotice(new("Channel periodic slot is already occupied by another owner.", "目标通道的周期发送任务已被占用。"), isError: true);
        }
        catch (Exception ex)
        {
            _context?.Log(PluginLogLevel.Warning, $"Action '{actionId}' failed: {ex.Message}", ex);
            SetNotice(PluginText.FromException(ex), isError: true);
        }
    }

    private async Task RunConsoleInputAsync(string input, HighTorqueBusService bus, CancellationToken token)
    {
        var parsed = ConsoleRouter.Parse(input, _selectedMotorId);
        var ts = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        if (parsed.Kind == ConsoleCommandKind.Invalid)
        {
            AppendLog(ts, "-", input, parsed.Error ?? "Invalid command", true);
            SetNotice(new(parsed.Error ?? "Invalid command", parsed.Error ?? "无效指令"), isError: true);
            return;
        }

        switch (parsed.Kind)
        {
            case ConsoleCommandKind.ToolsInit:
            {
                var ids = await bus.ScanMotorsAsync(_settings.ScanTimeoutMs, token).ConfigureAwait(false);
                AppendLog(ts, "tools", input, ids.Count > 0 ? $"Found: {string.Join(",", ids)}" : "No motors found", false);
                break;
            }
            case ConsoleCommandKind.ToolsId:
            {
                var src = parsed.TargetMotorId ?? _selectedMotorId;
                var ok = await bus.RunSystemActionAsync(src, MotorModeSystem.IdSet, parsed.NewMotorId!.Value, 0, _queryType, token).ConfigureAwait(false);
                AppendLog(ts, $"#{src}", input, ok ? $"OK -> #{parsed.NewMotorId}" : "Rejected", !ok);
                break;
            }
            case ConsoleCommandKind.ToolsSave:
            case ConsoleCommandKind.ToolsZero:
            case ConsoleCommandKind.ToolsReset:
            case ConsoleCommandKind.ToolsStop:
            case ConsoleCommandKind.ToolsCali:
            {
                var targets = parsed.Broadcast
                    ? bus.GetMotorSnapshots().Select(m => m.MotorId).ToList()
                    : [parsed.TargetMotorId ?? _selectedMotorId];

                foreach (var mid in targets)
                {
                    if (parsed.Kind == ConsoleCommandKind.ToolsSave)
                        await bus.RunSystemActionAsync(mid, MotorModeSystem.ConfigWrite, 0, 0, _queryType, token).ConfigureAwait(false);
                    else if (parsed.Kind == ConsoleCommandKind.ToolsZero)
                        await bus.RunSystemActionAsync(mid, MotorModeSystem.PosReset, 0, 0, _queryType, token).ConfigureAwait(false);
                    else if (parsed.Kind == ConsoleCommandKind.ToolsReset)
                        await bus.RunSystemActionAsync(mid, MotorModeSystem.Reset, 0, 0, _queryType, token).ConfigureAwait(false);
                    else if (parsed.Kind == ConsoleCommandKind.ToolsStop)
                        await bus.StopMotorAsync(mid, token).ConfigureAwait(false);
                    else if (parsed.Kind == ConsoleCommandKind.ToolsCali)
                    {
                        var steps = parsed.SkipBaseCheck
                            ? new[] { MotorMode.MeasEncIn }
                            : CalibrationStepTracker.FullCalibrationSequence;
                        var calRes = await bus.RunCalibrationSequenceAsync(mid, steps, saveToFlash: true, token).ConfigureAwait(false);
                        var isErr = calRes.Phase is CalibrationPhase.Faulted or CalibrationPhase.TimedOut;
                        AppendLog(ts, $"#{mid}", input, PluginText.Resolve(calRes.Message, _language), isErr);
                        continue;
                    }

                    AppendLog(ts, $"#{mid}", input, "OK", false);
                }
                break;
            }
            case ConsoleCommandKind.MotorText:
            {
                var targets = parsed.Broadcast
                    ? bus.GetMotorSnapshots().Select(m => m.MotorId).ToList()
                    : [parsed.TargetMotorId ?? _selectedMotorId];

                foreach (var mid in targets)
                {
                    var reply = await bus.ExecuteTextCommandAsync(mid, parsed.Payload, 1500, token).ConfigureAwait(false);
                    AppendLog(ts, $"#{mid}", parsed.Payload, reply.Trim(), false);
                }
                break;
            }
        }
    }

    private void AddWatch(string signal)
    {
        var key = $"m{_selectedMotorId}.{signal}";
        lock (_stateLock)
        {
            if (_watchlist.All(w => w.Key != key))
                _watchlist.Add(new WatchlistEntry(key, _selectedMotorId, signal));
            _revision++;
        }
        RaiseProjectChanged();
    }

    private void AppendLog(string ts, string target, string cmd, string result, bool isError)
    {
        lock (_stateLock)
        {
            _consoleLog.Add(new ConsoleLogEntry(ts, target, cmd, result, isError));
            if (_consoleLog.Count > 200)
                _consoleLog.RemoveAt(0);
            _revision++;
        }
    }

    private void SyncFields(IReadOnlyDictionary<string, string> fields)
    {
        lock (_stateLock)
        {
            if (fields.TryGetValue("add_motor_id", out var v)) _addMotorIdText = v;
            if (fields.TryGetValue("motor_alias", out v)) _motorAliasText = v;
            if (fields.TryGetValue("pos", out v)) _posText = v;
            if (fields.TryGetValue("vel", out v)) _velText = v;
            if (fields.TryGetValue("tqe", out v)) _tqeText = v;
            if (fields.TryGetValue("acc", out v)) _accText = v;
            if (fields.TryGetValue("vd", out v)) _vdText = v;
            if (fields.TryGetValue("vq", out v)) _vqText = v;
            if (fields.TryGetValue("cd", out v)) _cdText = v;
            if (fields.TryGetValue("cq", out v)) _cqText = v;
            if (fields.TryGetValue("kp", out v)) _kpText = v;
            if (fields.TryGetValue("kd", out v)) _kdText = v;
            if (fields.TryGetValue("periodic_ms", out v)) _periodicMsText = v;
            if (fields.TryGetValue("new_motor_id", out v)) _newIdText = v;
            if (fields.TryGetValue("timed_return_us", out v)) _timedReturnUsText = v;
            if (fields.TryGetValue("conf_path", out v)) _confPathText = v;
            if (fields.TryGetValue("conf_value", out v)) _confValueText = v;
            if (fields.TryGetValue("console_cmd", out v)) _consoleCmdText = v;
            if (fields.TryGetValue("trend_window", out v)) _trendWindowText = v;
            if (fields.TryGetValue("offline_page", out v)) _offlinePageText = v;
        }
    }

    private ControlCommandRequest BuildControlRequest() => new(
        _selectedMotorId,
        _controlMode,
        _queryType,
        ParseFloatSafe(_posText, 0),
        ParseFloatSafe(_velText, 0),
        ParseFloatSafe(_tqeText, 0),
        ParseFloatSafe(_accText, 0),
        ParseFloatSafe(_vdText, 0),
        ParseFloatSafe(_vqText, 0),
        ParseFloatSafe(_cdText, 0),
        ParseFloatSafe(_cqText, 0),
        ParseFloatSafe(_kpText, 0),
        ParseFloatSafe(_kdText, 0),
        _unit);

    private byte ResolveTargetMotorId(IReadOnlyDictionary<string, string> fields)
    {
        if (fields.TryGetValue("motor_id", out var raw)
            && byte.TryParse(raw.Trim(), out var parsed)
            && parsed is >= HighTorqueProtocol.MotorIdMin and <= HighTorqueProtocol.MotorIdMax)
        {
            return parsed;
        }
        return _selectedMotorId;
    }

    private void OnMotorDiscovered(byte motorId) => BumpRevision();

    private void SetNotice(PanelText summary, bool isError)
    {
        lock (_stateLock)
        {
            _notice = new PanelNotice(summary, [], isError);
            _revision++;
        }
    }

    private void BumpRevision()
    {
        lock (_stateLock) _revision++;
    }

    private void RaiseProjectChanged() => ProjectChanged?.Invoke(this, EventArgs.Empty);

    private static byte ParseMotorId(string text)
    {
        if (!byte.TryParse(text.Trim(), out var id) || id < HighTorqueProtocol.MotorIdMin || id > HighTorqueProtocol.MotorIdMax)
            throw new LocalizedPluginException(
                $"Motor ID must be between {HighTorqueProtocol.MotorIdMin} and {HighTorqueProtocol.MotorIdMax}.",
                $"电机 ID 必须在 {HighTorqueProtocol.MotorIdMin} 到 {HighTorqueProtocol.MotorIdMax} 之间。");
        return id;
    }

    private static float ParseFloatSafe(string text, float fallback) =>
        float.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && float.IsFinite(v) ? v : fallback;

    private static double ParseDoubleSafe(string text, double fallback, double min, double max) =>
        double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v)
            ? Math.Clamp(v, min, max)
            : fallback;

    private static int ParseIntSafe(string text, int fallback) =>
        int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    private static long ParseLongSafe(string text, long fallback) =>
        long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    private sealed class PreparedProjectState(Action apply) : IPreparedProjectState
    {
        public void Apply() => apply();
    }

    private sealed record PersistedMotor(byte Id, string? Alias);
    private sealed record PersistedTelNode(byte MotorId, string TopNode);
    private sealed record PersistedTelPath(byte MotorId, string FullPath);

    private sealed record PersistedProjectData(
        HighTorqueFrameFormat Format,
        HighTorqueDataType DataType,
        HighTorqueUnit Unit,
        byte SelectedMotorId,
        MotorMode ControlMode,
        MotorQuery QueryType,
        string? PosText,
        string? VelText,
        string? TqeText,
        string? AccText,
        string? VdText,
        string? VqText,
        string? CdText,
        string? CqText,
        string? KpText,
        string? KdText,
        string? PeriodicMsText,
        string? PollHzText,
        bool HexDisplay,
        TrendGroup TrendGroup,
        string? TrendWindowText,
        List<PersistedMotor>? Motors,
        List<WatchlistEntry>? Watchlist,
        List<ConsoleLogEntry>? ConsoleLog,
        List<PersistedTelNode>? ExpandedTelNodes = null,
        List<PersistedTelPath>? PlottedTelPaths = null,
        Dictionary<string, double>? TelNodeFrequencies = null,
        PluginLanguage? Language = null);
}
