namespace LS_Ethercat.L7NHServo;

public enum DriveState
{
    Unknown,
    NotReadyToSwitchOn,
    SwitchOnDisabled,
    ReadyToSwitchOn,
    SwitchedOn,
    OperationEnabled,
    QuickStopActive,
    FaultReactionActive,
    Fault
}

public enum OperationMode : sbyte
{
    CyclicSynchronousPosition = 8
}

public static class ObjectIndex
{
    public const ushort ModesOfOperation = 0x6060;
    public const ushort ErrorCode = 0x603F;
}

public class ServoStatus
{
    public DriveState State { get; set; }
    public ushort Statusword { get; set; }
    public ushort ErrorCode { get; set; }
    public int CurrentPosition { get; set; }
    public int CurrentVelocity { get; set; }
    public int TargetPosition { get; set; }
    public bool IsReadyToSwitchOn { get; set; }
    public bool IsSwitchedOn { get; set; }
    public bool IsOperationEnabled { get; set; }
    public bool IsFault { get; set; }
    public bool IsWarning { get; set; }
    public bool IsVoltageEnabled { get; set; }
    public bool IsQuickStop { get; set; }
    public bool IsSwitchOnDisabled { get; set; }
    public bool IsRemote { get; set; }
    public bool IsTargetReached { get; set; }
    public bool IsInternalLimitActive { get; set; }
    public bool IsOpModeSpecific { get; set; }
    public bool IsAbsPositionValid { get; set; }
    public bool IsProcedureBusy { get; set; }
    public DateTime LastUpdate { get; set; }
}