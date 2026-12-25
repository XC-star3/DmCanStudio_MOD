using DmCanStudio.Contracts;

namespace HighTorqueMotorPlugin.Protocol;

/// <summary>
/// Data encoding format encoded in CAN ID bits [17:16].
/// Matches vendor/motor_can_h730/src/convert/convert.h (data_type_t).
/// </summary>
public enum HighTorqueDataType : byte
{
    TInt16NoHdr = 0,
    TInt16 = 1,
    TInt32 = 2,
    TFloat = 3
}

/// <summary>
/// Position / velocity / acceleration display &amp; input unit.
/// </summary>
public enum HighTorqueUnit
{
    Turns,
    Radians,
    Degrees
}

/// <summary>
/// Frame format selection for TX frames.
/// </summary>
public enum HighTorqueFrameFormat
{
    Auto,
    CanFd,
    CanFdBrs,
    ClassicCan
}

/// <summary>
/// Motor control mode byte (data[0] for TX frames).
/// Matches vendor/motor_can_h730/src/motor/motor.h and ht_motor_debug_pro controller.py.
/// </summary>
public enum MotorMode : byte
{
    Null = 0x00,
    Stop = 0x01,
    Cmd = 0x02,
    System = 0x03,
    Fault = 0x04,
    Enabling = 0x05,
    CalibCurZero = 0x06,
    MeasEncIn = 0x07,
    MeasEncOut = 0x08,
    MeasRes = 0x09,
    MeasInd = 0x0A,
    MeasKv = 0x0B,
    ForcePos = 0x15,
    ForceVel = 0x16,
    Pwm = 0x17,
    Brake = 0x18,
    Volt = 0x19,
    Cur = 0x1A,
    Tqe = 0x1B,
    Vel = 0x1C,
    Pos = 0x1D,
    VelAcc = 0x1E,
    PosVelTqe = 0x1F,
    PosVelAcc = 0x20,
    PosVelTqeKpKd = 0x21
}

/// <summary>
/// Motor query / response code byte (data[1] for TX, data[0] for RX).
/// Matches vendor/motor_can_h730/src/motor/motor.h and ht_motor_debug_pro controller.py.
/// </summary>
public enum MotorQuery : byte
{
    Null = 0x00,
    Scan = 0x01,
    Cmd = 0x02,
    System = 0x03,
    FwVersion = 0x04,
    HwVersion = 0x05,
    MechVersion = 0x06,
    Model = 0x07,
    ModeFaultNum = 0x0A,
    ModeFaultPosVelTqe = 0x0B,
    ModeFaultTempPosVelTqe = 0x0C,
    ModeFaultCdCq = 0x0D,
    FaultPosVelTqe = 0x0E,
    VbusTmosTmotor = 0x0F,
    ModeFaultTempPosVelTqeBr = 0x10
}

/// <summary>
/// Sub-commands under MotorMode.System (0x03).
/// Matches vendor/motor_can_h730/src/hightorque_can/hightorque_can.c and controller.py.
/// </summary>
public enum MotorModeSystem : byte
{
    Reset = 0x01,
    ConfigWrite = 0x02,
    PosReset = 0x03,
    IdSet = 0x04,
    TimedReturn = 0x05
}

/// <summary>
/// Motor fault codes from ht_motor_debug_pro MotorError.
/// </summary>
public enum MotorError : byte
{
    Null = 0,
    EncCaliIn = 1,
    EncCaliOut = 2,
    NoCali = 3,
    CurCali = 4,
    DrvCali = 5,
    Drv = 6,
    PwmCycleOverrun = 7,
    TimingViolation = 8,
    AdcTimeOut = 9,
    VoltOver = 10,
    VoltUnder = 11,
    TempMosOver = 12,
    TempMotorOver = 13,
    TimeOut = 14,
    PosOver = 15
}

/// <summary>
/// Parameter tree node value types from ht_motor_debug_pro tree.py (MotorTree).
/// </summary>
public enum MotorTreeType : byte
{
    Error = 0,
    Null = 1,
    Bool = 2,
    Int8 = 3,
    Int16 = 4,
    Int32 = 5,
    Int64 = 6,
    UInt8 = 7,
    UInt16 = 8,
    UInt32 = 9,
    UInt64 = 10,
    Float = 11,
    Double = 12,
    String = 13,
    Struct = 14
}

