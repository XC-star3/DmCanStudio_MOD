using System.Buffers.Binary;
using System.Text;
using DmCanStudio.Contracts;

namespace HighTorqueMotorPlugin.Protocol;

public sealed record EncodedCanFrame(uint CanId, byte[] Data, FrameFlags Flags)
{
    public FrameDraft ToDraft(CanAddress address, long? expectedConnectionToken = null) =>
        new(address, CanId, Flags, Data, 0)
        {
            ExpectedConnectionToken = expectedConnectionToken
        };
}

public sealed record DecodedHighTorqueFrame(
    byte MotorId,
    HighTorqueDataType DataType,
    bool IsMit,
    MotorQuery Query,
    byte? Mode = null,
    byte? FaultCode = null,
    float? PositionTurns = null,
    float? VelocityRps = null,
    float? TorqueNm = null,
    float? TempMosC = null,
    float? TempMotorC = null,
    float? VbusV = null,
    float? CurrentD = null,
    float? CurrentQ = null,
    bool? BrakeEngaged = null,
    byte? CalibrationProgress = null,
    string? FwVersion = null,
    string? HwVersion = null,
    string? MechVersion = null,
    string? Model = null,
    bool? SystemAckOk = null,
    byte? SystemAckCode = null,
    byte[]? CmdPayload = null,
    string? Summary = null);

/// <summary>
/// Encoder/decoder for the HighTorque (高擎) CAN 2.0 &amp; CAN-FD motor protocol.
/// Frame ID layout (29-bit extended):
///   bit[18]    = MIT compact flag (0x40000)
///   bits[17:16]= HighTorqueDataType (00=TINT16_NOHDR, 01=TINT16, 10=TINT32, 11=TFLOAT)
///   bit[15]    = direction (1=TX host->motor, 0=RX motor->host)
///   bits[14:8] = RX source motor ID (1..126)
///   bits[7:0]  = TX target motor ID (1..126, 0x7F broadcast classic, 0xFF broadcast FD)
/// </summary>
public static class HighTorqueProtocol
{
    public const byte MotorIdMin = 1;
    public const byte MotorIdMax = 126;
    public const byte BroadcastIdClassic = 0x7F;
    public const byte BroadcastIdFd = 0xFF;

    public const uint IdSendFlag = 0x8000u;
    public const uint IdMitFlag = 0x40000u;
    public const int MaxCmdTextBytesFd = 62;
    public const int MaxCmdTextBytesClassic = 6;
    public const int ClassicCanMaxBytes = 8;
    public const int CanFdMaxBytes = 64;

    public static uint BuildTxCanId(byte motorId, HighTorqueDataType dataType, bool compactClassicMit = false)
    {
        var prefix = ((uint)dataType & 0x3u) << 16;
        if (compactClassicMit)
        {
            prefix = IdMitFlag | ((uint)HighTorqueDataType.TInt16 << 16);
        }
        return prefix | IdSendFlag | motorId;
    }

    public static bool TryParseRxCanId(uint canId, out byte motorId, out HighTorqueDataType dataType, out bool isMit)
    {
        motorId = 0;
        dataType = HighTorqueDataType.TInt16;
        isMit = false;

        // bit[15] must be 0 for motor return frames
        if ((canId & IdSendFlag) != 0)
            return false;

        isMit = (canId & IdMitFlag) != 0;
        dataType = (HighTorqueDataType)((canId >> 16) & 0x3u);
        var id = (byte)((canId >> 8) & 0x7Fu);
        if (id < MotorIdMin || id > MotorIdMax)
            return false;

        motorId = id;
        return true;
    }

    public static FrameFlags ResolveFlags(bool useFd, bool useBrs)
    {
        var flags = FrameFlags.Extended;
        if (useFd)
        {
            flags |= FrameFlags.Fd;
            if (useBrs)
                flags |= FrameFlags.Brs;
        }
        return flags;
    }

    private static MotorQuery NormalizeClassicQuery(MotorQuery query, bool useFd) =>
        !useFd && query == MotorQuery.Null ? MotorQuery.FaultPosVelTqe : query;

    private static HighTorqueDataType NormalizeDataType(HighTorqueDataType dataType, bool useFd) =>
        useFd ? dataType : HighTorqueDataType.TInt16;

