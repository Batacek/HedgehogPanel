namespace HedgehogPanel.Domain.Enums;

public enum NodeStatus
{
    Unknown,
    Unpaired,
    Online,
    Offline,
    Incompatible,

    /// <summary>The daemon presented a TLS key other than the one pinned for the node.</summary>
    KeyMismatch
}
