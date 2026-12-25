using System.Globalization;
using DmCanStudio.Contracts;
using HighTorqueMotorPlugin.Protocol;
using HighTorqueMotorPlugin.Services;

namespace HighTorqueMotorPlugin;

public sealed record ConsoleLogEntry(string Timestamp, string Target, string Command, string Result, bool IsError);

public sealed record WatchlistEntry(string Key, byte MotorId, string Signal);

public sealed record UiSnapshot(
    long Revision,
    PluginLanguage Language,
    string SelectedChannelKey,
    HighTorqueFrameFormat Format,
    HighTorqueDataType DataType,
    HighTorqueUnit Unit,
    byte SelectedMotorId,
    string AddMotorIdText,
    string MotorAliasText,
    MotorMode ControlMode,
    MotorQuery QueryType,
    string PosText,
    string VelText,
    string TqeText,
    string AccText,
    string VdText,
    string VqText,
    string CdText,
    string CqText,
    string KpText,
    string KdText,
    string PeriodicMsText,
    string NewIdText,
    string TimedReturnUsText,
    string ConfPathText,
    string ConfValueText,
    string SelectedConfPath,
    string ConfGroupFilter,
    string SelectedTelRowId,
    string SelectedTelTopNode,
    string TelNodeHzText,
    bool HexDisplay,
    string PollHzText,
    string ConsoleCmdText,
    TrendGroup TrendGroup,
    string TrendWindowText,
    bool TrendsPaused,
    IReadOnlyList<MotorStateSnapshot> Motors,
    IReadOnlyList<TransportEndpoint> Endpoints,
    bool IsSerialSelected,
    bool IsSerialConnected,
    IReadOnlyList<ConsoleLogEntry> ConsoleLog,
    IReadOnlyList<WatchlistEntry> Watchlist,
    IReadOnlyList<TelemetryNodeScheduleSnapshot> TelSchedules,
    IReadOnlySet<string> PlottedTelPathsForSelected,
    bool TelCoordinatorEnabled,
    int ActiveTelNodeCount,
    OfflineDecodePage? OfflinePage,
    string OfflinePageText,
    long TxCount,
    long RxCount,
    long DroppedCount,
    bool IsPolling,
    bool IsPeriodicActive,
    string ActiveChannelLabel,
    PanelChart Chart,
    PanelNotice? Notice,
    CalibrationStateSnapshot? Calibration = null);

public static class PanelBuilder
{
    public static PanelContent Build(UiSnapshot s)
    {
        var inputCtx = $"m{s.SelectedMotorId}:{s.Format}:{s.DataType}:{s.Unit}";
        var selectedMotor = s.Motors.FirstOrDefault(m => m.MotorId == s.SelectedMotorId);

        var header = BuildHeader(s);
        var navigation = BuildNavigation(s);
        var content = BuildControlRegion(s, selectedMotor);
        var editor = BuildConfigSystemRegion(s, selectedMotor);
        var preview = BuildTelemetryTreeRegion(s, selectedMotor);
        var monitor = BuildMonitorRegion(s);
        var auxiliary = BuildConsoleRegion(s);
        var trends = BuildTrendsRegion(s);
        var watchlist = BuildWatchlistRegion(s);
        var offline = BuildOfflineRegion(s);
        var footer = BuildFooter(s);

        return new PanelContent(
            s.Revision,
            header,
            navigation,
            content,
            footer,
            Notice: s.Notice,
            Editor: editor,
            Preview: preview,
            InputContext: inputCtx,
            Auxiliary: auxiliary)
        {
            Monitor = monitor,
            Watchlist = watchlist,
            Trends = trends,
            Offline = offline
        };
    }

