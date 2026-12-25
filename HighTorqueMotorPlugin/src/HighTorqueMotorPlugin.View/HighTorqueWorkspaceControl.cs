using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using DmCanStudio.Contracts;
using HighTorqueMotorPlugin.Protocol;
using HighTorqueMotorPlugin.Services;

namespace HighTorqueMotorPlugin.View;

/// <summary>
/// Native Avalonia desktop workspace for HighTorque Motor Debug (v1.1.4).
/// Features live Chinese/English switching, hierarchical conf/tel TreeViews with on-demand polling,
/// inline config editing, embedded host time-series chart, in-place overview rendering, and console.
/// </summary>
public sealed class HighTorqueWorkspaceControl : UserControl
{
    private const string PluginVersion = "1.1.4";

    private sealed record ChoiceItem(string Value, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record OverviewRowBinding(Grid Row, TextBlock[] Cells);

    private readonly HighTorqueMotorExtension _ext;
    private readonly DispatcherTimer _refreshTimer;
    private bool _detached;
    private bool _suppressUiEvents;
    private long _lastAppliedRevision = -1;
    private bool? _lastIsZh;
    private int _lastBuiltTelMotorId = -1;
    private MotorTreeNode? _lastBuiltTelRoot;
    private int _lastBuiltConfMotorId = -1;
    private MotorTreeNode? _lastBuiltConfRoot;
    private string _confSearchFilter = string.Empty;
    private bool _lastHexDisplay;
    private string _lastSyncedPosText = "0";

    // Header controls
    private readonly TextBlock _langLabel = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
    private readonly ComboBox _langCombo = new() { MinWidth = 92 };
    private readonly TextBlock _endpointLabel = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
    private readonly ComboBox _endpointCombo = new() { MinWidth = 220, MaxWidth = 340 };
    private readonly Button _refreshPortsBtn = new();
    private readonly Button _connectBtn = new();
    private readonly Button _disconnectBtn = new();
    private readonly TextBlock _formatLabel = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
    private readonly ComboBox _formatCombo = new() { MinWidth = 110 };
    private readonly TextBlock _dataTypeLabel = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
    private readonly ComboBox _dataTypeCombo = new() { MinWidth = 130 };
    private readonly TextBlock _unitLabel = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
    private readonly ComboBox _unitCombo = new() { MinWidth = 95 };
    private readonly Button _scanBtn = new();
    private readonly TextBox _addMotorIdBox = new() { Width = 50, Text = "1", PlaceholderText = "ID" };
    private readonly Button _addMotorBtn = new();
    private readonly Button _infoBtn = new();
    private readonly Button _stopBtn = new();
    private readonly Button _brakeBtn = new();
    private readonly Button _estopBtn = new()
    {
        Background = new SolidColorBrush(Color.Parse("#C62828")),
        Foreground = Brushes.White,
        FontWeight = FontWeight.SemiBold
    };
    private readonly Border _noticeBanner = new() { Padding = new Thickness(8, 5), CornerRadius = new CornerRadius(4), IsVisible = false };
    private readonly TextBlock _noticeText = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };

