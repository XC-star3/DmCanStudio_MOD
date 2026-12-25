using System.Buffers.Binary;

namespace HighTorqueMotorPlugin.Protocol;

/// <summary>
/// Fixed-point, unit, and compact MIT conversion routines matching
/// vendor/motor_can_h730/src/convert/convert.c and motor_control.c.
/// </summary>
public static class HighTorqueConverter
{
    public const float TwoPi = 6.28318530717f;
    public const float Pi = 3.14159265358f;

    public const float ScaleCurVolPidTempInt16 = 10.0f;
    public const float ScaleCurVolPidTempInt32 = 1000.0f;
    public const float ScalePosInt16 = 10000.0f;
    public const float ScalePosInt32 = 100000.0f;
    public const float ScaleVelInt16 = 4000.0f;
    public const float ScaleVelInt32 = 100000.0f;
    public const float ScaleTqeInt16 = 100.0f;
    public const float ScaleTqeInt32 = 1000.0f;
    public const float ScaleAccInt16 = 1000.0f;
    public const float ScaleAccInt32 = 100000.0f;

    public const float MitPosMin = -3.2768f;
    public const float MitPosMax = 3.2767f;
    public const float MitVelMin = -10.0f;
    public const float MitVelMax = 10.0f;
    public const float MitTqeMin = -100.0f;
    public const float MitTqeMax = 100.0f;
    public const float MitKpMin = -800.0f;
    public const float MitKpMax = 800.0f;
    public const float MitKdMin = -200.0f;
    public const float MitKdMax = 200.0f;

    public static int ElementSize(HighTorqueDataType dataType) => dataType switch
    {
        HighTorqueDataType.TInt16NoHdr => 2,
        HighTorqueDataType.TInt16 => 2,
        HighTorqueDataType.TInt32 => 4,
        HighTorqueDataType.TFloat => 4,
        _ => throw new ArgumentOutOfRangeException(nameof(dataType), dataType, "Unsupported data type.")
    };

    public static float ToTurns(float value, HighTorqueUnit unit) => unit switch
    {
        HighTorqueUnit.Turns => value,
        HighTorqueUnit.Radians => value / TwoPi,
        HighTorqueUnit.Degrees => value / 360.0f,
        _ => throw new ArgumentOutOfRangeException(nameof(unit), unit, "Unsupported unit.")
    };

    public static float FromTurns(float turns, HighTorqueUnit unit) => unit switch
    {
        HighTorqueUnit.Turns => turns,
        HighTorqueUnit.Radians => turns * TwoPi,
        HighTorqueUnit.Degrees => turns * 360.0f,
        _ => throw new ArgumentOutOfRangeException(nameof(unit), unit, "Unsupported unit.")
    };

    /// <summary>
    /// Converts Kp/Kd from user unit (e.g., Nm/rad) to motor internal unit (Nm/turn).
    /// Matches vendor/motor_can_h730/src/motor_control/motor_control.c lines 187-188.
    /// </summary>
    public static float KpKdToTurns(float value, HighTorqueUnit unit) => FromTurns(value, unit);

    public static string PositionUnitLabel(HighTorqueUnit unit) => unit switch
    {
        HighTorqueUnit.Turns => "rev",
        HighTorqueUnit.Radians => "rad",
        HighTorqueUnit.Degrees => "deg",
        _ => "rev"
    };

    public static string VelocityUnitLabel(HighTorqueUnit unit) => unit switch
    {
        HighTorqueUnit.Turns => "rps",
        HighTorqueUnit.Radians => "rad/s",
        HighTorqueUnit.Degrees => "deg/s",
        _ => "rps"
    };

    public static string AccUnitLabel(HighTorqueUnit unit) => unit switch
    {
        HighTorqueUnit.Turns => "rev/s²",
        HighTorqueUnit.Radians => "rad/s²",
        HighTorqueUnit.Degrees => "deg/s²",
        _ => "rev/s²"
    };

    public static float Clamp(float value, float min, float max)
    {
        if (value >= max) return max;
        if (value <= min) return min;
        return value;
    }

    private static float GetScale(HighTorqueDataType type, float scale16, float scale32) => type switch
    {
        HighTorqueDataType.TInt16NoHdr or HighTorqueDataType.TInt16 => scale16,
        HighTorqueDataType.TInt32 => scale32,
        HighTorqueDataType.TFloat => 1.0f,
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unsupported data type.")
    };