    private static PanelRegion BuildHeader(UiSnapshot s)
    {
        var chOptions = s.Endpoints
            .Select(e => new PanelOption(e.Key, e.Label))
            .ToList();

        if (chOptions.Count == 0)
        {
            chOptions.Add(new PanelOption("", new("No channels or COM ports found", "未发现宿主通道或串口")));
        }

        var fields = new List<PanelField>
        {
            new("language", new("Language", "语言"), s.Language.ToString(), PanelFieldKind.Choice,
            [
                new(nameof(PluginLanguage.Auto), new("Auto", "自动")),
                new(nameof(PluginLanguage.Chinese), new("中文", "中文")),
                new(nameof(PluginLanguage.English), new("English", "English"))
            ], ChangeAction: "set_language"),
            new("channel", new("Channel / Port", "通道 / 串口"), s.SelectedChannelKey, PanelFieldKind.Choice, chOptions, ChangeAction: "set_channel"),
            new("format", new("Format", "帧格式"), s.Format.ToString(), PanelFieldKind.Choice,
            [
                new(nameof(HighTorqueFrameFormat.Auto), new("Auto", "自动")),
                new(nameof(HighTorqueFrameFormat.CanFd), new("CAN FD", "CAN FD")),
                new(nameof(HighTorqueFrameFormat.CanFdBrs), new("CAN FD + BRS", "CAN FD 加速")),
                new(nameof(HighTorqueFrameFormat.ClassicCan), new("Classic CAN", "经典 CAN"))
            ], ChangeAction: "set_format"),
            new("data_type", new("Encoding", "编码"), s.DataType.ToString(), PanelFieldKind.Choice,
            [
                new(nameof(HighTorqueDataType.TInt16), new("TINT16", "TINT16")),
                new(nameof(HighTorqueDataType.TFloat), new("TFLOAT", "TFLOAT")),
                new(nameof(HighTorqueDataType.TInt32), new("TINT32", "TINT32"))
            ], ChangeAction: "set_data_type"),
            new("unit", new("Unit", "单位"), s.Unit.ToString(), PanelFieldKind.Choice,
            [
                new(nameof(HighTorqueUnit.Turns), new("Turns", "圈")),
                new(nameof(HighTorqueUnit.Radians), new("Radians", "弧度")),
                new(nameof(HighTorqueUnit.Degrees), new("Degrees", "角度"))
            ], ChangeAction: "set_unit"),
            new("add_motor_id", new("ID", "ID"), s.AddMotorIdText, PanelFieldKind.Text)
        };

        var actions = new List<PanelAction>
        {
            new("refresh_ports", new("Refresh Ports", "刷新端口")),
            new("connect_port", new("Connect COM", "连接串口"), Enabled: s.IsSerialSelected && !s.IsSerialConnected),
            new("disconnect_port", new("Disconnect", "断开串口"), Enabled: s.IsSerialConnected),
            new("scan_motors", new("Scan Motors", "扫描电机")),
            new("add_motor", new("Add ID", "添加 ID")),
            new("query_info", new("Query Info", "查询信息")),
            new("motor_stop", new("Stop", "停止")),
            new("motor_brake", new("Brake", "刹车")),
            new("estop_all", new("E-STOP ALL", "全部急停"))
        };

        return new PanelRegion(
            "ht_header",
            new("HighTorque Motor Workbench", "高擎电机调试工作台"),
            new("Supports DmCanStudio host channels AND direct UsbFdcan (COM) / CommFdcan adapters", "支持 DmCanStudio 宿主通道与直连 UsbFdcan (COM) / CommFdcan 适配器"),
            fields,
            actions);
    }

    private static PanelRegion BuildNavigation(UiSnapshot s)
    {
        var items = s.Motors.Select(m =>
        {
            var status = m.Online ? "ONLINE" : "OFFLINE";
            var fault = m.FaultCode is > 0 ? $" | ERR {m.FaultCode}" : string.Empty;
            var label = string.IsNullOrWhiteSpace(m.Alias)
                ? $"Motor #{m.MotorId}"
                : $"Motor #{m.MotorId} ({m.Alias})";
            var sub = $"{m.Model ?? "?"} | FW {m.FwVersion ?? "?"} | {status}{fault}";
            return new PanelListItem(m.MotorId.ToString(CultureInfo.InvariantCulture), new(label, label), new(sub, sub));
        }).ToList();

        var list = new PanelList(
            "motor_list",
            items,
            s.SelectedMotorId.ToString(CultureInfo.InvariantCulture),
            "select_motor",
            new("No motors added. Click Scan Motors or Add ID.", "暂无电机。请点击「扫描电机」或「添加 ID」。"));

        var fields = new List<PanelField>
        {
            new("motor_alias", new("Alias", "别名"), s.MotorAliasText, PanelFieldKind.Text)
        };

        var actions = new List<PanelAction>
        {
            new("rename_motor", new("Save Alias", "保存别名")),
            new("remove_motor", new("Remove", "移除"))
        };

        return new PanelRegion("ht_nav", new("Motors", "电机列表"), null, fields, actions, List: list);
    }

