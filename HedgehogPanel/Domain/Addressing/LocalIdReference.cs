using System;

namespace HedgehogPanel.Domain.Addressing;

/// <summary>One part of an address: a local number (<c>22</c>) or a DNS-style label (<c>db1</c>).</summary>
public readonly record struct AddressPart
{
    public byte? Number { get; }
    public string? Label { get; }

    private AddressPart(byte? number, string? label)
    {
        Number = number;
        Label = label;
    }

    public static AddressPart Of(byte number) =>
        LocalId.IsValid(number) ? new(number, null) : throw new ArgumentOutOfRangeException(nameof(number));

    public static AddressPart Of(string label) =>
        LocalDn.IsValid(label) ? new(null, label) : throw new ArgumentException("Not a valid label.", nameof(label));

    public override string ToString() => Number?.ToString() ?? Label ?? string.Empty;
}

/// <summary>
/// One reading of an address such as <c>1.22.3</c> or <c>web.db1.alice</c>: whose list to look
/// in, which server there, and which service on it.
/// </summary>
/// <param name="User">The user whose numbers or labels to use; null for the signed-in user.</param>
/// <param name="Server">The server in that user's list.</param>
/// <param name="Service">The service on that server; null for the server itself.</param>
public sealed record LocalIdReference(AddressPart? User, AddressPart Server, AddressPart? Service);