    private static void ValidatePayloadForClassic(int length, bool useFd, string operation)
    {
        if (!useFd && length > ClassicCanMaxBytes)
        {
            throw new InvalidOperationException(
                $"{operation} requires {length} bytes, which exceeds Classic CAN's 8-byte limit. Switch to CAN FD.");
        }
    }

    public static EncodedCanFrame BuildScanFrame(bool useFd, bool useBrs)
    {
        var dt = useFd ? HighTorqueDataType.TFloat : HighTorqueDataType.TInt16;
        var target = useFd ? BroadcastIdFd : BroadcastIdClassic;
        var data = new byte[] { (byte)MotorMode.Null, (byte)MotorQuery.Scan };
        return new EncodedCanFrame(BuildTxCanId(target, dt), data, ResolveFlags(useFd, useBrs));
    }

    public static EncodedCanFrame BuildQueryFrame(
        byte motorId,
        MotorQuery query,
        HighTorqueDataType dataType,
        bool useFd,
        bool useBrs)
    {
        var dt = NormalizeDataType(dataType, useFd);
        var data = new byte[] { (byte)MotorMode.Null, (byte)query };
        return new EncodedCanFrame(BuildTxCanId(motorId, dt), data, ResolveFlags(useFd, useBrs));
    }

    public static EncodedCanFrame BuildStopFrame(
        byte motorId,
        HighTorqueDataType dataType,
        bool useFd,
        bool useBrs,
        MotorQuery query = MotorQuery.FaultPosVelTqe)
    {
        var dt = NormalizeDataType(dataType, useFd);
        var q = NormalizeClassicQuery(query, useFd);
        var data = new byte[] { (byte)MotorMode.Stop, (byte)q };
        return new EncodedCanFrame(BuildTxCanId(motorId, dt), data, ResolveFlags(useFd, useBrs));
    }

    public static EncodedCanFrame BuildBrakeFrame(
        byte motorId,
        HighTorqueDataType dataType,
        bool useFd,
        bool useBrs,
        MotorQuery query = MotorQuery.FaultPosVelTqe)
    {
        var dt = NormalizeDataType(dataType, useFd);
        var q = NormalizeClassicQuery(query, useFd);
        var data = new byte[] { (byte)MotorMode.Brake, (byte)q };
        return new EncodedCanFrame(BuildTxCanId(motorId, dt), data, ResolveFlags(useFd, useBrs));
    }

    public static EncodedCanFrame BuildDqVoltFrame(
        byte motorId,
        float vd,
        float vq,
        HighTorqueDataType dataType,
        bool useFd,
        bool useBrs,
        MotorQuery query = MotorQuery.FaultPosVelTqe)
    {
        var dt = NormalizeDataType(dataType, useFd);
        var elem = HighTorqueConverter.ElementSize(dt);
        var len = 2 + elem * 2;
        ValidatePayloadForClassic(len, useFd, "DQ Voltage");
        var data = new byte[len];
        data[0] = (byte)MotorMode.Volt;
        data[1] = (byte)NormalizeClassicQuery(query, useFd);
        HighTorqueConverter.WriteVoltage(data.AsSpan(2, elem), dt, vd);
        HighTorqueConverter.WriteVoltage(data.AsSpan(2 + elem, elem), dt, vq);
        return new EncodedCanFrame(BuildTxCanId(motorId, dt), data, ResolveFlags(useFd, useBrs));
    }

    public static EncodedCanFrame BuildDqCurrentFrame(
        byte motorId,
        float cd,
        float cq,
        HighTorqueDataType dataType,
        bool useFd,
        bool useBrs,
        MotorQuery query = MotorQuery.FaultPosVelTqe)
    {
        var dt = NormalizeDataType(dataType, useFd);
        var elem = HighTorqueConverter.ElementSize(dt);
        var len = 2 + elem * 2;
        ValidatePayloadForClassic(len, useFd, "DQ Current");
        var data = new byte[len];
        data[0] = (byte)MotorMode.Cur;
        data[1] = (byte)NormalizeClassicQuery(query, useFd);
        HighTorqueConverter.WriteCurrent(data.AsSpan(2, elem), dt, cd);
        HighTorqueConverter.WriteCurrent(data.AsSpan(2 + elem, elem), dt, cq);
        return new EncodedCanFrame(BuildTxCanId(motorId, dt), data, ResolveFlags(useFd, useBrs));
    }