    private static PanelRegion BuildControlRegion(UiSnapshot s, MotorStateSnapshot? m)
    {
        var posU = HighTorqueConverter.PositionUnitLabel(s.Unit);
        var velU = HighTorqueConverter.VelocityUnitLabel(s.Unit);
        var accU = HighTorqueConverter.AccUnitLabel(s.Unit);

        var fields = new List<PanelField>
        {
            new("ctrl_mode", new("Control Mode", "控制模式"), s.ControlMode.ToString(), PanelFieldKind.Choice,
            [
                new(nameof(MotorMode.PosVelTqeKpKd), new("MIT (Pos+Vel+Tqe+Kp+Kd)", "MIT 运控")),
                new(nameof(MotorMode.Pos), new("Position", "位置")),
                new(nameof(MotorMode.Vel), new("Velocity", "速度")),
                new(nameof(MotorMode.Tqe), new("Torque", "力矩")),
                new(nameof(MotorMode.PosVelTqe), new("Pos + Vel + MaxTqe", "位置+速度+力矩")),
                new(nameof(MotorMode.VelAcc), new("Vel + Acc", "速度+加速度")),
                new(nameof(MotorMode.PosVelAcc), new("Trapezoid (Pos+Vel+Acc)", "梯形位置")),
                new(nameof(MotorMode.Volt), new("DQ Voltage", "DQ 电压")),
                new(nameof(MotorMode.Cur), new("DQ Current", "DQ 电流")),
                new(nameof(MotorMode.Stop), new("Stop", "停止")),
                new(nameof(MotorMode.Brake), new("Brake", "刹车"))
            ], ChangeAction: "set_ctrl_mode"),
            new("query_type", new("Query Feedback", "反馈查询"), s.QueryType.ToString(), PanelFieldKind.Choice,
            [
                new(nameof(MotorQuery.FaultPosVelTqe), new("0x0E Fault+Pos+Vel+Tqe (Classic/FD)", "0x0E 错误+位置+速度+力矩")),
                new(nameof(MotorQuery.ModeFaultPosVelTqe), new("0x0B Mode+Fault+Pos+Vel+Tqe", "0x0B 模式+错误+位置+速度+力矩")),
                new(nameof(MotorQuery.ModeFaultTempPosVelTqe), new("0x0C +MOS Temp", "0x0C 含温度")),
                new(nameof(MotorQuery.ModeFaultCdCq), new("0x0D Mode+Fault+Id+Iq", "0x0D 模式+错误+DQ电流")),
                new(nameof(MotorQuery.VbusTmosTmotor), new("0x0F Vbus+Tmos+Tmot", "0x0F 电压+MOS温度+电机温度")),
                new(nameof(MotorQuery.ModeFaultTempPosVelTqeBr), new("0x10 +Temp+Brake", "0x10 含温度与抱闸"))
            ], ChangeAction: "set_query_type"),
            new("pos", new($"Position ({posU})", $"目标位置 ({posU})"), s.PosText),
            new("vel", new($"Velocity ({velU})", $"目标速度 ({velU})"), s.VelText),
            new("tqe", new("Torque (Nm)", "力矩 (Nm)"), s.TqeText),
            new("acc", new($"Accel ({accU})", $"加速度 ({accU})"), s.AccText),
            new("kp", new($"Kp (Nm/{posU})", $"Kp (Nm/{posU})"), s.KpText),
            new("kd", new($"Kd (Nm·s/{posU})", $"Kd (Nm·s/{posU})"), s.KdText),
            new("vd", new("Vd (V)", "D轴电压 (V)"), s.VdText),
            new("vq", new("Vq (V)", "Q轴电压 (V)"), s.VqText),
            new("cd", new("Id (A)", "D轴电流 (A)"), s.CdText),
            new("cq", new("Iq (A)", "Q轴电流 (A)"), s.CqText),
            new("periodic_ms", new("Periodic Interval (ms)", "周期发送间隔 (ms)"), s.PeriodicMsText)
        };

        var actions = new List<PanelAction>
        {
            new("send_once", new("Send Once", "单次发送")),
            new("read_current_pos", new("Read Current Pos", "读取当前位置")),
            new("start_periodic", new("Start Periodic", "启动周期")),
            new("stop_periodic", new("Stop Periodic", "停止周期")),
            new("poll_once", new("Poll State", "单次查询")),
            new("start_poll", new(s.IsPolling ? "Polling..." : "Start Polling", s.IsPolling ? "轮询中..." : "开始轮询"), Enabled: !s.IsPolling),
            new("stop_poll", new("Stop Polling", "停止轮询"), Enabled: s.IsPolling)
        };

        var details = new List<PanelDetail>
        {
            new(new("Motor / Model", "电机 / 型号"), new($"#{s.SelectedMotorId} / {m?.Model ?? "-"}", $"#{s.SelectedMotorId} / {m?.Model ?? "-"}")),
            new(new("Versions", "版本"), new($"FW {m?.FwVersion ?? "-"} | HW {m?.HwVersion ?? "-"} | MECH {m?.MechVersion ?? "-"}",
                $"固件 {m?.FwVersion ?? "-"} | 硬件 {m?.HwVersion ?? "-"} | 机械 {m?.MechVersion ?? "-"}")),
            new(new("Mode", "模式"), m?.Mode is { } mode ? MotorErrorInfo.DescribeMode(mode) : new("-", "-")),
            new(new("Fault", "故障"), m?.FaultCode is { } fc ? MotorErrorInfo.Describe(fc) : new("-", "-")),
            new(new($"Position ({posU})", $"位置 ({posU})"), FormatUnit(m?.PositionTurns, s.Unit, "F4")),
            new(new($"Velocity ({velU})", $"速度 ({velU})"), FormatUnit(m?.VelocityRps, s.Unit, "F4")),
            new(new("Torque (Nm)", "力矩 (Nm)"), FormatOpt(m?.TorqueNm, "F3")),
            new(new("MOS / Motor Temp (°C)", "MOS / 电机温度 (°C)"),
                new($"{FormatNum(m?.TempMosC, "F1")} / {FormatNum(m?.TempMotorC, "F1")}",
                    $"{FormatNum(m?.TempMosC, "F1")} / {FormatNum(m?.TempMotorC, "F1")}")),
            new(new("Vbus (V)", "母线电压 (V)"), FormatOpt(m?.VbusV, "F2")),
            new(new("Id / Iq (A)", "DQ 电流 (A)"),
                new($"{FormatNum(m?.CurrentD, "F2")} / {FormatNum(m?.CurrentQ, "F2")}",
                    $"{FormatNum(m?.CurrentD, "F2")} / {FormatNum(m?.CurrentQ, "F2")}")),
            new(new("Rx Frames", "接收帧数"), new($"{m?.RxFrameCount ?? 0}", $"{m?.RxFrameCount ?? 0}"))
        };

        return new PanelRegion("ht_control", new("Motor Control", "电机控制"), null, fields, actions, Details: details)
        {
            TabTitle = new("Control", "控制")
        };
    }

