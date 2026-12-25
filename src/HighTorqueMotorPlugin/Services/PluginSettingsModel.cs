using System.Globalization;
using DmCanStudio.Contracts;
using HighTorqueMotorPlugin.Protocol;

namespace HighTorqueMotorPlugin.Services;

public sealed record PluginSettingsModel(
    HighTorqueFrameFormat DefaultFormat = HighTorqueFrameFormat.Auto,
    HighTorqueDataType DefaultDataType = HighTorqueDataType.TInt16,
    HighTorqueUnit DefaultUnit = HighTorqueUnit.Turns,
    int DefaultPollIntervalMs = 50,
    double TrendWindowSeconds = 10.0,
    int ScanTimeoutMs = 500,
    double MaxTorqueNm = 50.0,
    double MaxVelocityRps = 20.0,
    double MaxVoltageV = 48.0,
    PluginLanguage Language = PluginLanguage.Auto)
{
    public const int SchemaVersion = 1;

    public const string KeyLanguage = "ui_language";
    public const string KeyDefaultFormat = "default_format";
    public const string KeyDefaultDataType = "default_data_type";
    public const string KeyDefaultUnit = "default_unit";
    public const string KeyPollIntervalMs = "poll_interval_ms";
    public const string KeyTrendWindowSec = "trend_window_sec";
    public const string KeyScanTimeoutMs = "scan_timeout_ms";
    public const string KeyMaxTorqueNm = "max_torque_nm";
    public const string KeyMaxVelocityRps = "max_velocity_rps";
    public const string KeyMaxVoltageV = "max_voltage_v";

    public static PluginSettingsLayout DescribeLayout() => new(
        SchemaVersion,
        [
            new PluginSettingsPage(
                "hightorque.settings.general",
                new PanelText("HighTorque Motor", "高擎电机"),
                [
                    new PluginSettingsGroup(
                        new PanelText("Protocol & UI Defaults", "协议与界面默认参数"),
                        [
                            new PluginSettingsField(
                                KeyLanguage,
                                new PanelText("Interface Language", "界面语言"),
                                PluginSettingsFieldKind.Choice,
                                nameof(PluginLanguage.Auto),
                                new PanelText("Switch workspace UI between Chinese and English.", "在中文与英文之间切换插件工作区语言。"),
                                Options:
                                [
                                    new(nameof(PluginLanguage.Auto), new("Auto (Follow System)", "自动（跟随系统）")),
                                    new(nameof(PluginLanguage.Chinese), new("Chinese (中文)", "中文")),
                                    new(nameof(PluginLanguage.English), new("English", "English"))
                                ]),
                            new PluginSettingsField(
                                KeyDefaultFormat,
                                new PanelText("Default Frame Format", "默认帧格式"),
                                PluginSettingsFieldKind.Choice,
                                nameof(HighTorqueFrameFormat.Auto),
                                new PanelText("Auto uses CAN FD if the selected channel supports FD.", "自动模式在通道支持时使用 CAN FD。"),
                                Options:
                                [
                                    new(nameof(HighTorqueFrameFormat.Auto), new("Auto", "自动")),
                                    new(nameof(HighTorqueFrameFormat.CanFd), new("CAN FD", "CAN FD")),
                                    new(nameof(HighTorqueFrameFormat.CanFdBrs), new("CAN FD + BRS", "CAN FD 加速")),
                                    new(nameof(HighTorqueFrameFormat.ClassicCan), new("Classic CAN (2.0)", "经典 CAN"))
                                ]),
                            new PluginSettingsField(
                                KeyDefaultDataType,
                                new PanelText("Default Encoding", "默认数据类型"),
                                PluginSettingsFieldKind.Choice,
                                nameof(HighTorqueDataType.TInt16),
                                new PanelText("Classic CAN always forces TINT16.", "经典 CAN 固定使用 TINT16。"),
                                Options:
                                [
                                    new(nameof(HighTorqueDataType.TInt16), new("TINT16 (compact)", "TINT16 (定点数)")),
                                    new(nameof(HighTorqueDataType.TFloat), new("TFLOAT (IEEE-754)", "TFLOAT (浮点)")),
                                    new(nameof(HighTorqueDataType.TInt32), new("TINT32 (high-res)", "TINT32 (高精度)"))
                                ]),
                            new PluginSettingsField(
                                KeyDefaultUnit,
                                new PanelText("Default Unit", "默认角度单位"),
                                PluginSettingsFieldKind.Choice,
                                nameof(HighTorqueUnit.Turns),
                                Options:
                                [
                                    new(nameof(HighTorqueUnit.Turns), new("Turns (rev)", "圈 (rev)")),
                                    new(nameof(HighTorqueUnit.Radians), new("Radians (rad)", "弧度 (rad)")),
                                    new(nameof(HighTorqueUnit.Degrees), new("Degrees (°)", "角度 (°)"))
                                ])
                        ]),
                    new PluginSettingsGroup(
                        new PanelText("Polling & Trends", "轮询与波形"),
                        [
                            new PluginSettingsField(
                                KeyPollIntervalMs,
                                new PanelText("Default Poll Interval (ms)", "默认轮询周期 (ms)"),
                                PluginSettingsFieldKind.Integer,
                                "50",
                                Minimum: 10m,
                                Maximum: 5000m),
                            new PluginSettingsField(
                                KeyTrendWindowSec,
                                new PanelText("Trend Window (s)", "波形显示窗口 (s)"),
                                PluginSettingsFieldKind.Decimal,
                                "10",
                                Minimum: 1m,
                                Maximum: 120m),
                            new PluginSettingsField(
                                KeyScanTimeoutMs,
                                new PanelText("Scan Timeout (ms)", "扫描超时 (ms)"),
                                PluginSettingsFieldKind.Integer,
                                "500",
                                Minimum: 100m,
                                Maximum: 5000m)
                        ]),
                    new PluginSettingsGroup(
                        new PanelText("Safety Limits", "安全限幅"),
                        [
                            new PluginSettingsField(
                                KeyMaxTorqueNm,
                                new PanelText("Max Torque (Nm)", "最大力矩 (Nm)"),
                                PluginSettingsFieldKind.Decimal,
                                "50",
                                new PanelText("Commands exceeding ±limit are rejected before transmission.", "超出 ±限幅 的发送指令将被拒绝。"),
                                Minimum: 0.1m,
                                Maximum: 500m),
                            new PluginSettingsField(
                                KeyMaxVelocityRps,
                                new PanelText("Max Velocity (rps)", "最大速度 (rps)"),
                                PluginSettingsFieldKind.Decimal,
                                "20",
                                new PanelText("Commands exceeding ±limit are rejected before transmission.", "超出 ±限幅 的发送指令将被拒绝。"),
                                Minimum: 0.1m,
                                Maximum: 500m),
                            new PluginSettingsField(
                                KeyMaxVoltageV,
                                new PanelText("Max DQ Voltage (V)", "最大 DQ 电压 (V)"),
                                PluginSettingsFieldKind.Decimal,
                                "48",
                                new PanelText("Commands exceeding ±limit are rejected before transmission.", "超出 ±限幅 的发送指令将被拒绝。"),
                                Minimum: 0.5m,
                                Maximum: 120m)
                        ])
                ])
        ]);

    public static (PluginSettingsModel? Model, Dictionary<string, PanelText> Errors) TryParse(
        IReadOnlyDictionary<string, string> values,
        PluginSettingsModel fallback)
    {
        var errors = new Dictionary<string, PanelText>(StringComparer.Ordinal);

        var format = fallback.DefaultFormat;
        if (values.TryGetValue(KeyDefaultFormat, out var rawFormat) && !string.IsNullOrWhiteSpace(rawFormat))
        {
            if (!Enum.TryParse<HighTorqueFrameFormat>(rawFormat, ignoreCase: true, out format))
                errors[KeyDefaultFormat] = new("Invalid frame format.", "无效的帧格式。");
        }

        var dt = fallback.DefaultDataType;
        if (values.TryGetValue(KeyDefaultDataType, out var rawDt) && !string.IsNullOrWhiteSpace(rawDt))
        {
            if (!Enum.TryParse<HighTorqueDataType>(rawDt, ignoreCase: true, out dt) || dt == HighTorqueDataType.TInt16NoHdr)
                errors[KeyDefaultDataType] = new("Invalid data type.", "无效的数据类型。");
        }

        var unit = fallback.DefaultUnit;
        if (values.TryGetValue(KeyDefaultUnit, out var rawUnit) && !string.IsNullOrWhiteSpace(rawUnit))
        {
            if (!Enum.TryParse<HighTorqueUnit>(rawUnit, ignoreCase: true, out unit))
                errors[KeyDefaultUnit] = new("Invalid unit.", "无效的单位。");
        }

        var pollMs = ParseInt(values, KeyPollIntervalMs, fallback.DefaultPollIntervalMs, 10, 5000, errors,
            "Poll interval must be 10..5000 ms.", "轮询周期必须在 10..5000 ms 之间。");
        var trendSec = ParseDouble(values, KeyTrendWindowSec, fallback.TrendWindowSeconds, 1.0, 120.0, errors,
            "Trend window must be 1..120 s.", "波形窗口必须在 1..120 s 之间。");
        var scanMs = ParseInt(values, KeyScanTimeoutMs, fallback.ScanTimeoutMs, 100, 5000, errors,
            "Scan timeout must be 100..5000 ms.", "扫描超时必须在 100..5000 ms 之间。");
        var maxTqe = ParseDouble(values, KeyMaxTorqueNm, fallback.MaxTorqueNm, 0.1, 500.0, errors,
            "Max torque must be 0.1..500 Nm.", "最大力矩必须在 0.1..500 Nm 之间。");
        var maxVel = ParseDouble(values, KeyMaxVelocityRps, fallback.MaxVelocityRps, 0.1, 500.0, errors,
            "Max velocity must be 0.1..500 rps.", "最大速度必须在 0.1..500 rps 之间。");
        var maxVolt = ParseDouble(values, KeyMaxVoltageV, fallback.MaxVoltageV, 0.5, 120.0, errors,
            "Max voltage must be 0.5..120 V.", "最大电压必须在 0.5..120 V 之间。");

        var language = fallback.Language;
        if (values.TryGetValue(KeyLanguage, out var rawLang) && !string.IsNullOrWhiteSpace(rawLang))
        {
            if (!Enum.TryParse<PluginLanguage>(rawLang, ignoreCase: true, out language))
                errors[KeyLanguage] = new("Invalid language option.", "无效的语言选项。");
        }

        if (errors.Count > 0)
            return (null, errors);

        return (new PluginSettingsModel(format, dt, unit, pollMs, trendSec, scanMs, maxTqe, maxVel, maxVolt, language), errors);
    }

    private static int ParseInt(
        IReadOnlyDictionary<string, string> values,
        string key,
        int fallback,
        int min,
        int max,
        Dictionary<string, PanelText> errors,
        string enErr,
        string zhErr)
    {
        if (!values.TryGetValue(key, out var raw) || string.IsNullOrWhiteSpace(raw))
            return fallback;
        if (!int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            || parsed < min || parsed > max)
        {
            errors[key] = new(enErr, zhErr);
            return fallback;
        }
        return parsed;
    }

    private static double ParseDouble(
        IReadOnlyDictionary<string, string> values,
        string key,
        double fallback,
        double min,
        double max,
        Dictionary<string, PanelText> errors,
        string enErr,
        string zhErr)
    {
        if (!values.TryGetValue(key, out var raw) || string.IsNullOrWhiteSpace(raw))
            return fallback;
        if (!double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            || !double.IsFinite(parsed) || parsed < min || parsed > max)
        {
            errors[key] = new(enErr, zhErr);
            return fallback;
        }
        return parsed;
    }
}