    public static EncodedCanFrame BuildTorqueFrame(
        byte motorId,
        float torqueNm,
        HighTorqueDataType dataType,
        bool useFd,
        bool useBrs,
        MotorQuery query = MotorQuery.FaultPosVelTqe)
    {
        var dt = NormalizeDataType(dataType, useFd);
        var elem = HighTorqueConverter.ElementSize(dt);
        var data = new byte[2 + elem];
        data[0] = (byte)MotorMode.Tqe;
        data[1] = (byte)NormalizeClassicQuery(query, useFd);
        HighTorqueConverter.WriteTorque(data.AsSpan(2, elem), dt, torqueNm);
        return new EncodedCanFrame(BuildTxCanId(motorId, dt), data, ResolveFlags(useFd, useBrs));
    }

    public static EncodedCanFrame BuildPositionFrame(
        byte motorId,
        float posTurns,
        HighTorqueDataType dataType,
        bool useFd,
        bool useBrs,
        MotorQuery query = MotorQuery.FaultPosVelTqe)
    {
        var dt = NormalizeDataType(dataType, useFd);
        var elem = HighTorqueConverter.ElementSize(dt);
        var data = new byte[2 + elem];
        data[0] = (byte)MotorMode.Pos;
        data[1] = (byte)NormalizeClassicQuery(query, useFd);
        HighTorqueConverter.WritePosition(data.AsSpan(2, elem), dt, posTurns);
        return new EncodedCanFrame(BuildTxCanId(motorId, dt), data, ResolveFlags(useFd, useBrs));
    }

    public static EncodedCanFrame BuildVelocityFrame(
        byte motorId,
        float velRps,
        HighTorqueDataType dataType,
        bool useFd,
        bool useBrs,
        MotorQuery query = MotorQuery.FaultPosVelTqe)
    {
        var dt = NormalizeDataType(dataType, useFd);
        var elem = HighTorqueConverter.ElementSize(dt);
        var data = new byte[2 + elem];
        data[0] = (byte)MotorMode.Vel;
        data[1] = (byte)NormalizeClassicQuery(query, useFd);
        HighTorqueConverter.WriteVelocity(data.AsSpan(2, elem), dt, velRps);
        return new EncodedCanFrame(BuildTxCanId(motorId, dt), data, ResolveFlags(useFd, useBrs));
    }

    public static EncodedCanFrame BuildVelAccFrame(
        byte motorId,
        float velRps,
        float accRevPerSec2,
        HighTorqueDataType dataType,
        bool useFd,
        bool useBrs,
        MotorQuery query = MotorQuery.FaultPosVelTqe)
    {
        var dt = NormalizeDataType(dataType, useFd);
        var elem = HighTorqueConverter.ElementSize(dt);
        var len = 2 + elem * 2;
        ValidatePayloadForClassic(len, useFd, "Velocity + Acc");
        var data = new byte[len];
        data[0] = (byte)MotorMode.VelAcc;
        data[1] = (byte)NormalizeClassicQuery(query, useFd);
        HighTorqueConverter.WriteVelocity(data.AsSpan(2, elem), dt, velRps);
        HighTorqueConverter.WriteAcceleration(data.AsSpan(2 + elem, elem), dt, accRevPerSec2);
        return new EncodedCanFrame(BuildTxCanId(motorId, dt), data, ResolveFlags(useFd, useBrs));
    }

    public static EncodedCanFrame BuildPosVelTqeFrame(
        byte motorId,
        float posTurns,
        float velRps,
        float tqeNm,
        HighTorqueDataType dataType,
        bool useFd,
        bool useBrs,
        MotorQuery query = MotorQuery.FaultPosVelTqe)
    {
        var dt = NormalizeDataType(dataType, useFd);
        var elem = HighTorqueConverter.ElementSize(dt);
        var len = 2 + elem * 3;
        ValidatePayloadForClassic(len, useFd, "Pos + Vel + Torque");
        var data = new byte[len];
        data[0] = (byte)MotorMode.PosVelTqe;
        data[1] = (byte)NormalizeClassicQuery(query, useFd);
        HighTorqueConverter.WritePosition(data.AsSpan(2, elem), dt, posTurns);
        HighTorqueConverter.WriteVelocity(data.AsSpan(2 + elem, elem), dt, velRps);
        HighTorqueConverter.WriteTorque(data.AsSpan(2 + elem * 2, elem), dt, tqeNm);
        return new EncodedCanFrame(BuildTxCanId(motorId, dt), data, ResolveFlags(useFd, useBrs));
    }