    private static PanelRegion BuildConfigSystemRegion(UiSnapshot s, MotorStateSnapshot? m)
    {
        var groupOptions = new List<PanelOption> { new("*", new("All Groups", "全部分组")) };
        if (m?.ConfigTree is not null)
        {
            foreach (var top in m.ConfigTree.Children)
                groupOptions.Add(new PanelOption(top.Name, new(top.FullPath, top.FullPath)));
        }

        var activeFilter = string.IsNullOrEmpty(s.ConfGroupFilter) ? "*" : s.ConfGroupFilter;
        if (groupOptions.All(o => o.Id != activeFilter))
            activeFilter = "*";

        var fields = new List<PanelField>
        {
            new("conf_group", new("Config Group", "配置分组"), activeFilter, PanelFieldKind.Choice, groupOptions, ChangeAction: "set_conf_group"),
            new("new_motor_id", new("New Motor ID (1..126)", "新电机 ID (1..126)"), s.NewIdText),
            new("timed_return_us", new("Timed Return (µs, 0=off)", "周期上报 (µs, 0=关)"), s.TimedReturnUsText),
            new("conf_path", new("Parameter Path", "参数路径"), s.ConfPathText),
            new("conf_value", new("Parameter Value", "参数值"), s.ConfValueText)
        };

        var actions = new List<PanelAction>
        {
            new("sys_pos_reset", new("Re-Zero", "重设零点")),
            new("sys_config_write", new("Save to Flash", "保存设置")),
            new("sys_reset", new("Soft Reset", "软重启")),
            new("sys_id_set", new("Change ID", "修改 ID")),
            new("sys_timed_return", new("Set Timed Return", "设置周期上报")),
            new("cal_full", new("Full Calibration (R+L+Enc+Save)", "一键完整校准(电阻+电感+编码器+保存)"), Enabled: s.Calibration?.IsRunning != true),
            new("cal_enc_in", new("Calib Enc In", "输入编码器校准"), Enabled: s.Calibration?.IsRunning != true),
            new("cal_res", new("Meas R", "测电阻"), Enabled: s.Calibration?.IsRunning != true),
            new("cal_ind", new("Meas L", "测电感"), Enabled: s.Calibration?.IsRunning != true),
            new("cal_kv", new("Meas KV", "测 KV"), Enabled: s.Calibration?.IsRunning != true),
            new("cal_cancel", new("Cancel Calib", "取消校准"), Enabled: s.Calibration?.IsRunning == true),
            new("conf_load", new("Load conf Tree", "加载配置树")),
            new("conf_refresh", new("Refresh conf", "刷新配置值")),
            new("conf_write_node", new("Write Parameter", "写入参数")),
            new("toggle_hex", new(s.HexDisplay ? "Hex: ON" : "Hex: OFF", s.HexDisplay ? "十六进制: 开" : "十六进制: 关")),
            new("conf_export_json", new("Export JSON", "导出 JSON"), FileExtension: ".json")
            {
                SaveFile = true,
                SuggestedFileName = $"motor_{s.SelectedMotorId}_config.json"
            },
            new("conf_import_json", new("Import & Write JSON", "导入并回写 JSON"), FileExtension: ".json")
        };

        var rows = new List<PanelRow>();
        if (m?.ConfigTree is not null)
        {
            IEnumerable<MotorTreeNode> topNodes = activeFilter == "*"
                ? m.ConfigTree.Children
                : m.ConfigTree.Children.Where(c => string.Equals(c.Name, activeFilter, StringComparison.Ordinal));

            foreach (var top in topNodes)
            {
                foreach (var leaf in top.EnumerateLeaves())
                {
                    rows.Add(new PanelRow(leaf.FullPath,
                    [
                        new(leaf.FullPath, leaf.FullPath),
                        new(MotorTreeNode.TypeName(leaf.VarType), MotorTreeNode.TypeName(leaf.VarType)),
                        new(leaf.FormatValue(s.HexDisplay), leaf.FormatValue(s.HexDisplay))
                    ]));
                }
            }
        }

        var table = new PanelTable(
            "conf_table",
            [
                new("path", new("Path", "路径"), 260, Stretch: true),
                new("type", new("Type", "类型"), 90),
                new("value", new("Value", "数值"), 160)
            ],
            rows,
            s.SelectedConfPath,
            "select_conf_node",
            new("Config tree not loaded. Click 'Load conf Tree' (requires CAN FD).", "尚未加载配置树。请点击「加载配置树」（需 CAN FD）。"));

        return new PanelRegion(
            "ht_config",
            new("Configuration, System & Calibration", "参数配置、系统与校准"),
            new("Bootloader flashing is intentionally omitted for motor safety.", "为保障电机安全，未包含 Bootloader 刷写功能。"),
            fields,
            actions,
            Table: table)
        {
            TabTitle = new("Config", "参数配置")
        };
    }