    public static void WriteScaled(Span<byte> destination, HighTorqueDataType type, float value, float scale16, float scale32)
    {
        switch (type)
        {
            case HighTorqueDataType.TInt16NoHdr:
            case HighTorqueDataType.TInt16:
            {
                var raw = (short)Clamp(value * scale16, short.MinValue, short.MaxValue);
                BinaryPrimitives.WriteInt16LittleEndian(destination, raw);
                break;
            }
            case HighTorqueDataType.TInt32:
            {
                var raw = (int)Clamp((float)((double)value * scale32), int.MinValue, int.MaxValue);
                BinaryPrimitives.WriteInt32LittleEndian(destination, raw);
                break;
            }
            case HighTorqueDataType.TFloat:
            {
                BinaryPrimitives.WriteSingleLittleEndian(destination, value);
                break;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(type), type, "Unsupported data type.");
        }
    }

    public static float ReadScaled(ReadOnlySpan<byte> source, HighTorqueDataType type, float scale16, float scale32)
    {
        switch (type)
        {
            case HighTorqueDataType.TInt16NoHdr:
            case HighTorqueDataType.TInt16:
                return BinaryPrimitives.ReadInt16LittleEndian(source) / scale16;
            case HighTorqueDataType.TInt32:
                return BinaryPrimitives.ReadInt32LittleEndian(source) / scale32;
            case HighTorqueDataType.TFloat:
                return BinaryPrimitives.ReadSingleLittleEndian(source);
            default:
                throw new ArgumentOutOfRangeException(nameof(type), type, "Unsupported data type.");
        }
    }

    public static void WriteCurrent(Span<byte> dst, HighTorqueDataType type, float amps) =>
        WriteScaled(dst, type, amps, ScaleCurVolPidTempInt16, ScaleCurVolPidTempInt32);
    public static float ReadCurrent(ReadOnlySpan<byte> src, HighTorqueDataType type) =>
        ReadScaled(src, type, ScaleCurVolPidTempInt16, ScaleCurVolPidTempInt32);

    public static void WriteVoltage(Span<byte> dst, HighTorqueDataType type, float volts) =>
        WriteScaled(dst, type, volts, ScaleCurVolPidTempInt16, ScaleCurVolPidTempInt32);
    public static float ReadVoltage(ReadOnlySpan<byte> src, HighTorqueDataType type) =>
        ReadScaled(src, type, ScaleCurVolPidTempInt16, ScaleCurVolPidTempInt32);

    public static void WritePosition(Span<byte> dst, HighTorqueDataType type, float turns) =>
        WriteScaled(dst, type, turns, ScalePosInt16, ScalePosInt32);
    public static float ReadPosition(ReadOnlySpan<byte> src, HighTorqueDataType type) =>
        ReadScaled(src, type, ScalePosInt16, ScalePosInt32);

    public static void WriteVelocity(Span<byte> dst, HighTorqueDataType type, float rps) =>
        WriteScaled(dst, type, rps, ScaleVelInt16, ScaleVelInt32);
    public static float ReadVelocity(ReadOnlySpan<byte> src, HighTorqueDataType type) =>
        ReadScaled(src, type, ScaleVelInt16, ScaleVelInt32);

    public static void WriteTorque(Span<byte> dst, HighTorqueDataType type, float nm) =>
        WriteScaled(dst, type, nm, ScaleTqeInt16, ScaleTqeInt32);
    public static float ReadTorque(ReadOnlySpan<byte> src, HighTorqueDataType type) =>
        ReadScaled(src, type, ScaleTqeInt16, ScaleTqeInt32);

    public static void WriteAcceleration(Span<byte> dst, HighTorqueDataType type, float revPerSec2) =>
        WriteScaled(dst, type, revPerSec2, ScaleAccInt16, ScaleAccInt32);
    public static float ReadAcceleration(ReadOnlySpan<byte> src, HighTorqueDataType type) =>
        ReadScaled(src, type, ScaleAccInt16, ScaleAccInt32);

