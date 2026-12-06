namespace HedgehogPanel.Domain.Addressing;

/// <summary>
/// The short number a user, server or service gets for addresses such as <c>1.22.3</c>. It fits
/// in one byte. 0 and 255 are reserved, as in IPv4: 0 stands for "the whole server" in place of
/// a service, and neither is ever given out.
/// </summary>
public static class LocalId
{
    public const byte Min = 1;
    public const byte Max = 254;

    /// <summary>The placeholder for "no service": <c>1.22.0</c> is server 22 of user 1 itself.</summary>
    public const byte Placeholder = 0;

    public static bool IsValid(int value) => value is >= Min and <= Max;
}