    private static PanelRegion BuildTelemetryTreeRegion(UiSnapshot s, MotorStateSnapshot? m)
    {
        var hzOptions = TelemetryTreeCoordinator.FrequencyOptions
            .Select(hz => new PanelOption(hz.ToString(CultureInfo.InvariantCulture), new($"{hz:0} Hz", $"{hz:0} Hz")))
            .ToList();

        var fields = new List<PanelField>
        {
            new("tel_node_hz", new("Node Rate", "节点频率"), s.TelNodeHzText, PanelFieldKind.Choice, hzOptions, ChangeAction: "tel_set_node_hz")
        };

        var hasTree = m?.TelemetryTree is { Children.Count: > 0 };
        var hasSelectedTop = !string.IsNullOrWhiteSpace(s.SelectedTelTopNode);
        var hasSelectedLeaf = s.SelectedTelRowId.StartsWith("leaf:", StringComparison.Ordinal);

        var actions = new List<PanelAction>
        {
            new("tel_load", new("Load tel Tree", "加载状态树")),
            new("tel_toggle_expand", new("Expand / Collapse", "展开 / 折叠"), Enabled: hasTree && hasSelectedTop),
            new("tel_refresh_node", new("Refresh Node", "单次刷新节点"), Enabled: hasTree && hasSelectedTop),
            new("tel_refresh", new("Refresh All", "全量刷新"), Enabled: hasTree),
            new("tel_toggle_plot", new("Toggle Plot", "加入/移出波形"), Enabled: hasTree && hasSelectedLeaf),
            new("tel_toggle_coordinator", new(s.TelCoordinatorEnabled ? "Auto Poll: ON" : "Auto Poll: PAUSED", s.TelCoordinatorEnabled ? "按需轮询: 开" : "按需轮询: 暂停")),
            new("toggle_hex", new(s.HexDisplay ? "Hex: ON" : "Hex: OFF", s.HexDisplay ? "十六进制: 开" : "十六进制: 关"))
        };

        var scheduleMap = s.TelSchedules.ToDictionary(x => x.TopNodeName, StringComparer.Ordinal);
        var rows = new List<PanelRow>();

        if (m?.TelemetryTree is not null)
        {
            foreach (var top in m.TelemetryTree.Children)
            {
                scheduleMap.TryGetValue(top.Name, out var sched);
                var isExpanded = sched?.IsExpanded ?? false;
                var hz = sched?.FrequencyHz ?? TelemetryTreeCoordinator.DefaultFrequencyHz;
                var icon = isExpanded ? "▼" : "▶";
                var schedEn = sched?.IsAutoPaused == true
                    ? $"PAUSED ({sched.LastError ?? "err"})"
                    : (isExpanded || sched?.HasPlottedLeaves == true ? $"POLL {hz:0.#} Hz" : $"IDLE ({hz:0.#} Hz)");
                var schedZh = sched?.IsAutoPaused == true
                    ? $"已暂停 ({sched.LastError ?? "超时"})"
                    : (isExpanded || sched?.HasPlottedLeaves == true ? $"轮询 {hz:0.#} Hz" : $"折叠空闲 ({hz:0.#} Hz)");

                var leafCount = top.EnumerateLeaves().Count();
                rows.Add(new PanelRow($"group:{top.Name}",
                [
                    new($"{icon} {top.FullPath}", $"{icon} {top.FullPath}"),
                    new($"struct ({leafCount})", $"结构体 ({leafCount})"),
                    new(isExpanded ? "Expanded" : "Collapsed", isExpanded ? "已展开" : "已折叠"),
                    new(schedEn, schedZh)
                ]));

                if (!isExpanded)
                    continue;

                foreach (var leaf in top.EnumerateLeaves())
                {
                    var plotted = s.PlottedTelPathsForSelected.Contains(leaf.FullPath);
                    var rel = leaf.FullPath.StartsWith(top.FullPath + ".", StringComparison.Ordinal)
                        ? leaf.FullPath[(top.FullPath.Length + 1)..]
                        : leaf.Name;
                    rows.Add(new PanelRow($"leaf:{leaf.FullPath}",
                    [
                        new($"    {rel}", $"    {rel}"),
                        new(MotorTreeNode.TypeName(leaf.VarType), MotorTreeNode.TypeName(leaf.VarType)),
                        new(leaf.FormatValue(s.HexDisplay), leaf.FormatValue(s.HexDisplay)),
                        new(plotted ? "[PLOTTED]" : "-", plotted ? "[已加波形]" : "-")
                    ]));
                }
            }
        }

        var table = new PanelTable(
            "tel_tree_table",
            [
                new("path", new("Node / Path", "节点 / 路径"), 240, Stretch: true),
                new("type", new("Type", "类型"), 100),
                new("value", new("Value", "数值"), 150),
                new("sched", new("Poll / Plot", "轮询 / 波形"), 140)
            ],
            rows,
            s.SelectedTelRowId,
            "select_tel_node",
            new("Telemetry tree not loaded. Click 'Load tel Tree', then expand a group to start on-demand polling.", "尚未加载状态树。点击「加载状态树」后，展开任意分组即自动按需轮询。"));

        var desc = new PanelText(
            $"On-demand telemetry tree (active groups: {s.ActiveTelNodeCount}). Expand a group to poll only that subtree.",
            $"按需状态树（当前活跃分组：{s.ActiveTelNodeCount}）。仅展开的分组或已加波形的节点会发起轮询。");

        return new PanelRegion("ht_tel_tree", new("Telemetry Tree (tel.*)", "状态树 (tel.*)"), desc, fields, actions, Table: table)
        {
            TabTitle = new("Tel Tree", "状态树")
        };
    }