    public static EncodedCanFrame BuildPosVelAccFrame(
        byte motorId,
        float posTurns,
        float velMaxRps,
        float accRevPerSec2,
        HighTorqueDataType dataType,
        bool useFd,
        bool useBrs,
        MotorQuery query = MotorQuery.FaultPosVelTqe)
    {
        var dt = NormalizeDataType(dataType, useFd);
        var elem = HighTorqueConverter.ElementSize(dt);
        var len = 2 + elem * 3;
        ValidatePayloadForClassic(len, useFd, "Pos + Vel + Acc");
        var data = new byte[len];
        data[0] = (byte)MotorMode.PosVelAcc;
        data[1] = (byte)NormalizeClassicQuery(query, useFd);
        HighTorqueConverter.WritePosition(data.AsSpan(2, elem), dt, posTurns);
        HighTorqueConverter.WriteVelocity(data.AsSpan(2 + elem, elem), dt, velMaxRps);
        HighTorqueConverter.WriteAcceleration(data.AsSpan(2 + elem * 2, elem), dt, accRevPerSec2);
        return new EncodedCanFrame(BuildTxCanId(motorId, dt), data, ResolveFlags(useFd, useBrs));
    }

    public static EncodedCanFrame BuildMitFrame(
        byte motorId,
        float posTurns,
        float velRps,
        float tqeNm,
        float kpTurns,
        float kdTurns,
        HighTorqueDataType dataType,
        bool useFd,
        bool useBrs,
        MotorQuery query = MotorQuery.ModeFaultPosVelTqe)
    {
        if (!useFd)
        {
            var compact = HighTorqueConverter.EncodeCompactMit(posTurns, velRps, tqeNm, kpTurns, kdTurns);
            return new EncodedCanFrame(
                BuildTxCanId(motorId, HighTorqueDataType.TInt16, compactClassicMit: true),
                compact,
                ResolveFlags(useFd: false, useBrs: false));
        }

        var elem = HighTorqueConverter.ElementSize(dataType);
        var data = new byte[2 + elem * 5];
        data[0] = (byte)MotorMode.PosVelTqeKpKd;
        data[1] = (byte)query;
        HighTorqueConverter.WritePosition(data.AsSpan(2, elem), dataType, posTurns);
        HighTorqueConverter.WriteVelocity(data.AsSpan(2 + elem, elem), dataType, velRps);
        HighTorqueConverter.WriteTorque(data.AsSpan(2 + elem * 2, elem), dataType, tqeNm);
        HighTorqueConverter.WritePid(data.AsSpan(2 + elem * 3, elem), dataType, kpTurns);
        HighTorqueConverter.WritePid(data.AsSpan(2 + elem * 4, elem), dataType, kdTurns);
        return new EncodedCanFrame(BuildTxCanId(motorId, dataType), data, ResolveFlags(useFd: true, useBrs));
    }

    public static EncodedCanFrame BuildSystemResetFrame(byte motorId, HighTorqueDataType dataType, bool useFd, bool useBrs)
    {
        var dt = NormalizeDataType(dataType, useFd);
        return new EncodedCanFrame(
            BuildTxCanId(motorId, dt),
            [(byte)MotorMode.System, (byte)MotorQuery.System, (byte)MotorModeSystem.Reset],
            ResolveFlags(useFd, useBrs));
    }

    public static EncodedCanFrame BuildSystemConfigWriteFrame(byte motorId, HighTorqueDataType dataType, bool useFd, bool useBrs)
    {
        var dt = NormalizeDataType(dataType, useFd);
        return new EncodedCanFrame(
            BuildTxCanId(motorId, dt),
            [(byte)MotorMode.System, (byte)MotorQuery.System, (byte)MotorModeSystem.ConfigWrite],
            ResolveFlags(useFd, useBrs));
    }

    public static EncodedCanFrame BuildSystemPosResetFrame(byte motorId, HighTorqueDataType dataType, bool useFd, bool useBrs)
    {
        var dt = NormalizeDataType(dataType, useFd);
        return new EncodedCanFrame(
            BuildTxCanId(motorId, dt),
            [(byte)MotorMode.System, (byte)MotorQuery.System, (byte)MotorModeSystem.PosReset],
            ResolveFlags(useFd, useBrs));
    }