public static class MotorErrorInfo
{
    public static PanelText Describe(byte code) => code switch
    {
        (byte)MotorError.Null => new("No Error", "无错误"),
        (byte)MotorError.EncCaliIn => new("ENC_CALI_IN: Input encoder calibration failed", "输入端编码器校准失败"),
        (byte)MotorError.EncCaliOut => new("ENC_CALI_OUT: Output encoder calibration failed", "输出端编码器校准失败"),
        (byte)MotorError.NoCali => new("NO_CALI: Motor not calibrated", "未进行校准"),
        (byte)MotorError.CurCali => new("CUR_CALI: Current calibration failed", "电流校准失败"),
        (byte)MotorError.DrvCali => new("DRV_CALI: Driver calibration failed", "驱动校准失败"),
        (byte)MotorError.Drv => new("DRV: Driver fault", "驱动故障"),
        (byte)MotorError.PwmCycleOverrun => new("PWM_CYCLE_OVERRUN: PWM duty too high", "PWM 占空比过高"),
        (byte)MotorError.TimingViolation => new("TIMING_VIOLATION: Main loop overrun (>4ms)", "主循环运行超时（超过 4ms）"),
        (byte)MotorError.AdcTimeOut => new("ADC_TIME_OUT: ADC conversion timeout", "ADC 转换超时"),
        (byte)MotorError.VoltOver => new("VOLT_OVER: Over-voltage", "电压过高"),
        (byte)MotorError.VoltUnder => new("VOLT_UNDER: Under-voltage", "电压过低"),
        (byte)MotorError.TempMosOver => new("TEMP_MOS_OVER: MOS over-temperature", "MOS 管温度过高"),
        (byte)MotorError.TempMotorOver => new("TEMP_MOTOR_OVER: Motor over-temperature", "电机温度过高"),
        (byte)MotorError.TimeOut => new("TIME_OUT: Communication timeout", "通信超时"),
        (byte)MotorError.PosOver => new("POS_OVER: Position limit exceeded (unused)", "位置超限（暂未使用）"),
        _ => new($"Unknown fault ({code})", $"未知错误（错误码: {code}）")
    };

    public static PanelText DescribeMode(byte mode) => mode switch
    {
        (byte)MotorMode.Null => new("NULL", "空模式"),
        (byte)MotorMode.Stop => new("STOP", "停止"),
        (byte)MotorMode.Cmd => new("CMD", "命令行"),
        (byte)MotorMode.System => new("SYSTEM", "系统命令"),
        (byte)MotorMode.Fault => new("FAULT", "故障"),
        (byte)MotorMode.Enabling => new("ENABING", "使能中"),
        (byte)MotorMode.CalibCurZero => new("CALIB_CUR_ZERO", "电流零偏校准"),
        (byte)MotorMode.MeasEncIn => new("MEAS_ENC_IN", "输入端编码器校准"),
        (byte)MotorMode.MeasEncOut => new("MEAS_ENC_OUT", "输出端编码器校准"),
        (byte)MotorMode.MeasRes => new("MEAS_RES", "测量电阻"),
        (byte)MotorMode.MeasInd => new("MEAS_IND", "测量电感"),
        (byte)MotorMode.MeasKv => new("MEAS_KV", "测量 KV"),
        (byte)MotorMode.ForcePos => new("FORCE_POS", "强拖位置"),
        (byte)MotorMode.ForceVel => new("FORCE_VEL", "强拖速度"),
        (byte)MotorMode.Pwm => new("PWM", "PWM 占空比"),
        (byte)MotorMode.Brake => new("BRAKE", "刹车"),
        (byte)MotorMode.Volt => new("VOLT", "DQ 电压"),
        (byte)MotorMode.Cur => new("CUR", "DQ 电流"),
        (byte)MotorMode.Tqe => new("TQE", "力矩"),
        (byte)MotorMode.Vel => new("VEL", "速度"),
        (byte)MotorMode.Pos => new("POS", "位置"),
        (byte)MotorMode.VelAcc => new("VEL_ACC", "速度+加速度"),
        (byte)MotorMode.PosVelTqe => new("POS_VEL_TQE", "位置+速度+力矩"),
        (byte)MotorMode.PosVelAcc => new("POS_VEL_ACC", "梯形位置"),
        (byte)MotorMode.PosVelTqeKpKd => new("MIT", "MIT 运控"),
        _ => new($"Mode 0x{mode:X2}", $"模式 0x{mode:X2}")
    };
}