    private static PanelRegion BuildMonitorRegion(UiSnapshot s)
    {
        var posU = HighTorqueConverter.PositionUnitLabel(s.Unit);
        var velU = HighTorqueConverter.VelocityUnitLabel(s.Unit);

        var fields = new List<PanelField>
        {
            new("poll_hz", new("Poll Rate", "轮询频率"), s.PollHzText, PanelFieldKind.Choice,
            [
                new("1", new("1 Hz", "1 Hz")),
                new("2", new("2 Hz", "2 Hz")),
                new("5", new("5 Hz", "5 Hz")),
                new("10", new("10 Hz", "10 Hz")),
                new("20", new("20 Hz", "20 Hz")),
                new("50", new("50 Hz", "50 Hz"))
            ], ChangeAction: "set_poll_hz")
        };

        var actions = new List<PanelAction>
        {
            new("start_poll", new(s.IsPolling ? "Polling..." : "Start Polling", s.IsPolling ? "轮询中..." : "开始轮询"), Enabled: !s.IsPolling),
            new("stop_poll", new("Stop Polling", "停止轮询"), Enabled: s.IsPolling),
            new("watch_pos", new("Pin Pos", "收藏位置")),
            new("watch_vel", new("Pin Vel", "收藏速度")),
            new("watch_tqe", new("Pin Torque", "收藏力矩")),
            new("watch_temp", new("Pin Temp", "收藏温度"))
        };

        var rows = new List<PanelRow>();
        foreach (var motor in s.Motors)
        {
            rows.Add(new PanelRow($"m{motor.MotorId}",
            [
                new($"#{motor.MotorId}", $"#{motor.MotorId}"),
                new(motor.Online ? "ONLINE" : "OFFLINE", motor.Online ? "在线" : "离线"),
                motor.Mode is { } md ? MotorErrorInfo.DescribeMode(md) : new("-", "-"),
                motor.FaultCode is { } fc ? MotorErrorInfo.Describe(fc) : new("-", "-"),
                FormatUnit(motor.PositionTurns, s.Unit, "F4"),
                FormatUnit(motor.VelocityRps, s.Unit, "F4"),
                FormatOpt(motor.TorqueNm, "F3"),
                new($"{FormatNum(motor.TempMosC, "F1")}°C", $"{FormatNum(motor.TempMosC, "F1")}°C"),
                new($"{FormatNum(motor.VbusV, "F1")}V", $"{FormatNum(motor.VbusV, "F1")}V")
            ]));
        }

        var table = new PanelTable(
            "monitor_table",
            [
                new("id", new("Motor", "电机"), 75),
                new("state", new("State", "状态"), 80),
                new("mode", new("Mode", "模式"), 115),
                new("fault", new("Fault", "故障"), 150, Stretch: true),
                new("pos", new($"Pos ({posU})", $"位置 ({posU})"), 95),
                new("vel", new($"Vel ({velU})", $"速度 ({velU})"), 95),
                new("tqe", new("Tqe (Nm)", "力矩 (Nm)"), 85),
                new("temp", new("MOS", "温度"), 75),
                new("vbus", new("Vbus", "电压"), 75)
            ],
            rows,
            string.Empty,
            string.Empty,
            new("No telemetry received yet.", "尚未收到遥测数据。"));

        return new PanelRegion("ht_monitor", new("Motor Overview", "电机总览"), null, fields, actions, Table: table)
        {
            TabTitle = new("Monitor", "监控")
        };
    }

