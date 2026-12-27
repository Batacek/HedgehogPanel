using System;
using System.Collections.Generic;

namespace HedgehogPanel.Application.Services;

/// <summary>
/// How long a client has to wait after wrong codes of an authenticator app. Whoever types one knows
/// the password, so nothing else is in the way.
/// </summary>
/// <remarks>
/// <para>At any time three of a million codes are right. A limit that starts afresh every few minutes
/// would allow enough guesses in a year to make one of them likely. Here failures count for 30 days,
/// and from the fifth on each doubles the wait: a minute, two, four, up to a day. That leaves some 380
/// guesses in the first year, one chance in about 880.</para>
/// <para>They count for the account, whatever address they come from. Browsers and addresses the
/// account knows have an allowance of their own, so that somebody who only has the password can use up
/// the one for everybody else, but not keep the owner out. Recovery codes cannot be guessed and are
/// not limited here, so they always get the owner in.</para>
/// </remarks>
public static class WrongCodeLimit
{
    /// <summary>The allowance of all clients the account does not know, together.</summary>
    public const string Others = "others";

    private const string BrowserPrefix = "browser:";
    private const string AddressPrefix = "address:";

    /// <summary>Wrong codes without a wait: mistyped, or typed as the next one appeared.</summary>
    public const int FreeFailures = 4;

    public static readonly TimeSpan FirstWait = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan LongestWait = TimeSpan.FromDays(1);

    /// <summary>
    /// How long a wrong code counts. Much longer than <see cref="LongestWait"/>, or pausing would pay.
    /// </summary>
    public static readonly TimeSpan CountsFor = TimeSpan.FromDays(30);

    /// <summary>
    /// A right code makes up for the wrong ones the same client typed this shortly before it, and for
    /// no others: with every sign-in of the owner, a guesser would otherwise start afresh.
    /// </summary>
    public static readonly TimeSpan ForgivenWithin = TimeSpan.FromMinutes(15);

    /// <summary>How long to wait after the last of <paramref name="failures"/> wrong codes.</summary>
    public static TimeSpan WaitAfter(int failures)
    {
        if (failures <= FreeFailures) return TimeSpan.Zero;
        var minutes = FirstWait.TotalMinutes * Math.Pow(2, failures - FreeFailures - 1);
        return minutes >= LongestWait.TotalMinutes ? LongestWait : TimeSpan.FromMinutes(minutes);
    }

    /// <summary>
    /// The allowances a client may use, one after the other. The last one is there for everybody, so
    /// being known never makes it worse.
    /// </summary>
    /// <param name="browser">The browser, when the account signed in in it lately.</param>
    /// <param name="knownAddress">Whether the account signed in from the address lately.</param>
    /// <param name="client">The address as <see cref="HedgehogPanel.Infrastructure.Security.ClientNetwork"/> writes it.</param>
    public static IReadOnlyList<string> AllowancesOf(Guid? browser, bool knownAddress, string client)
    {
        var allowances = new List<string>(3);
        if (browser is { } id) allowances.Add(BrowserPrefix + id.ToString("N"));
        if (knownAddress) allowances.Add(AddressPrefix + client);
        allowances.Add(Others);
        return allowances;
    }

    /// <summary>What kind of client an allowance is for, in words for the audit log.</summary>
    public static string Describe(string? allowance) =>
        allowance is null ? "any client"
        : allowance.StartsWith(BrowserPrefix, StringComparison.Ordinal) ? "known browser"
        : allowance.StartsWith(AddressPrefix, StringComparison.Ordinal) ? "known address"
        : "unknown client";
}