    public static void WritePid(Span<byte> dst, HighTorqueDataType type, float gain) =>
        WriteScaled(dst, type, gain, ScaleCurVolPidTempInt16, ScaleCurVolPidTempInt32);
    public static float ReadPid(ReadOnlySpan<byte> src, HighTorqueDataType type) =>
        ReadScaled(src, type, ScaleCurVolPidTempInt16, ScaleCurVolPidTempInt32);

    public static float ReadTemperature(ReadOnlySpan<byte> src, HighTorqueDataType type) =>
        ReadScaled(src, type, ScaleCurVolPidTempInt16, ScaleCurVolPidTempInt32);

    public static float FloatToIntValue(float value, HighTorqueDataType type, float scale16, float scale32)
    {
        var scale = GetScale(type, scale16, scale32);
        return type switch
        {
            HighTorqueDataType.TInt16NoHdr or HighTorqueDataType.TInt16 => Clamp(value * scale, short.MinValue, short.MaxValue),
            HighTorqueDataType.TInt32 => Clamp((float)((double)value * scale), int.MinValue, int.MaxValue),
            HighTorqueDataType.TFloat => value,
            _ => 0f
        };
    }

    public static ushort MitFloatToUint(float value, float min, float max, int bits)
    {
        var span = max - min;
        if (span <= 0f) return 0;
        var clamped = Clamp(value, min, max);
        var maxRaw = (1 << bits) - 1;
        return (ushort)((clamped - min) * maxRaw / span);
    }

    public static float MitUintToFloat(ushort raw, float min, float max, int bits)
    {
        var maxRaw = (1 << bits) - 1;
        return raw * (max - min) / maxRaw + min;
    }

    /// <summary>
    /// Packs Classic CAN 8-byte compact MIT control frame payload.
    /// Matches vendor/motor_can_h730/src/hightorque_can/hightorque_can.c lines 162-172.
    /// </summary>
    public static byte[] EncodeCompactMit(float posTurns, float velRps, float tqeNm, float kpTurns, float kdTurns)
    {
        var posRaw = MitFloatToUint(posTurns, MitPosMin, MitPosMax, 16);
        var velRaw = MitFloatToUint(velRps, MitVelMin, MitVelMax, 12);
        var tqeRaw = MitFloatToUint(tqeNm, MitTqeMin, MitTqeMax, 12);
        var kpRaw = MitFloatToUint(kpTurns, MitKpMin, MitKpMax, 12);
        var kdRaw = MitFloatToUint(kdTurns, MitKdMin, MitKdMax, 12);

        return
        [
            (byte)(posRaw & 0xFF),
            (byte)((posRaw >> 8) & 0xFF),
            (byte)(velRaw & 0xFF),
            (byte)(((velRaw >> 8) & 0x0F) | ((tqeRaw & 0x0F) << 4)),
            (byte)((tqeRaw >> 4) & 0xFF),
            (byte)(kpRaw & 0xFF),
            (byte)(((kpRaw >> 8) & 0x0F) | ((kdRaw & 0x0F) << 4)),
            (byte)((kdRaw >> 4) & 0xFF)
        ];
    }

    public static (float PosTurns, float VelRps, float TqeNm, float KpTurns, float KdTurns) DecodeCompactMit(ReadOnlySpan<byte> data)
    {
        if (data.Length < 8)
            throw new ArgumentException("Compact MIT frame requires 8 bytes.", nameof(data));

        var posRaw = (ushort)(data[0] | (data[1] << 8));
        var velRaw = (ushort)(data[2] | ((data[3] & 0x0F) << 8));
        var tqeRaw = (ushort)(((data[3] >> 4) & 0x0F) | (data[4] << 4));
        var kpRaw = (ushort)(data[5] | ((data[6] & 0x0F) << 8));
        var kdRaw = (ushort)(((data[6] >> 4) & 0x0F) | (data[7] << 4));

        return (
            MitUintToFloat(posRaw, MitPosMin, MitPosMax, 16),
            MitUintToFloat(velRaw, MitVelMin, MitVelMax, 12),
            MitUintToFloat(tqeRaw, MitTqeMin, MitTqeMax, 12),
            MitUintToFloat(kpRaw, MitKpMin, MitKpMax, 12),
            MitUintToFloat(kdRaw, MitKdMin, MitKdMax, 12)
        );
    }
}
