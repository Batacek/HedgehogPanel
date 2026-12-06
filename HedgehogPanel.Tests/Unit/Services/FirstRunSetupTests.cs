using System;
using System.IO;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Services;

public sealed class FirstRunSetupTests : IDisposable
{
    private const string Ip = "198.51.100.7";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "hh-setup-" + Guid.NewGuid().ToString("N"));
    private readonly TestTimeProvider _time = new();

    private string CodeFile => Path.Combine(_directory, "setup-code");

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public void BeforeBegin_NothingIsRequired()
    {
        var setup = NewSetup();

        Assert.False(setup.IsRequired);
        Assert.Equal(SetupStartOutcome.NotRequired, setup.Start(null, null, Ip).Outcome);
    }

    [Fact]
    public void Begin_WritesTheCodeOnlyItsOwnerCanRead()
    {
        var setup = NewSetup();

        setup.Begin();

        Assert.True(setup.IsRequired);
        Assert.Matches("^[A-Z2-9]{4}-[A-Z2-9]{4}$", setup.DisplayCode);
        Assert.Equal(setup.DisplayCode, File.ReadAllText(CodeFile).Trim());
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(CodeFile));
        }
    }

    [Fact]
    public void WithinTheWindow_StartsWithoutACode()
    {
        var setup = NewSetup();
        setup.Begin();

        var status = setup.Status(null);
        var start = setup.Start(null, null, Ip);

        Assert.False(status.CodeRequired);
        Assert.Equal(10 * 60, status.OpenSecondsLeft);
        Assert.Equal(SetupStartOutcome.Started, start.Outcome);
        Assert.NotNull(start.Token);
        Assert.True(setup.Status(start.Token).Yours);
    }

    [Fact]
    public void AfterTheWindow_NeedsTheCode()
    {
        var setup = NewSetup();
        setup.Begin();
        _time.Advance(TimeSpan.FromMinutes(10));

        Assert.True(setup.Status(null).CodeRequired);
        Assert.Null(setup.Status(null).OpenSecondsLeft);
        Assert.Equal(SetupStartOutcome.CodeRequired, setup.Start(null, null, Ip).Outcome);
        Assert.Equal(SetupStartOutcome.Started, setup.Start(setup.DisplayCode, null, Ip).Outcome);
    }

    [Fact]
    public void RequireCode_NeedsTheCodeFromTheStart()
    {
        var setup = NewSetup(requireCode: true);
        setup.Begin();

        Assert.True(setup.Status(null).CodeRequired);
        Assert.Null(setup.OpenUntil);
        Assert.Equal(SetupStartOutcome.CodeRequired, setup.Start(null, null, Ip).Outcome);
    }

    [Fact]
    public void TheCode_IgnoresCaseSpacesAndTheDash()
    {
        var setup = NewSetup(requireCode: true);
        setup.Begin();
        var typed = " " + setup.DisplayCode.Replace("-", " ").ToLowerInvariant() + " ";

        Assert.Equal(SetupStartOutcome.Started, setup.Start(typed, null, Ip).Outcome);
    }

    [Fact]
    public void FiveWrongCodes_ReplaceTheCode()
    {
        var setup = NewSetup(requireCode: true);
        setup.Begin();
        var original = setup.DisplayCode;

        for (var i = 1; i < FirstRunSetup.MaxWrongCodes; i++)
        {
            Assert.Equal(SetupStartOutcome.WrongCode, setup.Start("WRONG-CODE", null, Ip).Outcome);
        }

        Assert.Equal(SetupStartOutcome.CodeReplaced, setup.Start("WRONG-CODE", null, Ip).Outcome);
        Assert.NotEqual(original, setup.DisplayCode);
        Assert.Equal(setup.DisplayCode, File.ReadAllText(CodeFile).Trim());
        Assert.Equal(SetupStartOutcome.WrongCode, setup.Start(original, null, Ip).Outcome);
        Assert.Equal(SetupStartOutcome.Started, setup.Start(setup.DisplayCode, null, Ip).Outcome);
    }

    [Fact]
    public void AStartedSetup_IsReservedForItsBrowser()
    {
        var setup = NewSetup();
        setup.Begin();
        var first = setup.Start(null, null, Ip);

        var other = setup.Start(null, null, "203.0.113.9");
        var again = setup.Start(null, first.Token, Ip);

        Assert.Equal(SetupStartOutcome.InProgressElsewhere, other.Outcome);
        Assert.True(setup.Status(null).InProgressElsewhere);
        Assert.Equal(SetupStartOutcome.Started, again.Outcome);
        Assert.Equal(first.Token, again.Token);
    }

    [Fact]
    public void AnIdleReservation_CanBeTakenOver()
    {
        var setup = NewSetup(requireCode: true);
        setup.Begin();
        var first = setup.Start(setup.DisplayCode, null, Ip);
        _time.Advance(TimeSpan.FromMinutes(10));

        var other = setup.Start(setup.DisplayCode, null, "203.0.113.9");

        Assert.Equal(SetupStartOutcome.Started, other.Outcome);
        Assert.False(setup.Holds(first.Token));
    }

    [Fact]
    public void Activity_KeepsTheReservation()
    {
        var setup = NewSetup(requireCode: true);
        setup.Begin();
        var first = setup.Start(setup.DisplayCode, null, Ip);

        _time.Advance(TimeSpan.FromMinutes(9));
        Assert.True(setup.Holds(first.Token));
        _time.Advance(TimeSpan.FromMinutes(9));

        Assert.True(setup.Holds(first.Token));
        Assert.Equal(SetupStartOutcome.InProgressElsewhere, setup.Start(setup.DisplayCode, null, "203.0.113.9").Outcome);
    }

    [Fact]
    public void Finish_OnlyByTheHolder_ClosesTheSetupAndRemovesTheCode()
    {
        var setup = NewSetup();
        setup.Begin();
        var first = setup.Start(null, null, Ip);

        Assert.False(setup.Finish("someone-else"));
        Assert.True(setup.Finish(first.Token));

        Assert.False(setup.IsRequired);
        Assert.False(File.Exists(CodeFile));
        Assert.Equal(SetupStartOutcome.NotRequired, setup.Start(null, null, Ip).Outcome);
    }

    [Fact]
    public void NotRequired_RemovesACodeLeftFromAnEarlierRun()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(CodeFile, "OLDC-ODE1");
        var setup = NewSetup();

        setup.NotRequired();

        Assert.False(File.Exists(CodeFile));
    }

    private FirstRunSetup NewSetup(bool requireCode = false)
    {
        var config = new HedgehogConfig();
        config.Setup.RequireCode = requireCode;
        config.Setup.CodeFile = CodeFile;
        return new FirstRunSetup(config, _time);
    }
}