    private static PanelRegion BuildConsoleRegion(UiSnapshot s)
    {
        var fields = new List<PanelField>
        {
            new("console_cmd", new("Command (supports id>cmd, id cmd, A>cmd, tools init|id|cali|save|zero|reset|stop)", "命令行（支持 id>cmd、id cmd、A>cmd、tools 子命令）"), s.ConsoleCmdText)
        };

        var actions = new List<PanelAction>
        {
            new("console_exec", new("Execute", "执行")),
            new("console_help", new("help", "help")),
            new("console_name_conf", new("name conf", "name conf")),
            new("console_name_tel", new("name tel", "name tel")),
            new("console_clear", new("Clear Log", "清空日志"))
        };

        var rows = s.ConsoleLog
            .Select((entry, i) => new PanelRow($"log_{i}",
            [
                new(entry.Timestamp, entry.Timestamp),
                new(entry.Target, entry.Target),
                new(entry.Command, entry.Command),
                new(entry.Result, entry.Result)
            ]))
            .ToList();

        var table = new PanelTable(
            "console_table",
            [
                new("time", new("Time", "时间"), 85),
                new("target", new("Target", "目标"), 70),
                new("cmd", new("Command", "指令"), 160),
                new("result", new("Response", "响应"), 300, Stretch: true)
            ],
            rows,
            string.Empty,
            string.Empty,
            new("Console ready. Example: 'help', '1>name conf', '1 help', 'A>tools stop'.", "命令行就绪。示例：help、1>name conf、1 help、A>tools stop。"));

        return new PanelRegion("ht_console", new("Interactive Console", "交互命令行"), null, fields, actions, Table: table)
        {
            TabTitle = new("Console", "命令行")
        };
    }

    private static PanelRegion BuildTrendsRegion(UiSnapshot s)
    {
        var fields = new List<PanelField>
        {
            new("trend_group", new("Signals", "波形信号"), s.TrendGroup.ToString(), PanelFieldKind.Choice,
            [
                new(nameof(TrendGroup.Motion), new("Motion (Pos/Vel/Tqe)", "运动 (位置/速度/力矩)")),
                new(nameof(TrendGroup.Position), new("Position", "位置")),
                new(nameof(TrendGroup.Velocity), new("Velocity", "速度")),
                new(nameof(TrendGroup.Torque), new("Torque", "力矩")),
                new(nameof(TrendGroup.ThermalBus), new("Thermal & Vbus", "温度与母线电压")),
                new(nameof(TrendGroup.Current), new("DQ Current", "DQ 电流")),
                new(nameof(TrendGroup.TelemetryTree), new("Telemetry Tree (tel.*)", "状态树曲线 (tel.*)")),
                new(nameof(TrendGroup.All), new("All Signals", "全部信号"))
            ], ChangeAction: "set_trend_group"),
            new("trend_window", new("Window (s)", "窗口 (s)"), s.TrendWindowText)
        };

        var actions = new List<PanelAction>
        {
            new("trend_apply_window", new("Apply Window", "应用窗口")),
            new("trend_toggle_pause", new(s.TrendsPaused ? "Resume" : "Pause", s.TrendsPaused ? "恢复" : "暂停")),
            new("trend_clear", new("Clear", "清空波形"))
        };

        return new PanelRegion("ht_trends", new("Realtime Waveform", "实时波形"), null, fields, actions)
        {
            TabTitle = new("Waveform", "波形"),
            Chart = s.Chart
        };
    }

    private static PanelRegion BuildWatchlistRegion(UiSnapshot s)
    {
        var rows = new List<PanelRow>();
        foreach (var item in s.Watchlist)
        {
            var m = s.Motors.FirstOrDefault(x => x.MotorId == item.MotorId);
            var valText = item.Signal switch
            {
                "pos" => FormatUnit(m?.PositionTurns, s.Unit, "F4"),
                "vel" => FormatUnit(m?.VelocityRps, s.Unit, "F4"),
                "tqe" => FormatOpt(m?.TorqueNm, "F3"),
                "temp" => FormatOpt(m?.TempMosC, "F1"),
                "vbus" => FormatOpt(m?.VbusV, "F2"),
                _ => new("-", "-")
            };

            rows.Add(new PanelRow(item.Key,
            [
                new($"Motor #{item.MotorId}", $"电机 #{item.MotorId}"),
                new(item.Signal, item.Signal),
                valText
            ]));
        }

        var actions = new List<PanelAction>
        {
            new("watch_clear", new("Clear Watchlist", "清空收藏"))
        };

        var table = new PanelTable(
            "watchlist_table",
            [
                new("motor", new("Motor", "电机"), 100),
                new("signal", new("Signal", "信号"), 140),
                new("value", new("Value", "当前值"), 180, Stretch: true)
            ],
            rows,
            string.Empty,
            string.Empty,
            new("Pin signals from Motor Overview to watch across motors.", "可在「监控」页收藏多个电机的关键信号。"));

        return new PanelRegion("ht_watchlist", new("Watchlist", "信号收藏"), null, Actions: actions, Table: table)
        {
            TabTitle = new("Watchlist", "收藏")
        };
    }

