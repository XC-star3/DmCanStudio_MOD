using DmCanStudio.Contracts;
using HighTorqueMotorPlugin.Protocol;

namespace HighTorqueMotorPlugin.Services;

public enum CalibrationPhase
{
    Idle,
    Preparing,
    Running,
    Saving,
    Completed,
    Faulted,
    Cancelled,
    TimedOut
}

public enum CalibrationStepOutcome
{
    Pending,
    Running,
    Completed,
    Faulted,
    TimedOut
}

public sealed record CalibrationStateSnapshot(
    bool IsRunning,
    byte MotorId,
    MotorMode? ActiveMode,
    CalibrationPhase Phase,
    byte Progress,
    byte? FaultCode,
    int StepIndex,
    int TotalSteps,
    PanelText Message)
{
    public static readonly CalibrationStateSnapshot Idle = new(
        IsRunning: false,
        MotorId: 0,
        ActiveMode: null,
        Phase: CalibrationPhase.Idle,
        Progress: 0,
        FaultCode: null,
        StepIndex: 0,
        TotalSteps: 0,
        Message: new("Idle", "空闲"));
}

/// <summary>
/// Pure, deterministic state machine tracking a single HighTorque motor calibration step
/// based on ModeFaultNum (0x0A) feedback frames.
/// </summary>
public sealed class CalibrationStepTracker
{
    public MotorMode TargetMode { get; }
    public TimeSpan EnterTimeout { get; }
    public TimeSpan TotalTimeout { get; }

    public bool HasEnteredTargetMode { get; private set; }
    public byte LastProgress { get; private set; }
    public byte? LastFaultCode { get; private set; }
    public MotorMode? LastMode { get; private set; }
    public CalibrationStepOutcome Outcome { get; private set; } = CalibrationStepOutcome.Pending;

    public CalibrationStepTracker(MotorMode targetMode, TimeSpan? enterTimeout = null, TimeSpan? totalTimeout = null)
    {
        if (!IsCalibrationMode(targetMode))
            throw new ArgumentOutOfRangeException(nameof(targetMode), targetMode, "Invalid calibration mode.");
        TargetMode = targetMode;
        EnterTimeout = enterTimeout ?? TimeSpan.FromSeconds(5);
        TotalTimeout = totalTimeout ?? TimeSpan.FromSeconds(45);
    }

    public static bool IsCalibrationMode(MotorMode mode) => mode is
        MotorMode.CalibCurZero or MotorMode.MeasEncIn or MotorMode.MeasEncOut
        or MotorMode.MeasRes or MotorMode.MeasInd or MotorMode.MeasKv;

    public static readonly MotorMode[] FullCalibrationSequence =
    [
        MotorMode.MeasRes,
        MotorMode.MeasInd,
        MotorMode.MeasEncIn
    ];

    public CalibrationStepOutcome Observe(byte? modeByte, byte? faultCode, byte? progress, TimeSpan elapsed)
    {
        if (Outcome is CalibrationStepOutcome.Completed or CalibrationStepOutcome.Faulted or CalibrationStepOutcome.TimedOut)
            return Outcome;

        if (faultCode is > 0 || modeByte == (byte)MotorMode.Fault)
        {
            LastFaultCode = faultCode is > 0 ? faultCode : (byte)MotorError.Drv;
            if (modeByte.HasValue) LastMode = (MotorMode)modeByte.Value;
            Outcome = CalibrationStepOutcome.Faulted;
            return Outcome;
        }

        if (modeByte.HasValue)
        {
            LastMode = (MotorMode)modeByte.Value;
            if (modeByte.Value == (byte)TargetMode || modeByte.Value == (byte)MotorMode.Enabling)
            {
                HasEnteredTargetMode = true;
                if (progress.HasValue) LastProgress = progress.Value;
                if (elapsed >= TotalTimeout)
                {
                    Outcome = CalibrationStepOutcome.TimedOut;
                    return Outcome;
                }
                Outcome = CalibrationStepOutcome.Running;
                return Outcome;
            }

            if (HasEnteredTargetMode && (modeByte.Value == (byte)MotorMode.Stop || modeByte.Value == (byte)MotorMode.Null))
            {
                LastProgress = 100;
                Outcome = CalibrationStepOutcome.Completed;
                return Outcome;
            }
        }

        if (!HasEnteredTargetMode && elapsed >= EnterTimeout)
        {
            Outcome = CalibrationStepOutcome.TimedOut;
            return Outcome;
        }

        if (elapsed >= TotalTimeout)
        {
            Outcome = CalibrationStepOutcome.TimedOut;
            return Outcome;
        }

        Outcome = HasEnteredTargetMode ? CalibrationStepOutcome.Running : CalibrationStepOutcome.Pending;
        return Outcome;
    }
}