    public static EncodedCanFrame BuildSystemIdSetFrame(byte oldId, byte newId, HighTorqueDataType dataType, bool useFd, bool useBrs)
    {
        if (oldId < MotorIdMin || oldId > MotorIdMax)
            throw new ArgumentOutOfRangeException(nameof(oldId), oldId, $"Motor ID must be {MotorIdMin}..{MotorIdMax}.");
        if (newId < MotorIdMin || newId > MotorIdMax)
            throw new ArgumentOutOfRangeException(nameof(newId), newId, $"Motor ID must be {MotorIdMin}..{MotorIdMax}.");

        var dt = NormalizeDataType(dataType, useFd);
        return new EncodedCanFrame(
            BuildTxCanId(oldId, dt),
            [(byte)MotorMode.System, (byte)MotorQuery.System, (byte)MotorModeSystem.IdSet, newId],
            ResolveFlags(useFd, useBrs));
    }

    public static EncodedCanFrame BuildSystemTimedReturnFrame(
        byte motorId,
        MotorQuery query,
        uint periodUs,
        HighTorqueDataType dataType,
        bool useFd,
        bool useBrs)
    {
        var dt = NormalizeDataType(dataType, useFd);
        var data = new byte[8];
        data[0] = (byte)MotorMode.System;
        data[1] = 0x00;
        data[2] = (byte)MotorModeSystem.TimedReturn;
        data[3] = (byte)NormalizeClassicQuery(query, useFd);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4, 4), periodUs);
        return new EncodedCanFrame(BuildTxCanId(motorId, dt), data, ResolveFlags(useFd, useBrs));
    }

    public static EncodedCanFrame BuildCalibrationFrame(
        byte motorId,
        MotorMode calibrationMode,
        HighTorqueDataType dataType,
        bool useFd,
        bool useBrs)
    {
        if (calibrationMode is not (MotorMode.CalibCurZero or MotorMode.MeasEncIn or MotorMode.MeasEncOut
            or MotorMode.MeasRes or MotorMode.MeasInd or MotorMode.MeasKv))
        {
            throw new ArgumentOutOfRangeException(nameof(calibrationMode), calibrationMode, "Invalid calibration mode.");
        }

        var dt = NormalizeDataType(dataType, useFd);
        return new EncodedCanFrame(
            BuildTxCanId(motorId, dt),
            [(byte)calibrationMode, (byte)MotorQuery.ModeFaultNum],
            ResolveFlags(useFd, useBrs));
    }

    public static EncodedCanFrame BuildTextCommandFrame(
        byte motorId,
        string command,
        HighTorqueDataType dataType,
        bool useFd,
        bool useBrs)
    {
        ArgumentNullException.ThrowIfNull(command);
        var bytes = Encoding.Latin1.GetBytes(command);
        var limit = useFd ? MaxCmdTextBytesFd : MaxCmdTextBytesClassic;
        if (bytes.Length > limit)
        {
            throw new InvalidOperationException(
                useFd
                    ? $"CLI command length ({bytes.Length} bytes) exceeds CAN FD limit ({MaxCmdTextBytesFd} bytes)."
                    : $"CLI command length ({bytes.Length} bytes) exceeds Classic CAN limit ({MaxCmdTextBytesClassic} bytes). Switch to CAN FD for CLI/parameter tree.");
        }

        var dt = NormalizeDataType(dataType, useFd);
        var data = new byte[2 + bytes.Length];
        data[0] = (byte)MotorMode.Cmd;
        data[1] = (byte)MotorQuery.Cmd;
        Buffer.BlockCopy(bytes, 0, data, 2, bytes.Length);
        return new EncodedCanFrame(BuildTxCanId(motorId, dt), data, ResolveFlags(useFd, useBrs));
    }

    public static bool TryDecodeRxFrame(CanRecord record, out DecodedHighTorqueFrame decoded)
    {
        decoded = null!;
        if ((record.Flags & FrameFlags.Extended) == 0)
            return false;
        if (!TryParseRxCanId(record.Id, out var motorId, out var dataType, out var isMit))
            return false;

        var span = record.Data.Span;
        if (span.Length == 0)
            return false;

        var query = (MotorQuery)span[0];
        var elem = HighTorqueConverter.ElementSize(dataType);

        switch (query)
        {
            case MotorQuery.Scan:
                decoded = new DecodedHighTorqueFrame(
                    motorId, dataType, isMit, query,
                    Summary: $"SCAN ACK from Motor {motorId}");
                return true;

            case MotorQuery.Cmd:
            {
                if (span.Length < 2)
                    return false;
                var chunkLen = span[1];
                var available = span.Length - 2;
                var take = Math.Min(chunkLen, available);
                var payload = span.Slice(2, take).ToArray();
                decoded = new DecodedHighTorqueFrame(
                    motorId, dataType, isMit, query,
                    CmdPayload: payload,
                    Summary: $"CMD chunk ({take} bytes)");
                return true;
            }

            case MotorQuery.System:
            {
                if (span.Length < 2)
                    return false;
                var code = span[1];
                var ok = code == 0;
                decoded = new DecodedHighTorqueFrame(
                    motorId, dataType, isMit, query,
                    SystemAckOk: ok,
                    SystemAckCode: code,
                    Summary: ok ? "SYSTEM ACK OK" : $"SYSTEM ACK ERR (0x{code:X2})");
                return true;
            }

            case MotorQuery.FwVersion:
            {
                if (span.Length < 4)
                    return false;
                var ver = $"{span[3]}.{span[2]}.{span[1]}";
                decoded = new DecodedHighTorqueFrame(
                    motorId, dataType, isMit, query,
                    FwVersion: ver,
                    Summary: $"FW v{ver}");
                return true;
            }

            case MotorQuery.HwVersion:
            {
                if (span.Length < 4)
                    return false;
                var ver = $"{span[3]}.{span[2]}.{span[1]}";
                decoded = new DecodedHighTorqueFrame(
                    motorId, dataType, isMit, query,
                    HwVersion: ver,
                    Summary: $"HW v{ver}");
                return true;
            }

            case MotorQuery.MechVersion:
            {
                if (span.Length < 4)
                    return false;
                var ver = $"{span[3]}.{span[2]}.{span[1]}";
                decoded = new DecodedHighTorqueFrame(
                    motorId, dataType, isMit, query,
                    MechVersion: ver,
                    Summary: $"MECH v{ver}");
                return true;
            }

            case MotorQuery.Model:
            {
                if (span.Length < 2)
                    return false;
                var modelLen = span[1];
                if (modelLen == 0 || span.Length < 2 + modelLen)
                    return false;
                var model = Encoding.Latin1.GetString(span.Slice(2, modelLen)).TrimEnd('\0');
                decoded = new DecodedHighTorqueFrame(
                    motorId, dataType, isMit, query,
                    Model: model,
                    Summary: $"Model: {model}");
                return true;
            }

            case MotorQuery.ModeFaultNum:
            {
                if (span.Length < 4)
                    return false;
                var mode = span[1];
                var fault = span[2];
                var num = span[3];
                decoded = new DecodedHighTorqueFrame(
                    motorId, dataType, isMit, query,
                    Mode: mode, FaultCode: fault, CalibrationProgress: num,
                    Summary: $"Mode={MotorErrorInfo.DescribeMode(mode).English}, Fault={fault}, Progress={num}");
                return true;
            }

            case MotorQuery.FaultPosVelTqe:
            {
                if (span.Length < 2 + elem * 3)
                    return false;
                var fault = span[1];
                var pos = HighTorqueConverter.ReadPosition(span.Slice(2, elem), dataType);
                var vel = HighTorqueConverter.ReadVelocity(span.Slice(2 + elem, elem), dataType);
                var tqe = HighTorqueConverter.ReadTorque(span.Slice(2 + elem * 2, elem), dataType);
                decoded = new DecodedHighTorqueFrame(
                    motorId, dataType, isMit, query,
                    FaultCode: fault, PositionTurns: pos, VelocityRps: vel, TorqueNm: tqe,
                    Summary: $"Fault={fault} Pos={pos:F4} Vel={vel:F4} Tqe={tqe:F3}");
                return true;
            }

            case MotorQuery.ModeFaultPosVelTqe:
            {
                if (span.Length < 3 + elem * 3)
                    return false;
                var mode = span[1];
                var fault = span[2];
                var pos = HighTorqueConverter.ReadPosition(span.Slice(3, elem), dataType);
                var vel = HighTorqueConverter.ReadVelocity(span.Slice(3 + elem, elem), dataType);
                var tqe = HighTorqueConverter.ReadTorque(span.Slice(3 + elem * 2, elem), dataType);
                decoded = new DecodedHighTorqueFrame(
                    motorId, dataType, isMit, query,
                    Mode: mode, FaultCode: fault, PositionTurns: pos, VelocityRps: vel, TorqueNm: tqe,
                    Summary: $"{MotorErrorInfo.DescribeMode(mode).English} Fault={fault} Pos={pos:F4} Vel={vel:F4} Tqe={tqe:F3}");
                return true;
            }

            case MotorQuery.ModeFaultTempPosVelTqe:
            {
                if (span.Length < 3 + elem * 4)
                    return false;
                var mode = span[1];
                var fault = span[2];
                var temp = HighTorqueConverter.ReadTemperature(span.Slice(3, elem), dataType);
                var pos = HighTorqueConverter.ReadPosition(span.Slice(3 + elem, elem), dataType);
                var vel = HighTorqueConverter.ReadVelocity(span.Slice(3 + elem * 2, elem), dataType);
                var tqe = HighTorqueConverter.ReadTorque(span.Slice(3 + elem * 3, elem), dataType);
                decoded = new DecodedHighTorqueFrame(
                    motorId, dataType, isMit, query,
                    Mode: mode, FaultCode: fault, TempMosC: temp, PositionTurns: pos, VelocityRps: vel, TorqueNm: tqe,
                    Summary: $"{MotorErrorInfo.DescribeMode(mode).English} Fault={fault} T={temp:F1}C Pos={pos:F4} Vel={vel:F4} Tqe={tqe:F3}");
                return true;
            }

            case MotorQuery.ModeFaultCdCq:
            {
                if (span.Length < 3 + elem * 2)
                    return false;
                var mode = span[1];
                var fault = span[2];
                var cd = HighTorqueConverter.ReadCurrent(span.Slice(3, elem), dataType);
                var cq = HighTorqueConverter.ReadCurrent(span.Slice(3 + elem, elem), dataType);
                decoded = new DecodedHighTorqueFrame(
                    motorId, dataType, isMit, query,
                    Mode: mode, FaultCode: fault, CurrentD: cd, CurrentQ: cq,
                    Summary: $"{MotorErrorInfo.DescribeMode(mode).English} Fault={fault} Id={cd:F2}A Iq={cq:F2}A");
                return true;
            }

            case MotorQuery.VbusTmosTmotor:
            {
                if (span.Length < 1 + elem * 3)
                    return false;
                var vbus = HighTorqueConverter.ReadVoltage(span.Slice(1, elem), dataType);
                var tmos = HighTorqueConverter.ReadTemperature(span.Slice(1 + elem, elem), dataType);
                var tmot = HighTorqueConverter.ReadTemperature(span.Slice(1 + elem * 2, elem), dataType);
                decoded = new DecodedHighTorqueFrame(
                    motorId, dataType, isMit, query,
                    VbusV: vbus, TempMosC: tmos, TempMotorC: tmot,
                    Summary: $"Vbus={vbus:F1}V Tmos={tmos:F1}C Tmot={tmot:F1}C");
                return true;
            }

            case MotorQuery.ModeFaultTempPosVelTqeBr:
            {
                if (span.Length < 4 + elem * 4)
                    return false;
                var mode = span[1];
                var fault = span[2];
                var temp = HighTorqueConverter.ReadTemperature(span.Slice(3, elem), dataType);
                var pos = HighTorqueConverter.ReadPosition(span.Slice(3 + elem, elem), dataType);
                var vel = HighTorqueConverter.ReadVelocity(span.Slice(3 + elem * 2, elem), dataType);
                var tqe = HighTorqueConverter.ReadTorque(span.Slice(3 + elem * 3, elem), dataType);
                var br = span[3 + elem * 4] != 0;
                decoded = new DecodedHighTorqueFrame(
                    motorId, dataType, isMit, query,
                    Mode: mode, FaultCode: fault, TempMosC: temp, PositionTurns: pos, VelocityRps: vel, TorqueNm: tqe, BrakeEngaged: br,
                    Summary: $"{MotorErrorInfo.DescribeMode(mode).English} Fault={fault} T={temp:F1}C Pos={pos:F4} Vel={vel:F4} Tqe={tqe:F3} BR={(br ? 1 : 0)}");
                return true;
            }

            default:
                return false;
        }
    }
}
