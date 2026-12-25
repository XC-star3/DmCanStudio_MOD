using HighTorqueMotorPlugin.Protocol;

namespace HighTorqueMotorPlugin.Services;

public sealed record MotorStateSnapshot(
    byte MotorId,
    string Alias,
    bool Online,
    byte? Mode,
    byte? FaultCode,
    float? PositionTurns,
    float? VelocityRps,
    float? TorqueNm,
    float? TempMosC,
    float? TempMotorC,
    float? VbusV,
    float? CurrentD,
    float? CurrentQ,
    bool? BrakeEngaged,
    byte? CalibrationProgress,
    string? FwVersion,
    string? HwVersion,
    string? MechVersion,
    string? Model,
    bool? LastSystemAckOk,
    byte? LastSystemAckCode,
    long RxFrameCount,
    DateTimeOffset? LastRxTime,
    string? LastCmdResponse,
    MotorTreeNode? ConfigTree,
    MotorTreeNode? TelemetryTree);

public sealed class MotorRuntimeState
{
    private readonly object _lock = new();

    public byte MotorId { get; }
    private string _alias = string.Empty;
    private byte? _mode;
    private byte? _faultCode;
    private float? _posTurns;
    private float? _velRps;
    private float? _tqeNm;
    private float? _tempMosC;
    private float? _tempMotorC;
    private float? _vbusV;
    private float? _currentD;
    private float? _currentQ;
    private bool? _brakeEngaged;
    private byte? _calProgress;
    private string? _fwVersion;
    private string? _hwVersion;
    private string? _mechVersion;
    private string? _model;
    private bool? _lastSystemAckOk;
    private byte? _lastSystemAckCode;
    private long _rxFrameCount;
    private DateTimeOffset? _lastRxTime;
    private string? _lastCmdResponse;
    private MotorTreeNode? _configTree;
    private MotorTreeNode? _telemetryTree;

    public MotorRuntimeState(byte motorId, string alias = "")
    {
        MotorId = motorId;
        _alias = alias;
    }

    public void SetAlias(string alias)
    {
        lock (_lock) _alias = alias;
    }

    public void SetConfigTree(MotorTreeNode? root)
    {
        lock (_lock) _configTree = root;
    }

    public void SetTelemetryTree(MotorTreeNode? root)
    {
        lock (_lock) _telemetryTree = root;
    }

    public void SetLastCmdResponse(string response)
    {
        lock (_lock) _lastCmdResponse = response;
    }

    public void Apply(DecodedHighTorqueFrame frame, DateTimeOffset now)
    {
        lock (_lock)
        {
            _rxFrameCount++;
            _lastRxTime = now;

            if (frame.Mode.HasValue) _mode = frame.Mode;
            if (frame.FaultCode.HasValue) _faultCode = frame.FaultCode;
            if (frame.PositionTurns.HasValue) _posTurns = frame.PositionTurns;
            if (frame.VelocityRps.HasValue) _velRps = frame.VelocityRps;
            if (frame.TorqueNm.HasValue) _tqeNm = frame.TorqueNm;
            if (frame.TempMosC.HasValue) _tempMosC = frame.TempMosC;
            if (frame.TempMotorC.HasValue) _tempMotorC = frame.TempMotorC;
            if (frame.VbusV.HasValue) _vbusV = frame.VbusV;
            if (frame.CurrentD.HasValue) _currentD = frame.CurrentD;
            if (frame.CurrentQ.HasValue) _currentQ = frame.CurrentQ;
            if (frame.BrakeEngaged.HasValue) _brakeEngaged = frame.BrakeEngaged;
            if (frame.CalibrationProgress.HasValue) _calProgress = frame.CalibrationProgress;
            if (frame.FwVersion is not null) _fwVersion = frame.FwVersion;
            if (frame.HwVersion is not null) _hwVersion = frame.HwVersion;
            if (frame.MechVersion is not null) _mechVersion = frame.MechVersion;
            if (frame.Model is not null) _model = frame.Model;
            if (frame.SystemAckOk.HasValue) _lastSystemAckOk = frame.SystemAckOk;
            if (frame.SystemAckCode.HasValue) _lastSystemAckCode = frame.SystemAckCode;
        }
    }

    public MotorStateSnapshot Snapshot(DateTimeOffset now, TimeSpan onlineTimeout)
    {
        lock (_lock)
        {
            var online = _lastRxTime.HasValue && (now - _lastRxTime.Value) <= onlineTimeout;
            return new MotorStateSnapshot(
                MotorId, _alias, online, _mode, _faultCode,
                _posTurns, _velRps, _tqeNm,
                _tempMosC, _tempMotorC, _vbusV,
                _currentD, _currentQ, _brakeEngaged, _calProgress,
                _fwVersion, _hwVersion, _mechVersion, _model,
                _lastSystemAckOk, _lastSystemAckCode,
                _rxFrameCount, _lastRxTime, _lastCmdResponse,
                _configTree, _telemetryTree);
        }
    }
}