    // Left motor list & trees
    private readonly TextBlock _motorListTitle = new() { FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 4) };
    private readonly ListBox _motorListBox = new() { MaxHeight = 130 };
    private readonly TabItem _telTreeTabItem = new();
    private readonly TabItem _confTreeTabItem = new();
    private readonly TreeView _telTreeView = new();
    private readonly TreeView _confTreeView = new();
    private readonly Button _telLoadBtn = new() { Padding = new Thickness(7, 3), FontSize = 12 };
    private readonly Button _telRefreshAllBtn = new() { Padding = new Thickness(7, 3), FontSize = 12 };
    private readonly Button _telAutoPollBtn = new() { Padding = new Thickness(7, 3), FontSize = 12 };
    private readonly Button _hexToggleBtn = new() { Padding = new Thickness(7, 3), FontSize = 12 };
    private readonly TextBlock _telTreeHint = new() { FontSize = 11, Opacity = 0.75, TextWrapping = TextWrapping.Wrap };
    private readonly Button _confLoadBtn = new() { Padding = new Thickness(7, 3), FontSize = 12 };
    private readonly Button _confRefreshBtn = new() { Padding = new Thickness(7, 3), FontSize = 12 };
    private readonly Button _confSaveBtn = new() { Padding = new Thickness(7, 3), FontSize = 12 };
    private readonly Button _confExportBtn = new() { Padding = new Thickness(7, 3), FontSize = 12 };
    private readonly Button _confImportBtn = new() { Padding = new Thickness(7, 3), FontSize = 12 };
    private readonly TextBox _confSearchBox = new() { MinWidth = 120, FontSize = 12 };
    private readonly TextBlock _confTreeHint = new() { FontSize = 11, Opacity = 0.75, TextWrapping = TextWrapping.Wrap };

    // In-place tree value/status updaters
    private readonly Dictionary<string, (MotorTreeNode Node, TextBlock ValueText, TextBlock PlotBadge)> _telLeafBindings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (TreeViewItem Item, TextBlock StatusText)> _telGroupBindings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (MotorTreeNode Node, TextBlock ValueText)> _confLeafBindings = new(StringComparer.Ordinal);

    // Right main tabs
    private readonly TabItem _waveformTabItem = new();
    private readonly TabItem _controlTabItem = new();
    private readonly TabItem _overviewTabItem = new();
    private readonly TabItem _systemTabItem = new();

    // Waveform tab
    private readonly TextBlock _trendGroupLabel = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
    private readonly ComboBox _trendGroupCombo = new() { MinWidth = 175 };
    private readonly TextBlock _trendWindowLabel = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
    private readonly TextBox _trendWindowBox = new() { Width = 64, Text = "10" };
    private readonly Button _trendApplyBtn = new();
    private readonly Button _trendPauseBtn = new();
    private readonly Button _trendClearBtn = new();
    private readonly WrapPanel _seriesCheckPanel = new() { Orientation = Orientation.Horizontal };
    private string _lastSeriesSignature = string.Empty;

    // Control tab
    private readonly TextBlock _ctrlModeLabel = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
    private readonly ComboBox _ctrlModeCombo = new() { MinWidth = 230 };
    private readonly TextBlock _queryTypeLabel = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
    private readonly ComboBox _queryTypeCombo = new() { MinWidth = 245 };
    private readonly TextBlock _periodicMsLabel = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
    private readonly TextBox _periodicMsBox = new() { Width = 76, Text = "20" };
    private readonly TextBlock _posLabel = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
    private readonly TextBlock _velLabel = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
    private readonly TextBlock _tqeLabel = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
    private readonly TextBlock _accLabel = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
    private readonly TextBlock _kpLabel = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
    private readonly TextBlock _kdLabel = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
    private readonly TextBlock _vdLabel = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
    private readonly TextBlock _vqLabel = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
    private readonly TextBlock _cdLabel = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
    private readonly TextBlock _cqLabel = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
    private readonly TextBox _posBox = new() { Width = 88, Text = "0" };
    private readonly TextBox _velBox = new() { Width = 88, Text = "0" };
    private readonly TextBox _tqeBox = new() { Width = 88, Text = "0" };
    private readonly TextBox _accBox = new() { Width = 88, Text = "1" };
    private readonly TextBox _kpBox = new() { Width = 88, Text = "0" };
    private readonly TextBox _kdBox = new() { Width = 88, Text = "0" };
    private readonly TextBox _vdBox = new() { Width = 88, Text = "0" };
    private readonly TextBox _vqBox = new() { Width = 88, Text = "0" };
    private readonly TextBox _cdBox = new() { Width = 88, Text = "0" };
    private readonly TextBox _cqBox = new() { Width = 88, Text = "0" };
    private StackPanel _posField = null!;
    private StackPanel _velField = null!;
    private StackPanel _tqeField = null!;
    private StackPanel _accField = null!;
    private StackPanel _kpField = null!;
    private StackPanel _kdField = null!;
    private StackPanel _vdField = null!;
    private StackPanel _vqField = null!;
    private StackPanel _cdField = null!;
    private StackPanel _cqField = null!;
    private readonly TextBlock _noParamsHint = new() { FontSize = 12, Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center, IsVisible = false };
    private readonly Button _readCurrentPosBtn = new() { Padding = new Thickness(7, 3), FontSize = 12 };
    private readonly Button _sendOnceBtn = new();
    private readonly Button _startPerBtn = new();
    private readonly Button _stopPerBtn = new();
    private readonly Button _pollOnceBtn = new();
    private readonly Button _pollStartBtn = new();
    private readonly Button _pollStopBtn = new();
    private readonly TextBlock _kpiSummaryText = new() { FontFamily = new FontFamily("Consolas, monospace"), FontSize = 12, TextWrapping = TextWrapping.Wrap };

    // Overview tab (in-place row bindings)
    private readonly TextBlock _overviewPollLabel = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
    private readonly ComboBox _overviewPollHzCombo = new() { MinWidth = 82 };
    private readonly Button _overviewStartBtn = new();
    private readonly Button _overviewStopBtn = new();
    private readonly TextBlock[] _overviewHeaderCells = new TextBlock[9];
    private readonly StackPanel _overviewRowsPanel = new() { Spacing = 2 };
    private readonly Dictionary<byte, OverviewRowBinding> _overviewRowBindings = [];
    private string _lastOverviewMotorKey = string.Empty;

    // System & Calibration tab
    private readonly TextBlock _sysSectionTitle = new() { FontWeight = FontWeight.SemiBold };
    private readonly Button _rezeroBtn = new();
    private readonly Button _sysSaveBtn = new();
    private readonly Button _sysResetBtn = new();
    private readonly TextBlock _newIdLabel = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
    private readonly TextBox _newIdBox = new() { Width = 72, Text = "2" };
    private readonly Button _changeIdBtn = new();
    private readonly TextBlock _timedReturnLabel = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
    private readonly TextBox _timedReturnBox = new() { Width = 96, Text = "0" };
    private readonly Button _timedReturnBtn = new();
    private readonly TextBlock _calSectionTitle = new() { FontWeight = FontWeight.SemiBold };
    private readonly Button _calFullBtn = new() { FontWeight = FontWeight.SemiBold };
    private readonly Button _calEncBtn = new();
    private readonly Button _calResBtn = new();
    private readonly Button _calIndBtn = new();
    private readonly Button _calKvBtn = new();
    private readonly Button _calCancelBtn = new()
    {
        Background = new SolidColorBrush(Color.Parse("#C62828")),
        Foreground = Brushes.White,
        IsEnabled = false
    };
    private readonly Border _calStatusBorder = new()
    {
        Padding = new Thickness(8, 6),
        CornerRadius = new CornerRadius(4),
        BorderThickness = new Thickness(1),
        IsVisible = false
    };
    private readonly TextBlock _calStatusText = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly ProgressBar _calProgressBar = new() { Minimum = 0, Maximum = 100, Height = 8, Value = 0 };
    private readonly TextBlock _sysHintText = new() { Opacity = 0.7, FontSize = 11, TextWrapping = TextWrapping.Wrap };

    // Console dock
    private readonly TextBlock _consoleTitle = new() { FontWeight = FontWeight.SemiBold, FontSize = 12, Margin = new Thickness(0, 0, 0, 2) };
    private readonly ListBox _consoleListBox = new();
    private readonly TextBox _consoleInputBox = new();
    private readonly Button _consoleExecBtn = new();
    private readonly Button _consoleHelpBtn = new() { Content = "help" };
    private readonly Button _consoleClearBtn = new();
    private int _lastConsoleCount = -1;

    // Footer
    private readonly TextBlock _footerStatusText = new() { FontSize = 11, Opacity = 0.8, TextWrapping = TextWrapping.Wrap };

    // Choice lists
    private List<ChoiceItem> _langChoices = [];
    private List<ChoiceItem> _formatChoices = [];
    private List<ChoiceItem> _dataTypeChoices = [];
    private List<ChoiceItem> _unitChoices = [];
    private List<ChoiceItem> _trendGroupChoices = [];
    private List<ChoiceItem> _ctrlModeChoices = [];
    private List<ChoiceItem> _queryTypeChoices = [];
    private List<ChoiceItem> _pollHzChoices = [];
    private List<TransportEndpoint> _cachedEndpoints = [];
    private List<MotorStateSnapshot> _cachedMotors = [];

    public HighTorqueWorkspaceControl(HighTorqueMotorExtension extension, IDesktopWorkspaceCharts charts)
    {
        _ext = extension;
        Content = BuildLayout(charts);
        ApplyLanguage(PluginText.IsChinese(extension.Language));
        WireEvents();

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _refreshTimer.Tick += (_, _) => RefreshFromExtension();
        _refreshTimer.Start();

        RefreshFromExtension(force: true);
    }

    public void DetachFromHost()
    {
        if (_detached) return;
        _detached = true;
        _refreshTimer.Stop();
    }

    private bool CurrentIsZh => _lastIsZh ?? PluginText.IsChinese(_ext.Language);
    private string L(string en, string zh) => CurrentIsZh ? zh : en;

    private void ApplyLanguage(bool isZh)
    {
        _lastIsZh = isZh;
        string T(string en, string zh) => isZh ? zh : en;

        // Toolbar labels & buttons
        _langLabel.Text = T("Lang", "语言");
        _endpointLabel.Text = T("Channel / Port", "通道/串口");
        _refreshPortsBtn.Content = T("Refresh", "刷新端口");
        _connectBtn.Content = T("Connect COM", "连接串口");
        _disconnectBtn.Content = T("Disconnect", "断开串口");
        _formatLabel.Text = T("Format", "格式");
        _dataTypeLabel.Text = T("Encoding", "编码");
        _unitLabel.Text = T("Unit", "单位");
        _scanBtn.Content = T("Scan Motors", "扫描电机");
        _addMotorBtn.Content = T("Add ID", "添加ID");
        _infoBtn.Content = T("Query Info", "查信息");
        _stopBtn.Content = T("Stop", "停止");
        _brakeBtn.Content = T("Brake", "刹车");
        _estopBtn.Content = T("E-STOP ALL", "全部急停");

        // Left pane
        _motorListTitle.Text = T("Motors", "电机列表");
        _telTreeTabItem.Header = T("Telemetry (tel)", "状态树 (tel)");
        _confTreeTabItem.Header = T("Config (conf)", "配置树 (conf)");
        _telLoadBtn.Content = T("Load Tree", "加载状态树");
        _telRefreshAllBtn.Content = T("Refresh All", "全量刷新");
        _confLoadBtn.Content = T("Load Tree", "加载配置树");
        _confRefreshBtn.Content = T("Refresh", "刷新");
        _confSaveBtn.Content = T("Save Flash", "存Flash");
        _confExportBtn.Content = T("Export JSON", "导出JSON");
        _confImportBtn.Content = T("Import JSON", "导入JSON");
        _confSearchBox.PlaceholderText = T("Filter config path...", "筛选配置路径...");
        _confTreeHint.Text = T(
            "Double-click a leaf to edit inline (bool dropdown / Enter to write, Esc to cancel).",
            "双击叶子参数进入内联编辑（bool 下拉 / 数值回车写入，Esc 取消）。");

        // Main tabs
        _waveformTabItem.Header = T("Waveform", "实时波形");
        _controlTabItem.Header = T("Motor Control", "电机控制");
        _overviewTabItem.Header = T("Overview", "多电机总览");
        _systemTabItem.Header = T("System & Calib", "系统与校准");

        // Waveform tab
        _trendGroupLabel.Text = T("Signals", "信号组");
        _trendWindowLabel.Text = T("Window (s)", "窗口(s)");
        _trendApplyBtn.Content = T("Apply", "应用窗口");
        _trendClearBtn.Content = T("Clear", "清空波形");

        // Control tab
        _ctrlModeLabel.Text = T("Control Mode", "控制模式");
        _queryTypeLabel.Text = T("Feedback Query", "反馈查询");
        _periodicMsLabel.Text = T("Period (ms)", "周期(ms)");
        _tqeLabel.Text = T("Torque (Nm)", "力矩 Tqe(Nm)");
        _vdLabel.Text = T("Vd (V)", "D轴电压 Vd(V)");
        _vqLabel.Text = T("Vq (V)", "Q轴电压 Vq(V)");
        _cdLabel.Text = T("Id (A)", "D轴电流 Id(A)");
        _cqLabel.Text = T("Iq (A)", "Q轴电流 Iq(A)");
        _readCurrentPosBtn.Content = T("Read Pos", "读取当前位置");
        _noParamsHint.Text = T("No target parameters required for Stop / Brake mode.", "停止 / 刹车模式无需输入目标数值。");
        _sendOnceBtn.Content = T("Send Once", "单次发送");
        _startPerBtn.Content = T("Start Periodic", "启动周期发送");
        _stopPerBtn.Content = T("Stop Periodic", "停止周期发送");
        _pollOnceBtn.Content = T("Poll Once", "单次查状态");
        _pollStartBtn.Content = T("Start Overview Poll", "开始总览轮询");
        _pollStopBtn.Content = T("Stop Overview Poll", "停止总览轮询");

        // Overview tab
        _overviewPollLabel.Text = T("Overview Poll (Hz)", "总览轮询(Hz)");
        _overviewStartBtn.Content = T("Start Poll", "开始轮询");
        _overviewStopBtn.Content = T("Stop Poll", "停止轮询");

        // System tab
        _sysSectionTitle.Text = T("System Operations", "系统操作");
        _rezeroBtn.Content = T("Re-Zero", "重设零点 (Re-Zero)");
        _sysSaveBtn.Content = T("Save to Flash", "保存到 Flash");
        _sysResetBtn.Content = T("Soft Reset", "软重启 (Reset)");
        _newIdLabel.Text = T("New Motor ID (1..126)", "新电机ID(1..126)");
        _changeIdBtn.Content = T("Change ID", "修改 ID");
        _timedReturnLabel.Text = T("Timed Return (µs, 0=off)", "周期上报(µs, 0=关)");
        _timedReturnBtn.Content = T("Set Timed Return", "设置周期上报");
        _calSectionTitle.Text = T("Motor Calibration (ensure unloaded & safe power supply)", "电机校准（请先确保空载与安全供电）");
        _calFullBtn.Content = T("Full Calibration (R+L+Enc+Save)", "一键完整校准 (电阻+电感+编码器+保存)");
        _calEncBtn.Content = T("Calib Input Encoder", "输入端编码器校准");
        _calResBtn.Content = T("Measure Resistance", "测绕线电阻");
        _calIndBtn.Content = T("Measure Inductance", "测绕线电感");
        _calKvBtn.Content = T("Measure KV", "测电机 KV");
        _calCancelBtn.Content = T("Cancel Calib", "取消校准");
        _sysHintText.Text = T(
            "Note: Bootloader flashing is intentionally omitted for motor safety.",
            "提示：为保障电机硬件安全，本插件未开放 Bootloader 刷写。");

        // Console dock
        _consoleTitle.Text = T("Interactive Console", "交互命令行 (Console)");
        _consoleInputBox.PlaceholderText = T(
            "Enter command: help / 1>name conf / 1 help / A>tools stop",
            "输入命令，如 help / 1>name conf / 1 help / A>tools stop");
        _consoleExecBtn.Content = T("Execute", "执行");
        _consoleClearBtn.Content = T("Clear", "清空");

        // Combo choices
        _langChoices =
        [
            new(nameof(PluginLanguage.Auto), T("Auto", "自动")),
            new(nameof(PluginLanguage.Chinese), "中文"),
            new(nameof(PluginLanguage.English), "English")
        ];
        _langCombo.ItemsSource = _langChoices;

        _formatChoices =
        [
            new(nameof(HighTorqueFrameFormat.Auto), T("Auto", "自动")),
            new(nameof(HighTorqueFrameFormat.CanFd), "CAN FD"),
            new(nameof(HighTorqueFrameFormat.CanFdBrs), T("CAN FD + BRS", "CAN FD 加速")),
            new(nameof(HighTorqueFrameFormat.ClassicCan), T("Classic CAN", "经典 CAN"))
        ];
        _formatCombo.ItemsSource = _formatChoices;

        _dataTypeChoices =
        [
            new(nameof(HighTorqueDataType.TInt16), T("TINT16 (fixed)", "TINT16 (定点数)")),
            new(nameof(HighTorqueDataType.TFloat), T("TFLOAT (float)", "TFLOAT (浮点)")),
            new(nameof(HighTorqueDataType.TInt32), T("TINT32 (high-res)", "TINT32 (高精度)"))
        ];
        _dataTypeCombo.ItemsSource = _dataTypeChoices;

        _unitChoices =
        [
            new(nameof(HighTorqueUnit.Turns), T("Turns (rev)", "圈 (rev)")),
            new(nameof(HighTorqueUnit.Radians), T("Radians (rad)", "弧度 (rad)")),
            new(nameof(HighTorqueUnit.Degrees), T("Degrees (°)", "角度 (°)"))
        ];
        _unitCombo.ItemsSource = _unitChoices;

        _trendGroupChoices =
        [
            new(nameof(TrendGroup.Motion), T("Motion (Pos/Vel/Tqe)", "运动 (位置/速度/力矩)")),
            new(nameof(TrendGroup.Position), T("Position", "位置")),
            new(nameof(TrendGroup.Velocity), T("Velocity", "速度")),
            new(nameof(TrendGroup.Torque), T("Torque", "力矩")),
            new(nameof(TrendGroup.ThermalBus), T("Thermal & Vbus", "温度与母线电压")),
            new(nameof(TrendGroup.Current), T("DQ Current", "DQ 电流")),
            new(nameof(TrendGroup.TelemetryTree), T("Telemetry Tree (tel.*)", "状态树曲线 (tel.*)")),
            new(nameof(TrendGroup.All), T("All Signals", "全部信号"))
        ];
        _trendGroupCombo.ItemsSource = _trendGroupChoices;

        _pollHzChoices =
        [
            new("1", "1 Hz"),
            new("2", "2 Hz"),
            new("5", "5 Hz"),
            new("10", "10 Hz"),
            new("20", "20 Hz"),
            new("50", "50 Hz")
        ];
        _overviewPollHzCombo.ItemsSource = _pollHzChoices;

        _ctrlModeChoices =
        [
            new(nameof(MotorMode.PosVelTqeKpKd), T("MIT (Pos+Vel+Tqe+Kp+Kd)", "MIT 运控 (位置+速度+力矩+Kp+Kd)")),
            new(nameof(MotorMode.Pos), T("Position", "位置模式")),
            new(nameof(MotorMode.Vel), T("Velocity", "速度模式")),
            new(nameof(MotorMode.Tqe), T("Torque", "力矩模式")),
            new(nameof(MotorMode.PosVelTqe), T("Pos + Vel + MaxTqe", "位置+速度+最大力矩")),
            new(nameof(MotorMode.VelAcc), T("Vel + Acc", "速度+加速度")),
            new(nameof(MotorMode.PosVelAcc), T("Trapezoid (Pos+Vel+Acc)", "梯形位置 (位置+速度+加速度)")),
            new(nameof(MotorMode.Volt), T("DQ Voltage", "DQ 电压模式")),
            new(nameof(MotorMode.Cur), T("DQ Current", "DQ 电流模式")),
            new(nameof(MotorMode.Stop), T("Stop (Coast)", "停止 (自由停转)")),
            new(nameof(MotorMode.Brake), T("Brake (Damping)", "刹车 (阻尼制动)"))
        ];
        _ctrlModeCombo.ItemsSource = _ctrlModeChoices;

        _queryTypeChoices =
        [
            new(nameof(MotorQuery.FaultPosVelTqe), T("0x0E Fault+Pos+Vel+Tqe (Classic/FD)", "0x0E 错误+位置+速度+力矩 (经典/FD)")),
            new(nameof(MotorQuery.ModeFaultPosVelTqe), T("0x0B Mode+Fault+Pos+Vel+Tqe", "0x0B 模式+错误+位置+速度+力矩")),
            new(nameof(MotorQuery.ModeFaultTempPosVelTqe), T("0x0C +MOS Temp", "0x0C 含 MOS 温度")),
            new(nameof(MotorQuery.ModeFaultCdCq), T("0x0D Mode+Fault+Id+Iq", "0x0D 模式+错误+DQ 电流")),
            new(nameof(MotorQuery.VbusTmosTmotor), T("0x0F Vbus+Tmos+Tmot", "0x0F 电压+MOS/电机温度")),
            new(nameof(MotorQuery.ModeFaultTempPosVelTqeBr), T("0x10 +Temp+Brake", "0x10 含温度与抱闸"))
        ];
        _queryTypeCombo.ItemsSource = _queryTypeChoices;

        // Force tree context menus & badges to rebuild in new language
        _lastBuiltTelRoot = null;
        _lastBuiltConfRoot = null;
        _motorListBox.ContextMenu = BuildMotorListContextMenu();
    }

    private Control BuildLayout(IDesktopWorkspaceCharts charts)
    {
        var root = new DockPanel { LastChildFill = true, Margin = new Thickness(6) };

        var topStack = new StackPanel { Spacing = 4, Margin = new Thickness(0, 0, 0, 6) };
        topStack.Children.Add(BuildToolbar());
        _noticeBanner.Child = _noticeText;
        topStack.Children.Add(_noticeBanner);
        DockPanel.SetDock(topStack, Dock.Top);
        root.Children.Add(topStack);

        var footerBorder = new Border
        {
            Padding = new Thickness(8, 4),
            Margin = new Thickness(0, 6, 0, 0),
            BorderThickness = new Thickness(0, 1, 0, 0),
            BorderBrush = new SolidColorBrush(Color.FromArgb(60, 128, 128, 128)),
            Child = _footerStatusText
        };
        DockPanel.SetDock(footerBorder, Dock.Bottom);
        root.Children.Add(footerBorder);

        var mainGrid = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(340, GridUnitType.Pixel) { MinWidth = 270 },
                new ColumnDefinition(5, GridUnitType.Pixel),
                new ColumnDefinition(1, GridUnitType.Star) { MinWidth = 360 }
            }
        };

        var leftPane = BuildLeftPane();
        Grid.SetColumn(leftPane, 0);
        mainGrid.Children.Add(leftPane);

        var vSplitter = new GridSplitter
        {
            ResizeDirection = GridResizeDirection.Columns,
            Background = new SolidColorBrush(Color.FromArgb(40, 128, 128, 128))
        };
        Grid.SetColumn(vSplitter, 1);
        mainGrid.Children.Add(vSplitter);

        var rightPane = BuildRightPane(charts);
        Grid.SetColumn(rightPane, 2);
        mainGrid.Children.Add(rightPane);

        root.Children.Add(mainGrid);
        return root;
    }

    private Control BuildToolbar()
    {
        var wrap = new WrapPanel { Orientation = Orientation.Horizontal };
        void AddItem(Control c) { c.Margin = new Thickness(0, 0, 6, 4); wrap.Children.Add(c); }

        AddItem(MakeLabeled(_langLabel, _langCombo));
        AddItem(MakeLabeled(_endpointLabel, _endpointCombo));
        AddItem(_refreshPortsBtn);
        AddItem(_connectBtn);
        AddItem(_disconnectBtn);
        AddItem(MakeLabeled(_formatLabel, _formatCombo));
        AddItem(MakeLabeled(_dataTypeLabel, _dataTypeCombo));
        AddItem(MakeLabeled(_unitLabel, _unitCombo));
        AddItem(_scanBtn);
        AddItem(_addMotorIdBox);
        AddItem(_addMotorBtn);
        AddItem(_infoBtn);
        AddItem(_stopBtn);
        AddItem(_brakeBtn);
        AddItem(_estopBtn);

        return new Border
        {
            Padding = new Thickness(6, 6, 6, 2),
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(55, 128, 128, 128)),
            Child = wrap
        };
    }

    private Control BuildLeftPane()
    {
        var grid = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*")
        };

        var motorCardStack = new StackPanel { Spacing = 4 };
        motorCardStack.Children.Add(_motorListTitle);
        motorCardStack.Children.Add(_motorListBox);

        var motorBorder = new Border
        {
            Padding = new Thickness(6),
            Margin = new Thickness(0, 0, 0, 6),
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(55, 128, 128, 128)),
            Child = motorCardStack
        };
        Grid.SetRow(motorBorder, 0);
        grid.Children.Add(motorBorder);

        var treeTabs = new TabControl();
        _telTreeTabItem.Content = BuildTelemetryTreeTab();
        _confTreeTabItem.Content = BuildConfigTreeTab();
        treeTabs.Items.Add(_telTreeTabItem);
        treeTabs.Items.Add(_confTreeTabItem);
        Grid.SetRow(treeTabs, 1);
        grid.Children.Add(treeTabs);

        return grid;
    }

    private Control BuildTelemetryTreeTab()
    {
        var dock = new DockPanel { LastChildFill = true, Margin = new Thickness(2, 4, 2, 2) };

        var bar = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 2) };
        _telLoadBtn.Margin = new Thickness(0, 0, 4, 4);
        _telRefreshAllBtn.Margin = new Thickness(0, 0, 4, 4);
        _telAutoPollBtn.Margin = new Thickness(0, 0, 4, 4);
        _hexToggleBtn.Margin = new Thickness(0, 0, 4, 4);
        bar.Children.Add(_telLoadBtn);
        bar.Children.Add(_telRefreshAllBtn);
        bar.Children.Add(_telAutoPollBtn);
        bar.Children.Add(_hexToggleBtn);

        var topStack = new StackPanel { Spacing = 2, Margin = new Thickness(0, 0, 0, 4) };
        topStack.Children.Add(bar);
        topStack.Children.Add(_telTreeHint);
        DockPanel.SetDock(topStack, Dock.Top);
        dock.Children.Add(topStack);

        dock.Children.Add(new ScrollViewer { Content = _telTreeView });
        return dock;
    }

    private Control BuildConfigTreeTab()
    {
        var dock = new DockPanel { LastChildFill = true, Margin = new Thickness(2, 4, 2, 2) };

        var bar = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 2) };
        _confLoadBtn.Margin = new Thickness(0, 0, 4, 4);
        _confRefreshBtn.Margin = new Thickness(0, 0, 4, 4);
        _confSaveBtn.Margin = new Thickness(0, 0, 4, 4);
        _confExportBtn.Margin = new Thickness(0, 0, 4, 4);
        _confImportBtn.Margin = new Thickness(0, 0, 4, 4);
        _confSearchBox.Margin = new Thickness(0, 0, 4, 4);
        bar.Children.Add(_confLoadBtn);
        bar.Children.Add(_confRefreshBtn);
        bar.Children.Add(_confSaveBtn);
        bar.Children.Add(_confExportBtn);
        bar.Children.Add(_confImportBtn);
        bar.Children.Add(_confSearchBox);

        var topStack = new StackPanel { Spacing = 2, Margin = new Thickness(0, 0, 0, 4) };
        topStack.Children.Add(bar);
        topStack.Children.Add(_confTreeHint);
        DockPanel.SetDock(topStack, Dock.Top);
        dock.Children.Add(topStack);

        dock.Children.Add(new ScrollViewer { Content = _confTreeView });
        return dock;
    }

    private Control BuildRightPane(IDesktopWorkspaceCharts charts)
    {
        var grid = new Grid
        {
            RowDefinitions =
            {
                new RowDefinition(1, GridUnitType.Star) { MinHeight = 200 },
                new RowDefinition(5, GridUnitType.Pixel),
                new RowDefinition(185, GridUnitType.Pixel) { MinHeight = 110 }
            }
        };

        var tabs = new TabControl();
        _waveformTabItem.Content = BuildWaveformTab(charts);
        _controlTabItem.Content = BuildControlTab();
        _overviewTabItem.Content = BuildOverviewTab();
        _systemTabItem.Content = BuildSystemTab();
        tabs.Items.Add(_waveformTabItem);
        tabs.Items.Add(_controlTabItem);
        tabs.Items.Add(_overviewTabItem);
        tabs.Items.Add(_systemTabItem);
        Grid.SetRow(tabs, 0);
        grid.Children.Add(tabs);

        var hSplitter = new GridSplitter
        {
            ResizeDirection = GridResizeDirection.Rows,
            Background = new SolidColorBrush(Color.FromArgb(40, 128, 128, 128))
        };
        Grid.SetRow(hSplitter, 1);
        grid.Children.Add(hSplitter);

        var consolePane = BuildConsolePane();
        Grid.SetRow(consolePane, 2);
        grid.Children.Add(consolePane);

        return grid;
    }

    private Control BuildWaveformTab(IDesktopWorkspaceCharts charts)
    {
        var dock = new DockPanel { LastChildFill = true, Margin = new Thickness(4) };

        var topStack = new StackPanel { Spacing = 4, Margin = new Thickness(0, 0, 0, 4) };
        var bar = new WrapPanel { Orientation = Orientation.Horizontal };
        void AddItem(Control c) { c.Margin = new Thickness(0, 0, 6, 4); bar.Children.Add(c); }

        AddItem(MakeLabeled(_trendGroupLabel, _trendGroupCombo));
        AddItem(MakeLabeled(_trendWindowLabel, _trendWindowBox));
        AddItem(_trendApplyBtn);
        AddItem(_trendPauseBtn);
        AddItem(_trendClearBtn);

        topStack.Children.Add(bar);
        topStack.Children.Add(_seriesCheckPanel);
        DockPanel.SetDock(topStack, Dock.Top);
        dock.Children.Add(topStack);

        Control chartControl;
        try
        {
            chartControl = (Control)charts.CreateTimeChart(_ext.ReadHostTimeChart, showSignalList: false);
        }
        catch (Exception ex)
        {
            chartControl = new TextBlock
            {
                Text = $"Failed to mount host time chart / 无法挂载宿主时域图: {ex.Message}",
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            };
        }

        dock.Children.Add(new Border
        {
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(50, 128, 128, 128)),
            CornerRadius = new CornerRadius(4),
            Child = chartControl
        });
        return dock;
    }

    private Control BuildControlTab()
    {
        var scroll = new ScrollViewer { Margin = new Thickness(4) };
        var stack = new StackPanel { Spacing = 8 };

        var modeBar = new WrapPanel { Orientation = Orientation.Horizontal };
        void AddModeItem(Control c) { c.Margin = new Thickness(0, 0, 8, 4); modeBar.Children.Add(c); }
        AddModeItem(MakeLabeled(_ctrlModeLabel, _ctrlModeCombo));
        AddModeItem(MakeLabeled(_queryTypeLabel, _queryTypeCombo));
        AddModeItem(MakeLabeled(_periodicMsLabel, _periodicMsBox));
        stack.Children.Add(modeBar);

        var paramsWrap = new WrapPanel { Orientation = Orientation.Horizontal };
        StackPanel AddParam(TextBlock label, TextBox box, Control? extra = null)
        {
            var p = MakeLabeled(label, box);
            if (extra is not null) p.Children.Add(extra);
            p.Margin = new Thickness(0, 0, 8, 6);
            paramsWrap.Children.Add(p);
            return p;
        }
        _posField = AddParam(_posLabel, _posBox, _readCurrentPosBtn);
        _velField = AddParam(_velLabel, _velBox);
        _tqeField = AddParam(_tqeLabel, _tqeBox);
        _accField = AddParam(_accLabel, _accBox);
        _kpField = AddParam(_kpLabel, _kpBox);
        _kdField = AddParam(_kdLabel, _kdBox);
        _vdField = AddParam(_vdLabel, _vdBox);
        _vqField = AddParam(_vqLabel, _vqBox);
        _cdField = AddParam(_cdLabel, _cdBox);
        _cqField = AddParam(_cqLabel, _cqBox);
        paramsWrap.Children.Add(_noParamsHint);
        stack.Children.Add(paramsWrap);

        var actionBar = new WrapPanel { Orientation = Orientation.Horizontal };
        void AddAct(Control c) { c.Margin = new Thickness(0, 0, 6, 4); actionBar.Children.Add(c); }
        AddAct(_sendOnceBtn);
        AddAct(_startPerBtn);
        AddAct(_stopPerBtn);
        AddAct(_pollOnceBtn);
        AddAct(_pollStartBtn);
        AddAct(_pollStopBtn);
        stack.Children.Add(actionBar);

        var kpiCard = new Border
        {
            Padding = new Thickness(10, 8),
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(55, 128, 128, 128)),
            Child = _kpiSummaryText
        };
        stack.Children.Add(kpiCard);

        scroll.Content = stack;
        return scroll;
    }

    private Control BuildOverviewTab()
    {
        var dock = new DockPanel { LastChildFill = true, Margin = new Thickness(4) };

        var bar = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        bar.Children.Add(MakeLabeled(_overviewPollLabel, _overviewPollHzCombo));
        _overviewStartBtn.Margin = new Thickness(6, 0, 4, 0);
        _overviewStopBtn.Margin = new Thickness(0, 0, 4, 0);
        bar.Children.Add(_overviewStartBtn);
        bar.Children.Add(_overviewStopBtn);
        DockPanel.SetDock(bar, Dock.Top);
        dock.Children.Add(bar);

        var headerGrid = CreateOverviewRowGrid(isHeader: true, out var headerCells);
        Array.Copy(headerCells, _overviewHeaderCells, 9);
        DockPanel.SetDock(headerGrid, Dock.Top);
        dock.Children.Add(headerGrid);

        dock.Children.Add(new ScrollViewer { Content = _overviewRowsPanel });
        return dock;
    }

    private Control BuildSystemTab()
    {
        var scroll = new ScrollViewer { Margin = new Thickness(4) };
        var stack = new StackPanel { Spacing = 10 };

        var sysWrap = new WrapPanel { Orientation = Orientation.Horizontal };
        void AddSys(Control c) { c.Margin = new Thickness(0, 0, 6, 4); sysWrap.Children.Add(c); }
        AddSys(_rezeroBtn);
        AddSys(_sysSaveBtn);
        AddSys(_sysResetBtn);
        stack.Children.Add(_sysSectionTitle);
        stack.Children.Add(sysWrap);

        var idWrap = new WrapPanel { Orientation = Orientation.Horizontal };
        void AddIdItem(Control c) { c.Margin = new Thickness(0, 0, 8, 4); idWrap.Children.Add(c); }
        AddIdItem(MakeLabeled(_newIdLabel, _newIdBox));
        AddIdItem(_changeIdBtn);
        AddIdItem(MakeLabeled(_timedReturnLabel, _timedReturnBox));
        AddIdItem(_timedReturnBtn);
        stack.Children.Add(idWrap);

        var calWrap = new WrapPanel { Orientation = Orientation.Horizontal };
        void AddCal(Button b) { b.Margin = new Thickness(0, 0, 6, 4); calWrap.Children.Add(b); }
        AddCal(_calFullBtn);
        AddCal(_calEncBtn);
        AddCal(_calResBtn);
        AddCal(_calIndBtn);
        AddCal(_calKvBtn);
        AddCal(_calCancelBtn);
        stack.Children.Add(_calSectionTitle);
        stack.Children.Add(calWrap);

        var calStatusStack = new StackPanel { Spacing = 4 };
        calStatusStack.Children.Add(_calStatusText);
        calStatusStack.Children.Add(_calProgressBar);
        _calStatusBorder.Child = calStatusStack;
        stack.Children.Add(_calStatusBorder);

        stack.Children.Add(_sysHintText);

        scroll.Content = stack;
        return scroll;
    }

    private Control BuildConsolePane()
    {
        var dock = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 4, 0, 0) };

        var inputBar = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 4, 0, 0) };
        var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(6, 0, 0, 0) };
        btns.Children.Add(_consoleExecBtn);
        btns.Children.Add(_consoleHelpBtn);
        btns.Children.Add(_consoleClearBtn);
        DockPanel.SetDock(btns, Dock.Right);
        inputBar.Children.Add(btns);
        inputBar.Children.Add(_consoleInputBox);

        DockPanel.SetDock(inputBar, Dock.Bottom);
        dock.Children.Add(inputBar);

        DockPanel.SetDock(_consoleTitle, Dock.Top);
        dock.Children.Add(_consoleTitle);

        dock.Children.Add(new Border
        {
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(55, 128, 128, 128)),
            CornerRadius = new CornerRadius(4),
            Child = _consoleListBox
        });
        return dock;
    }

    private void WireEvents()
    {
        _refreshPortsBtn.Click += (_, _) => RunAction("refresh_ports");
        _connectBtn.Click += (_, _) => RunAction("connect_port");
        _disconnectBtn.Click += (_, _) => RunAction("disconnect_port");
        _scanBtn.Click += (_, _) => RunAction("scan_motors");
        _addMotorBtn.Click += (_, _) => RunAction("add_motor", new() { ["add_motor_id"] = _addMotorIdBox.Text ?? "1" });
        _infoBtn.Click += (_, _) => RunAction("query_info");
        _stopBtn.Click += (_, _) => RunAction("motor_stop");
        _brakeBtn.Click += (_, _) => RunAction("motor_brake");
        _estopBtn.Click += (_, _) => RunAction("estop_all");

        _telLoadBtn.Click += (_, _) => RunAction("tel_load");
        _telRefreshAllBtn.Click += (_, _) => RunAction("tel_refresh");
        _telAutoPollBtn.Click += (_, _) => RunAction("tel_toggle_coordinator");
        _hexToggleBtn.Click += (_, _) => RunAction("toggle_hex");
        _confLoadBtn.Click += (_, _) => RunAction("conf_load");
        _confRefreshBtn.Click += (_, _) => RunAction("conf_refresh");
        _confSaveBtn.Click += (_, _) => RunAction("sys_config_write");
        _confExportBtn.Click += async (_, _) => await ExportConfigJsonAsync();
        _confImportBtn.Click += async (_, _) => await ImportConfigJsonAsync();

        _trendApplyBtn.Click += (_, _) => RunAction("trend_apply_window", new() { ["trend_window"] = _trendWindowBox.Text ?? "10" });
        _trendPauseBtn.Click += (_, _) => RunAction("trend_toggle_pause");
        _trendClearBtn.Click += (_, _) => RunAction("trend_clear");

        _readCurrentPosBtn.Click += (_, _) => RunAction("read_current_pos");
        _sendOnceBtn.Click += (_, _) => RunAction("send_once", CollectControlFields());
        _startPerBtn.Click += (_, _) => RunAction("start_periodic", CollectControlFields());
        _stopPerBtn.Click += (_, _) => RunAction("stop_periodic");
        _pollOnceBtn.Click += (_, _) => RunAction("poll_once");
        _pollStartBtn.Click += (_, _) => RunAction("start_poll");
        _pollStopBtn.Click += (_, _) => RunAction("stop_poll");

        _overviewStartBtn.Click += (_, _) => RunAction("start_poll", new() { ["poll_hz"] = (_overviewPollHzCombo.SelectedItem as ChoiceItem)?.Value ?? "20" });
        _overviewStopBtn.Click += (_, _) => RunAction("stop_poll");

        _rezeroBtn.Click += (_, _) => RunAction("sys_pos_reset");
        _sysSaveBtn.Click += (_, _) => RunAction("sys_config_write");
        _sysResetBtn.Click += (_, _) => RunAction("sys_reset");
        _changeIdBtn.Click += (_, _) => RunAction("sys_id_set", new() { ["new_motor_id"] = _newIdBox.Text ?? "2" });
        _timedReturnBtn.Click += (_, _) => RunAction("sys_timed_return", new() { ["timed_return_us"] = _timedReturnBox.Text ?? "0" });
        _calFullBtn.Click += (_, _) => RunAction("cal_full");
        _calEncBtn.Click += (_, _) => RunAction("cal_enc_in");
        _calResBtn.Click += (_, _) => RunAction("cal_res");
        _calIndBtn.Click += (_, _) => RunAction("cal_ind");
        _calKvBtn.Click += (_, _) => RunAction("cal_kv");
        _calCancelBtn.Click += (_, _) => RunAction("cal_cancel");

        _consoleExecBtn.Click += (_, _) => ExecuteConsoleInput();
        _consoleHelpBtn.Click += (_, _) => RunAction("console_help");
        _consoleClearBtn.Click += (_, _) => RunAction("console_clear");

        _langCombo.SelectionChanged += (_, _) =>
        {
            if (_suppressUiEvents || _langCombo.SelectedItem is not ChoiceItem item) return;
            RunAction("set_language", new() { ["language"] = item.Value });
        };

        _endpointCombo.SelectionChanged += (_, _) =>
        {
            if (_suppressUiEvents) return;
            var idx = _endpointCombo.SelectedIndex;
            if (idx >= 0 && idx < _cachedEndpoints.Count)
                RunAction("set_channel", new() { ["channel"] = _cachedEndpoints[idx].Key });
        };

        _formatCombo.SelectionChanged += (_, _) =>
        {
            if (_suppressUiEvents || _formatCombo.SelectedItem is not ChoiceItem item) return;
            RunAction("set_format", new() { ["format"] = item.Value });
        };

        _dataTypeCombo.SelectionChanged += (_, _) =>
        {
            if (_suppressUiEvents || _dataTypeCombo.SelectedItem is not ChoiceItem item) return;
            RunAction("set_data_type", new() { ["data_type"] = item.Value });
        };

        _unitCombo.SelectionChanged += (_, _) =>
        {
            if (_suppressUiEvents || _unitCombo.SelectedItem is not ChoiceItem item) return;
            RunAction("set_unit", new() { ["unit"] = item.Value });
        };

        _trendGroupCombo.SelectionChanged += (_, _) =>
        {
            if (_suppressUiEvents || _trendGroupCombo.SelectedItem is not ChoiceItem item) return;
            RunAction("set_trend_group", new() { ["trend_group"] = item.Value });
        };

        _ctrlModeCombo.SelectionChanged += (_, _) =>
        {
            if (_suppressUiEvents || _ctrlModeCombo.SelectedItem is not ChoiceItem item) return;
            RunAction("set_ctrl_mode", new() { ["ctrl_mode"] = item.Value });
        };

        _queryTypeCombo.SelectionChanged += (_, _) =>
        {
            if (_suppressUiEvents || _queryTypeCombo.SelectedItem is not ChoiceItem item) return;
            RunAction("set_query_type", new() { ["query_type"] = item.Value });
        };

        _overviewPollHzCombo.SelectionChanged += (_, _) =>
        {
            if (_suppressUiEvents || _overviewPollHzCombo.SelectedItem is not ChoiceItem item) return;
            RunAction("set_poll_hz", new() { ["poll_hz"] = item.Value });
        };

        _motorListBox.SelectionChanged += (_, _) =>
        {
            if (_suppressUiEvents) return;
            var idx = _motorListBox.SelectedIndex;
            if (idx >= 0 && idx < _cachedMotors.Count)
            {
                RunAction("select_motor", new() { ["motor_list"] = _cachedMotors[idx].MotorId.ToString(CultureInfo.InvariantCulture) });
            }
        };

        _confSearchBox.TextChanged += (_, _) =>
        {
            var next = _confSearchBox.Text?.Trim() ?? string.Empty;
            if (!string.Equals(next, _confSearchFilter, StringComparison.Ordinal))
            {
                _confSearchFilter = next;
                _lastBuiltConfRoot = null;
                RefreshFromExtension(force: true);
            }
        };

        _consoleInputBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                ExecuteConsoleInput();
            }
        };
    }

    private void ExecuteConsoleInput()
    {
        var cmd = _consoleInputBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(cmd)) return;
        _consoleInputBox.Text = string.Empty;
        RunAction("console_exec", new() { ["console_cmd"] = cmd });
    }

    private Dictionary<string, string> CollectControlFields() => new()
    {
        ["pos"] = _posBox.Text ?? "0",
        ["vel"] = _velBox.Text ?? "0",
        ["tqe"] = _tqeBox.Text ?? "0",
        ["acc"] = _accBox.Text ?? "1",
        ["kp"] = _kpBox.Text ?? "0",
        ["kd"] = _kdBox.Text ?? "0",
        ["vd"] = _vdBox.Text ?? "0",
        ["vq"] = _vqBox.Text ?? "0",
        ["cd"] = _cdBox.Text ?? "0",
        ["cq"] = _cqBox.Text ?? "0",
        ["periodic_ms"] = _periodicMsBox.Text ?? "20"
    };

    private void RunAction(string actionId, Dictionary<string, string>? fields = null)
    {
        if (_detached) return;
        var payload = fields ?? new Dictionary<string, string>();
        _ = Task.Run(async () =>
        {
            try
            {
                await _ext.ExecuteActionAsync(actionId, payload, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Errors are already logged and surfaced via PanelNotice by HighTorqueMotorExtension
            }
            finally
            {
                if (!_detached)
                    Dispatcher.UIThread.Post(() => RefreshFromExtension(force: true));
            }
        });
    }

    private void RefreshFromExtension(bool force = false)
    {
        if (_detached) return;
        var rev = _ext.Revision;
        var snap = _ext.BuildUiSnapshot();
        var isZh = PluginText.IsChinese(snap.Language);
        var langChanged = _lastIsZh != isZh;
        var revisionChanged = force || langChanged || rev != _lastAppliedRevision;
        _lastAppliedRevision = rev;

        _suppressUiEvents = true;
        try
        {
            if (langChanged)
                ApplyLanguage(isZh);

            if (revisionChanged)
            {
                SyncToolbar(snap);
                SyncUnitLabels(snap);
                SyncMotorList(snap);
                SyncNotice(snap);
                SyncConsole(snap);
                SyncSeriesCheckboxes(snap);
                SyncCalibration(snap);
            }

            var selectedMotor = snap.Motors.FirstOrDefault(m => m.MotorId == snap.SelectedMotorId);
            SyncKpiSummary(snap, selectedMotor);
            SyncOverviewTable(snap);
            SyncTelemetryTree(snap, selectedMotor);
            SyncConfigTree(snap, selectedMotor);
            SyncFooter(snap);
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void SyncToolbar(UiSnapshot s)
    {
        SelectChoice(_langCombo, _langChoices, s.Language.ToString());

        _cachedEndpoints = s.Endpoints.ToList();
        _endpointCombo.ItemsSource = _cachedEndpoints.Select(e => PluginText.Resolve(e.Label, s.Language)).ToList();
        var epIdx = _cachedEndpoints.FindIndex(e => string.Equals(e.Key, s.SelectedChannelKey, StringComparison.Ordinal));
        _endpointCombo.SelectedIndex = epIdx >= 0 ? epIdx : (_cachedEndpoints.Count > 0 ? 0 : -1);

        _connectBtn.IsEnabled = s.IsSerialSelected && !s.IsSerialConnected;
        _disconnectBtn.IsEnabled = s.IsSerialConnected;

        SelectChoice(_formatCombo, _formatChoices, s.Format.ToString());
        SelectChoice(_dataTypeCombo, _dataTypeChoices, s.DataType.ToString());
        SelectChoice(_unitCombo, _unitChoices, s.Unit.ToString());
        SelectChoice(_trendGroupCombo, _trendGroupChoices, s.TrendGroup.ToString());
        SelectChoice(_ctrlModeCombo, _ctrlModeChoices, s.ControlMode.ToString());
        SelectChoice(_queryTypeCombo, _queryTypeChoices, s.QueryType.ToString());
        SelectChoice(_overviewPollHzCombo, _pollHzChoices, s.PollHzText);
        UpdateControlFieldVisibility(s.ControlMode);

        if (!string.Equals(s.PosText, _lastSyncedPosText, StringComparison.Ordinal))
        {
            _lastSyncedPosText = s.PosText;
            if (!_posBox.IsFocused)
                _posBox.Text = s.PosText;
        }

        _telAutoPollBtn.Content = s.TelCoordinatorEnabled
            ? L("Auto Poll: ON", "按需轮询: 开")
            : L("Auto Poll: PAUSED", "按需轮询: 暂停");
        _hexToggleBtn.Content = s.HexDisplay
            ? L("Hex: ON", "Hex: 开")
            : L("Hex: OFF", "Hex: 关");
        _trendPauseBtn.Content = s.TrendsPaused
            ? L("Resume", "恢复")
            : L("Pause", "暂停");
        _pollStartBtn.IsEnabled = !s.IsPolling;
        _pollStopBtn.IsEnabled = s.IsPolling;
        _overviewStartBtn.IsEnabled = !s.IsPolling;
        _overviewStopBtn.IsEnabled = s.IsPolling;
    }

    private void SyncUnitLabels(UiSnapshot s)
    {
        var posU = HighTorqueConverter.PositionUnitLabel(s.Unit);
        var velU = HighTorqueConverter.VelocityUnitLabel(s.Unit);
        var accU = HighTorqueConverter.AccUnitLabel(s.Unit);

        _posLabel.Text = CurrentIsZh ? $"位置 ({posU})" : $"Pos ({posU})";
        _velLabel.Text = CurrentIsZh ? $"速度 ({velU})" : $"Vel ({velU})";
        _accLabel.Text = CurrentIsZh ? $"加速度 ({accU})" : $"Acc ({accU})";
        _kpLabel.Text = $"Kp (Nm/{posU})";
        _kdLabel.Text = $"Kd (Nm·s/{posU})";

        string[] headers = CurrentIsZh
            ? ["电机", "状态", "模式", "故障", $"位置({posU})", $"速度({velU})", "力矩(Nm)", "MOS(°C)", "Vbus(V)"]
            : ["Motor", "State", "Mode", "Fault", $"Pos({posU})", $"Vel({velU})", "Tqe(Nm)", "MOS(°C)", "Vbus(V)"];
        for (var i = 0; i < headers.Length; i++)
            _overviewHeaderCells[i].Text = headers[i];
    }

    private void SyncMotorList(UiSnapshot s)
    {
        _cachedMotors = s.Motors.ToList();
        _motorListBox.ItemsSource = _cachedMotors.Select(m =>
        {
            var st = m.Online ? L("ONLINE", "在线") : L("OFFLINE", "离线");
            var err = m.FaultCode is > 0 ? $" | ERR:{m.FaultCode}" : string.Empty;
            var alias = string.IsNullOrWhiteSpace(m.Alias) ? string.Empty : $" ({m.Alias})";
            return $"#{m.MotorId}{alias}  {m.Model ?? "?"}  FW:{m.FwVersion ?? "?"}  [{st}{err}]";
        }).ToList();
        var idx = _cachedMotors.FindIndex(m => m.MotorId == s.SelectedMotorId);
        _motorListBox.SelectedIndex = idx;
    }

    private void SyncNotice(UiSnapshot s)
    {
        if (s.Notice is null)
        {
            _noticeBanner.IsVisible = false;
            return;
        }
        _noticeBanner.IsVisible = true;
        _noticeText.Text = PluginText.Resolve(s.Notice.Summary, s.Language);
        _noticeBanner.Background = s.Notice.IsError
            ? new SolidColorBrush(Color.FromArgb(45, 220, 50, 50))
            : new SolidColorBrush(Color.FromArgb(35, 46, 160, 67));
    }

    private void UpdateControlFieldVisibility(MotorMode mode)
    {
        var showPos = mode is MotorMode.Pos or MotorMode.PosVelTqe or MotorMode.PosVelAcc or MotorMode.PosVelTqeKpKd;
        var showVel = mode is MotorMode.Vel or MotorMode.VelAcc or MotorMode.PosVelTqe or MotorMode.PosVelAcc or MotorMode.PosVelTqeKpKd;
        var showTqe = mode is MotorMode.Tqe or MotorMode.PosVelTqe or MotorMode.PosVelTqeKpKd;
        var showAcc = mode is MotorMode.VelAcc or MotorMode.PosVelAcc;
        var showKpKd = mode is MotorMode.PosVelTqeKpKd;
        var showVolt = mode is MotorMode.Volt;
        var showCur = mode is MotorMode.Cur;

        _posField.IsVisible = showPos;
        _velField.IsVisible = showVel;
        _tqeField.IsVisible = showTqe;
        _accField.IsVisible = showAcc;
        _kpField.IsVisible = showKpKd;
        _kdField.IsVisible = showKpKd;
        _vdField.IsVisible = showVolt;
        _vqField.IsVisible = showVolt;
        _cdField.IsVisible = showCur;
        _cqField.IsVisible = showCur;
        _noParamsHint.IsVisible = !(showPos || showVel || showTqe || showAcc || showKpKd || showVolt || showCur);
    }

    private void SyncCalibration(UiSnapshot s)
    {
        var cal = s.Calibration ?? CalibrationStateSnapshot.Idle;
        var busy = cal.IsRunning;
        _calFullBtn.IsEnabled = !busy;
        _calEncBtn.IsEnabled = !busy;
        _calResBtn.IsEnabled = !busy;
        _calIndBtn.IsEnabled = !busy;
        _calKvBtn.IsEnabled = !busy;
        _calCancelBtn.IsEnabled = busy;

        if (cal.Phase == CalibrationPhase.Idle)
        {
            _calStatusBorder.IsVisible = false;
            return;
        }

        _calStatusBorder.IsVisible = true;
        _calProgressBar.Value = Math.Clamp((double)cal.Progress, 0, 100);
        _calStatusText.Text = PluginText.Resolve(cal.Message, s.Language);

        var (bg, border) = cal.Phase switch
        {
            CalibrationPhase.Completed => (Color.FromArgb(30, 46, 160, 67), Color.FromArgb(140, 46, 160, 67)),
            CalibrationPhase.Faulted or CalibrationPhase.TimedOut => (Color.FromArgb(35, 220, 50, 50), Color.FromArgb(150, 220, 50, 50)),
            CalibrationPhase.Cancelled => (Color.FromArgb(30, 210, 140, 30), Color.FromArgb(140, 210, 140, 30)),
            _ => (Color.FromArgb(30, 46, 155, 255), Color.FromArgb(140, 46, 155, 255))
        };
        _calStatusBorder.Background = new SolidColorBrush(bg);
        _calStatusBorder.BorderBrush = new SolidColorBrush(border);
    }

    private ContextMenu BuildMotorListContextMenu()
    {
        var menu = new ContextMenu();
        void AddItem(string en, string zh, string actionId)
        {
            var mi = new MenuItem { Header = L(en, zh) };
            mi.Click += (_, _) =>
            {
                var idx = _motorListBox.SelectedIndex;
                if (idx < 0 || idx >= _cachedMotors.Count) return;
                var mid = _cachedMotors[idx].MotorId.ToString(CultureInfo.InvariantCulture);
                RunAction(actionId, new() { ["motor_id"] = mid });
            };
            menu.Items.Add(mi);
        }

        AddItem("Query Info", "查询电机信息", "query_info");
        AddItem("Stop Motor", "停止电机 (Stop)", "motor_stop");
        AddItem("Brake Motor", "刹车制动 (Brake)", "motor_brake");
        menu.Items.Add(new Separator());
        AddItem("Re-Zero Position", "重设零点 (Re-Zero)", "sys_pos_reset");
        AddItem("Save Config to Flash", "保存配置到 Flash", "sys_config_write");
        AddItem("Soft Reset", "软重启 (Reset)", "sys_reset");
        AddItem("Full Calibration (R+L+Enc+Save)", "一键完整校准", "cal_full");
        menu.Items.Add(new Separator());
        AddItem("Remove from List", "从列表移除", "remove_motor");
        return menu;
    }

    private async Task ExportConfigJsonAsync()
    {
        var sp = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (sp is null) return;
        var snap = _ext.BuildUiSnapshot();
        var file = await sp.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = L("Export Motor Config JSON", "导出电机参数 JSON"),
            SuggestedFileName = $"motor_{snap.SelectedMotorId}_config.json",
            DefaultExtension = "json",
            FileTypeChoices = [new FilePickerFileType("JSON") { Patterns = ["*.json"] }]
        });
        var localPath = file?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(localPath))
            RunAction("conf_export_json", new() { ["path"] = localPath });
    }

    private async Task ImportConfigJsonAsync()
    {
        var sp = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (sp is null) return;
        var files = await sp.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L("Import & Write Motor Config JSON", "导入并回写电机参数 JSON"),
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("JSON") { Patterns = ["*.json"] }]
        });
        var localPath = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(localPath))
            RunAction("conf_import_json", new() { ["path"] = localPath });
    }

    private void SyncKpiSummary(UiSnapshot s, MotorStateSnapshot? m)
    {
        var posU = HighTorqueConverter.PositionUnitLabel(s.Unit);
        var velU = HighTorqueConverter.VelocityUnitLabel(s.Unit);
        var pos = m?.PositionTurns is { } p ? HighTorqueConverter.FromTurns(p, s.Unit).ToString("F4", CultureInfo.InvariantCulture) : "-";
        var vel = m?.VelocityRps is { } v ? HighTorqueConverter.FromTurns(v, s.Unit).ToString("F4", CultureInfo.InvariantCulture) : "-";
        var tqe = m?.TorqueNm?.ToString("F3", CultureInfo.InvariantCulture) ?? "-";
        var tmos = m?.TempMosC?.ToString("F1", CultureInfo.InvariantCulture) ?? "-";
        var tmot = m?.TempMotorC?.ToString("F1", CultureInfo.InvariantCulture) ?? "-";
        var vbus = m?.VbusV?.ToString("F2", CultureInfo.InvariantCulture) ?? "-";
        var id = m?.CurrentD?.ToString("F2", CultureInfo.InvariantCulture) ?? "-";
        var iq = m?.CurrentQ?.ToString("F2", CultureInfo.InvariantCulture) ?? "-";
        var mode = m?.Mode is { } md ? PluginText.Resolve(MotorErrorInfo.DescribeMode(md), s.Language) : "-";
        var fault = m?.FaultCode is { } fc ? PluginText.Resolve(MotorErrorInfo.Describe(fc), s.Language) : "-";

        _kpiSummaryText.Text = CurrentIsZh
            ? $"电机 #{s.SelectedMotorId} ({m?.Model ?? "-"}) | FW {m?.FwVersion ?? "-"} | HW {m?.HwVersion ?? "-"} | MECH {m?.MechVersion ?? "-"}\n" +
              $"模式: {mode}   故障: {fault}   接收帧: {m?.RxFrameCount ?? 0}\n" +
              $"位置: {pos} {posU}   速度: {vel} {velU}   力矩: {tqe} Nm\n" +
              $"MOS/电机温度: {tmos} / {tmot} °C   母线电压: {vbus} V   Id/Iq: {id} / {iq} A"
            : $"Motor #{s.SelectedMotorId} ({m?.Model ?? "-"}) | FW {m?.FwVersion ?? "-"} | HW {m?.HwVersion ?? "-"} | MECH {m?.MechVersion ?? "-"}\n" +
              $"Mode: {mode}   Fault: {fault}   Rx Frames: {m?.RxFrameCount ?? 0}\n" +
              $"Pos: {pos} {posU}   Vel: {vel} {velU}   Torque: {tqe} Nm\n" +
              $"MOS/Motor Temp: {tmos} / {tmot} °C   Vbus: {vbus} V   Id/Iq: {id} / {iq} A";
    }

    private void SyncOverviewTable(UiSnapshot s)
    {
        var key = string.Join(",", s.Motors.Select(m => m.MotorId));
        if (!string.Equals(key, _lastOverviewMotorKey, StringComparison.Ordinal))
        {
            _lastOverviewMotorKey = key;
            _overviewRowsPanel.Children.Clear();
            _overviewRowBindings.Clear();
            foreach (var m in s.Motors)
            {
                var rowGrid = CreateOverviewRowGrid(isHeader: false, out var cells);
                _overviewRowBindings[m.MotorId] = new OverviewRowBinding(rowGrid, cells);
                _overviewRowsPanel.Children.Add(rowGrid);
            }
        }

        foreach (var m in s.Motors)
        {
            if (!_overviewRowBindings.TryGetValue(m.MotorId, out var binding)) continue;
            var pos = m.PositionTurns is { } p ? HighTorqueConverter.FromTurns(p, s.Unit).ToString("F4", CultureInfo.InvariantCulture) : "-";
            var vel = m.VelocityRps is { } v ? HighTorqueConverter.FromTurns(v, s.Unit).ToString("F4", CultureInfo.InvariantCulture) : "-";
            var tqe = m.TorqueNm?.ToString("F3", CultureInfo.InvariantCulture) ?? "-";
            var tmos = m.TempMosC?.ToString("F1", CultureInfo.InvariantCulture) ?? "-";
            var vbus = m.VbusV?.ToString("F1", CultureInfo.InvariantCulture) ?? "-";
            var mode = m.Mode is { } md ? PluginText.Resolve(MotorErrorInfo.DescribeMode(md), s.Language) : "-";
            var fault = m.FaultCode is { } fc ? PluginText.Resolve(MotorErrorInfo.Describe(fc), s.Language) : "-";

            string[] vals = [$"#{m.MotorId}", m.Online ? L("ONLINE", "在线") : L("OFFLINE", "离线"), mode, fault, pos, vel, tqe, tmos, vbus];
            for (var i = 0; i < vals.Length; i++)
            {
                if (!string.Equals(binding.Cells[i].Text, vals[i], StringComparison.Ordinal))
                    binding.Cells[i].Text = vals[i];
            }
        }
    }

    private void SyncSeriesCheckboxes(UiSnapshot s)
    {
        var bus = _ext.Bus;
        if (bus is null) return;
        var series = bus.Trends.ListSeries(s.Unit)
            .Where(x => x.Id.StartsWith($"m{s.SelectedMotorId}.", StringComparison.Ordinal))
            .ToList();

        var sig = string.Join("|", series.Select(x => $"{x.Id}:{x.Unit}:{_ext.IsSeriesVisible(x.Id)}"));
        if (string.Equals(sig, _lastSeriesSignature, StringComparison.Ordinal))
            return;
        _lastSeriesSignature = sig;

        _seriesCheckPanel.Children.Clear();
        foreach (var item in series)
        {
            var cb = new CheckBox
            {
                Content = string.IsNullOrEmpty(item.Unit) ? item.Name : $"{item.Name} ({item.Unit})",
                IsChecked = _ext.IsSeriesVisible(item.Id),
                Margin = new Thickness(0, 0, 10, 2),
                FontSize = 11
            };
            var seriesId = item.Id;
            cb.IsCheckedChanged += (_, _) => _ext.SetSeriesVisible(seriesId, cb.IsChecked == true);
            _seriesCheckPanel.Children.Add(cb);
        }
    }

    private void SyncTelemetryTree(UiSnapshot s, MotorStateSnapshot? m)
    {
        var root = m?.TelemetryTree;
        var needsRebuild = _lastBuiltTelMotorId != s.SelectedMotorId || !ReferenceEquals(_lastBuiltTelRoot, root);
        var scheduleMap = s.TelSchedules.ToDictionary(x => x.TopNodeName, StringComparer.Ordinal);

        if (needsRebuild)
        {
            _lastBuiltTelMotorId = s.SelectedMotorId;
            _lastBuiltTelRoot = root;
            _telLeafBindings.Clear();
            _telGroupBindings.Clear();
            _telTreeView.Items.Clear();

            if (root is not null)
            {
                foreach (var top in root.Children)
                {
                    scheduleMap.TryGetValue(top.Name, out var sched);
                    var item = BuildTelTopItem(s.SelectedMotorId, top, sched, s.HexDisplay, s.PlottedTelPathsForSelected);
                    _telTreeView.Items.Add(item);
                }
            }
        }
        else
        {
            foreach (var (fullPath, binding) in _telLeafBindings)
            {
                var text = binding.Node.FormatValue(s.HexDisplay);
                if (!string.Equals(binding.ValueText.Text, text, StringComparison.Ordinal))
                    binding.ValueText.Text = text;

                var plotted = s.PlottedTelPathsForSelected.Contains(fullPath);
                binding.PlotBadge.IsVisible = plotted;
            }

            foreach (var (topName, grp) in _telGroupBindings)
            {
                scheduleMap.TryGetValue(topName, out var sched);
                var badge = FormatTelScheduleBadge(sched);
                if (!string.Equals(grp.StatusText.Text, badge, StringComparison.Ordinal))
                    grp.StatusText.Text = badge;
            }
        }

        _telTreeHint.Text = root is null
            ? L(
                "Not loaded. Click 'Load Tree', then expand any group to start on-demand polling.",
                "尚未加载状态树。点击「加载状态树」后，展开任意分组即自动按需轮询。")
            : (CurrentIsZh
                ? $"共 {root.Children.Count} 个顶层分组 | 活跃轮询: {s.ActiveTelNodeCount}（右键分组调频率，右键叶子加波形）"
                : $"{root.Children.Count} top group(s) | Active polling: {s.ActiveTelNodeCount} (right-click group for Hz, leaf to plot)");
    }

    private TreeViewItem BuildTelTopItem(
        byte motorId,
        MotorTreeNode top,
        TelemetryNodeScheduleSnapshot? sched,
        bool hex,
        IReadOnlySet<string> plottedPaths)
    {
        var statusText = new TextBlock
        {
            Text = FormatTelScheduleBadge(sched),
            FontSize = 11,
            Opacity = 0.75,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        var headerPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        headerPanel.Children.Add(new TextBlock { Text = top.Name, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        headerPanel.Children.Add(statusText);

        var item = new TreeViewItem
        {
            Header = headerPanel,
            IsExpanded = sched?.IsExpanded ?? false,
            ContextMenu = BuildTelGroupContextMenu(motorId, top.Name)
        };

        var topName = top.Name;
        item.PropertyChanged += (_, e) =>
        {
            if (e.Property == TreeViewItem.IsExpandedProperty && !_suppressUiEvents && !_detached)
            {
                var expanded = e.GetNewValue<bool>();
                _ext.SetTelemetryNodeExpanded(motorId, topName, expanded);
                if (expanded)
                {
                    _ = Task.Run(async () =>
                    {
                        try { await _ext.RefreshTelemetryNodeAsync(motorId, topName, CancellationToken.None).ConfigureAwait(false); }
                        catch { }
                    });
                }
            }
        };

        _telGroupBindings[top.Name] = (item, statusText);
        foreach (var child in top.Children)
            item.Items.Add(BuildTelChildItem(motorId, child, hex, plottedPaths));
        return item;
    }

    private TreeViewItem BuildTelChildItem(byte motorId, MotorTreeNode node, bool hex, IReadOnlySet<string> plottedPaths)
    {
        if (node.IsStruct)
        {
            var sub = new TreeViewItem
            {
                Header = new TextBlock { Text = $"{node.Name} ({node.Children.Count})", FontWeight = FontWeight.Medium },
                IsExpanded = true
            };
            foreach (var c in node.Children)
                sub.Items.Add(BuildTelChildItem(motorId, c, hex, plottedPaths));
            return sub;
        }

        var valText = new TextBlock
        {
            Text = node.FormatValue(hex),
            FontFamily = new FontFamily("Consolas, monospace"),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        var plotBadge = new TextBlock
        {
            Text = L("[PLOT]", "[波形]"),
            FontSize = 10,
            Foreground = new SolidColorBrush(Color.Parse("#2E9BFF")),
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = plottedPaths.Contains(node.FullPath)
        };

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        row.Children.Add(new TextBlock { Text = node.Name, VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(new TextBlock { Text = MotorTreeNode.TypeName(node.VarType), FontSize = 10, Opacity = 0.55, VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(valText);
        row.Children.Add(plotBadge);

        _telLeafBindings[node.FullPath] = (node, valText, plotBadge);
        return new TreeViewItem
        {
            Header = row,
            ContextMenu = BuildTelLeafContextMenu(motorId, node.FullPath)
        };
    }

    private ContextMenu BuildTelGroupContextMenu(byte motorId, string topName)
    {
        var menu = new ContextMenu();
        var refreshNow = new MenuItem { Header = L("Refresh Group Now", "立即刷新此分组") };
        refreshNow.Click += (_, _) => _ = Task.Run(async () =>
        {
            try { await _ext.RefreshTelemetryNodeAsync(motorId, topName, CancellationToken.None).ConfigureAwait(false); }
            catch { }
        });
        menu.Items.Add(refreshNow);

        var freqParent = new MenuItem { Header = L("Set Update Rate", "设置更新频率") };
        foreach (var hz in TelemetryTreeCoordinator.FrequencyOptions)
        {
            var localHz = hz;
            var mi = new MenuItem { Header = $"{localHz:0} Hz" };
            mi.Click += (_, _) => _ext.SetTelemetryNodeFrequency(motorId, topName, localHz);
            freqParent.Items.Add(mi);
        }
        menu.Items.Add(freqParent);

        var resume = new MenuItem { Header = L("Resume Polling (Clear Pause)", "恢复轮询（清除错误暂停）") };
        resume.Click += (_, _) => _ext.Bus?.TelemetryCoordinator.ResumeNode(motorId, topName);
        menu.Items.Add(resume);
        return menu;
    }

    private ContextMenu BuildTelLeafContextMenu(byte motorId, string fullPath)
    {
        var menu = new ContextMenu();
        var plotToggle = new MenuItem { Header = L("Toggle Waveform Plot", "加入 / 移出实时波形") };
        plotToggle.Click += (_, _) =>
        {
            _ext.ToggleTelemetryPlotPath(motorId, fullPath);
            RefreshFromExtension(force: true);
        };
        menu.Items.Add(plotToggle);
        return menu;
    }

    private void SyncConfigTree(UiSnapshot s, MotorStateSnapshot? m)
    {
        var root = m?.ConfigTree;
        var needsRebuild = _lastBuiltConfMotorId != s.SelectedMotorId
            || !ReferenceEquals(_lastBuiltConfRoot, root)
            || _lastHexDisplay != s.HexDisplay;

        if (needsRebuild)
        {
            _lastBuiltConfMotorId = s.SelectedMotorId;
            _lastBuiltConfRoot = root;
            _lastHexDisplay = s.HexDisplay;
            _confLeafBindings.Clear();
            _confTreeView.Items.Clear();

            if (root is not null)
            {
                foreach (var top in root.Children)
                {
                    var item = BuildConfItem(s.SelectedMotorId, top, s.HexDisplay, _confSearchFilter);
                    if (item is not null)
                        _confTreeView.Items.Add(item);
                }
            }
        }
        else
        {
            foreach (var (_, binding) in _confLeafBindings)
            {
                var text = binding.Node.FormatValue(s.HexDisplay);
                if (!string.Equals(binding.ValueText.Text, text, StringComparison.Ordinal))
                    binding.ValueText.Text = text;
            }
        }
    }

    private TreeViewItem? BuildConfItem(byte motorId, MotorTreeNode node, bool hex, string filter)
    {
        if (node.IsStruct)
        {
            var children = new List<TreeViewItem>();
            foreach (var c in node.Children)
            {
                var built = BuildConfItem(motorId, c, hex, filter);
                if (built is not null)
                    children.Add(built);
            }
            if (!string.IsNullOrEmpty(filter) && children.Count == 0)
                return null;

            var sub = new TreeViewItem
            {
                Header = new TextBlock { Text = $"{node.Name} ({node.Children.Count})", FontWeight = FontWeight.SemiBold },
                IsExpanded = !string.IsNullOrEmpty(filter)
            };
            foreach (var c in children) sub.Items.Add(c);
            return sub;
        }

        if (!string.IsNullOrEmpty(filter)
            && !node.FullPath.Contains(filter, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var valText = new TextBlock
        {
            Text = node.FormatValue(hex),
            FontFamily = new FontFamily("Consolas, monospace"),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        row.Children.Add(new TextBlock { Text = node.Name, VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(new TextBlock { Text = MotorTreeNode.TypeName(node.VarType), FontSize = 10, Opacity = 0.55, VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(valText);

        var item = new TreeViewItem { Header = row };
        _confLeafBindings[node.FullPath] = (node, valText);

        if (!node.IsArray)
        {
            row.DoubleTapped += (_, e) =>
            {
                e.Handled = true;
                BeginInlineEdit(motorId, node, row, valText);
            };
            var menu = new ContextMenu();
            var editMi = new MenuItem { Header = L("Edit Parameter", "编辑此参数") };
            editMi.Click += (_, _) => BeginInlineEdit(motorId, node, row, valText);
            menu.Items.Add(editMi);
            item.ContextMenu = menu;
        }

        return item;
    }

    private void BeginInlineEdit(byte motorId, MotorTreeNode node, StackPanel row, TextBlock valText)
    {
        if (!valText.IsVisible) return;
        valText.IsVisible = false;

        if (node.VarType == MotorTreeType.Bool)
        {
            var combo = new ComboBox
            {
                ItemsSource = new[] { "true", "false" },
                SelectedItem = node.Value is true ? "true" : "false",
                MinWidth = 76,
                Margin = new Thickness(8, 0, 0, 0)
            };
            void Close() { row.Children.Remove(combo); valText.IsVisible = true; }
            combo.SelectionChanged += (_, _) =>
            {
                var val = combo.SelectedItem?.ToString() ?? "false";
                Close();
                CommitConfigEdit(motorId, node, val);
            };
            combo.LostFocus += (_, _) => Close();
            row.Children.Add(combo);
            combo.Focus();
            return;
        }

        var box = new TextBox
        {
            Text = node.FormatValue(false),
            MinWidth = 100,
            FontFamily = new FontFamily("Consolas, monospace"),
            Margin = new Thickness(8, 0, 0, 0)
        };
        var finished = false;
        void Finish(bool commit)
        {
            if (finished) return;
            finished = true;
            var val = box.Text?.Trim() ?? string.Empty;
            row.Children.Remove(box);
            valText.IsVisible = true;
            if (commit && !string.IsNullOrEmpty(val))
                CommitConfigEdit(motorId, node, val);
        }

        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; Finish(true); }
            else if (e.Key == Key.Escape) { e.Handled = true; Finish(false); }
        };
        box.LostFocus += (_, _) => Finish(false);
        row.Children.Add(box);
        box.Focus();
        box.SelectAll();
    }

    private void CommitConfigEdit(byte motorId, MotorTreeNode node, string newValue)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await _ext.WriteConfigNodeDirectAsync(motorId, node.FullPath, newValue, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Surfaced via extension notice/log
            }
            finally
            {
                if (!_detached)
                    Dispatcher.UIThread.Post(() => RefreshFromExtension(force: true));
            }
        });
    }

    private void SyncConsole(UiSnapshot s)
    {
        if (s.ConsoleLog.Count == _lastConsoleCount) return;
        _lastConsoleCount = s.ConsoleLog.Count;
        _consoleListBox.ItemsSource = s.ConsoleLog
            .Select(e => $"[{e.Timestamp}] {e.Target}> {e.Command}  =>  {e.Result}")
            .ToList();
        if (_consoleListBox.ItemCount > 0)
            _consoleListBox.SelectedIndex = _consoleListBox.ItemCount - 1;
    }

    private void SyncFooter(UiSnapshot s)
    {
        if (CurrentIsZh)
        {
            var state = s.IsPeriodicActive
                ? "周期发送中"
                : (s.IsPolling || s.ActiveTelNodeCount > 0 ? $"轮询中 (状态树分组: {s.ActiveTelNodeCount})" : "空闲");
            _footerStatusText.Text =
                $"通道: {s.ActiveChannelLabel}   |   发/收/丢: {s.TxCount} / {s.RxCount} / {s.DroppedCount}   |   状态: {state}   |   HighTorque Debug v{PluginVersion} (原生工作区)";
        }
        else
        {
            var state = s.IsPeriodicActive
                ? "Periodic TX"
                : (s.IsPolling || s.ActiveTelNodeCount > 0 ? $"Polling (Tel groups: {s.ActiveTelNodeCount})" : "Idle");
            _footerStatusText.Text =
                $"Channel: {s.ActiveChannelLabel}   |   TX/RX/Drop: {s.TxCount} / {s.RxCount} / {s.DroppedCount}   |   State: {state}   |   HighTorque Debug v{PluginVersion} (Native Workspace)";
        }
    }

    private string FormatTelScheduleBadge(TelemetryNodeScheduleSnapshot? sched)
    {
        if (sched is null) return L("[Idle]", "[空闲]");
        if (sched.IsAutoPaused)
            return CurrentIsZh ? $"[已暂停: {sched.LastError ?? "超时"}]" : $"[Paused: {sched.LastError ?? "timeout"}]";
        if (sched.IsExpanded || sched.HasPlottedLeaves)
            return CurrentIsZh ? $"[轮询 {sched.FrequencyHz:0.#} Hz]" : $"[Poll {sched.FrequencyHz:0.#} Hz]";
        return CurrentIsZh ? $"[折叠 {sched.FrequencyHz:0.#} Hz]" : $"[Collapsed {sched.FrequencyHz:0.#} Hz]";
    }

    private static void SelectChoice(ComboBox combo, List<ChoiceItem> choices, string value)
    {
        var idx = choices.FindIndex(c => string.Equals(c.Value, value, StringComparison.Ordinal));
        combo.SelectedIndex = idx >= 0 ? idx : (choices.Count > 0 ? 0 : -1);
    }

    private static StackPanel MakeLabeled(TextBlock label, Control control)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(label);
        sp.Children.Add(control);
        return sp;
    }

    private static Grid CreateOverviewRowGrid(bool isHeader, out TextBlock[] cells)
    {
        var g = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("60,64,95,*,86,86,78,72,72"),
            Margin = new Thickness(0, 1)
        };
        cells = new TextBlock[9];
        for (var i = 0; i < 9; i++)
        {
            var tb = new TextBlock
            {
                FontWeight = isHeader ? FontWeight.SemiBold : FontWeight.Normal,
                FontFamily = isHeader ? FontFamily.Default : new FontFamily("Consolas, monospace"),
                FontSize = 12,
                Padding = new Thickness(4, 2)
            };
            Grid.SetColumn(tb, i);
            g.Children.Add(tb);
            cells[i] = tb;
        }
        return g;
    }
}