    private static PanelRegion BuildOfflineRegion(UiSnapshot s)
    {
        var fields = new List<PanelField>
        {
            new("offline_page", new("Page", "页码"), s.OfflinePageText)
        };

        var actions = new List<PanelAction>
        {
            new("offline_open", new("Open recording.json", "打开录制文件"), FileExtension: ".json"),
            new("offline_prev", new("Prev", "上一页"), Enabled: s.OfflinePage is { Page: > 1 }),
            new("offline_next", new("Next", "下一页"), Enabled: s.OfflinePage is not null)
        };

        var rows = s.OfflinePage?.Rows
            .Select(r => new PanelRow($"off_{r.Sequence}",
            [
                new(r.Sequence.ToString(CultureInfo.InvariantCulture), r.Sequence.ToString(CultureInfo.InvariantCulture)),
                new(r.TimestampUs.ToString(CultureInfo.InvariantCulture), r.TimestampUs.ToString(CultureInfo.InvariantCulture)),
                new(r.CanIdHex, r.CanIdHex),
                new(r.MotorId > 0 ? $"#{r.MotorId}" : "-", r.MotorId > 0 ? $"#{r.MotorId}" : "-"),
                new(r.QueryName, r.QueryName),
                new(r.Summary, r.Summary)
            ]))
            .ToList() ?? [];

        var desc = s.OfflinePage is null
            ? new PanelText("Open a DmCanStudio recording.json to decode HighTorque frames.", "打开 DmCanStudio 录制的 recording.json 以解析高擎电机帧。")
            : new PanelText(
                $"{s.OfflinePage.Path} | {s.OfflinePage.TotalRecords} records | Page {s.OfflinePage.Page} | {(s.OfflinePage.IsComplete ? "Complete" : "Incomplete")}",
                $"{s.OfflinePage.Path} | 共 {s.OfflinePage.TotalRecords} 条 | 第 {s.OfflinePage.Page} 页 | {(s.OfflinePage.IsComplete ? "完整" : "不完整")}");

        var table = new PanelTable(
            "offline_table",
            [
                new("seq", new("Seq", "序号"), 80),
                new("ts", new("Time (µs)", "时间戳 (µs)"), 110),
                new("id", new("CAN ID", "CAN ID"), 100),
                new("motor", new("Motor", "电机"), 70),
                new("type", new("Type", "类型"), 140),
                new("summary", new("Decoded", "解析结果"), 260, Stretch: true)
            ],
            rows,
            string.Empty,
            string.Empty,
            new("No recording loaded.", "未加载录制文件。"));

        return new PanelRegion("ht_offline", new("Offline Recording Analyzer", "离线录制分析"), desc, fields, actions, Table: table)
        {
            TabTitle = new("Offline", "离线")
        };
    }

    private static PanelRegion BuildFooter(UiSnapshot s)
    {
        var stateEn = s.IsPeriodicActive
            ? "Periodic TX"
            : (s.IsPolling || s.ActiveTelNodeCount > 0 ? $"Polling (Tel:{s.ActiveTelNodeCount})" : "Idle");
        var stateZh = s.IsPeriodicActive
            ? "周期发送中"
            : (s.IsPolling || s.ActiveTelNodeCount > 0 ? $"轮询中 (状态树:{s.ActiveTelNodeCount})" : "空闲");

        var details = new List<PanelDetail>
        {
            new(new("Channel", "通道"), new(s.ActiveChannelLabel, s.ActiveChannelLabel)),
            new(new("TX / RX / Drop", "发 / 收 / 丢"), new($"{s.TxCount} / {s.RxCount} / {s.DroppedCount}", $"{s.TxCount} / {s.RxCount} / {s.DroppedCount}")),
            new(new("State", "状态"), new(stateEn, stateZh))
        };

        return new PanelRegion("ht_footer", new("Status", "状态"), Details: details);
    }

    private static PanelText FormatUnit(float? turns, HighTorqueUnit unit, string fmt)
    {
        if (!turns.HasValue) return new("-", "-");
        var v = HighTorqueConverter.FromTurns(turns.Value, unit).ToString(fmt, CultureInfo.InvariantCulture);
        return new(v, v);
    }

    private static PanelText FormatOpt(float? value, string fmt)
    {
        var s = FormatNum(value, fmt);
        return new(s, s);
    }

    private static string FormatNum(float? value, string fmt) =>
        value.HasValue ? value.Value.ToString(fmt, CultureInfo.InvariantCulture) : "-";
}
