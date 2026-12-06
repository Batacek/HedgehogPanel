using System.Collections.Generic;
using System.IO;
using HedgehogPanel.Infrastructure.Logging;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Display;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Logging;

public class ControlCharacterEnricherTests
{
    [Fact]
    public void ALineBreakInAValue_CannotStartAForgedLogLine()
    {
        var line = Render("Failed to authenticate user {Username} from {IP}.",
            "admin\r\n2026-12-01 12:00:00.000 [Information] User admin authenticated successfully", "203.0.113.5");

        Assert.DoesNotContain("\n", line);
        Assert.DoesNotContain("\r", line);
        Assert.Contains("admin\\r\\n2026-12-01", line);
    }

    [Fact]
    public void OtherControlCharacters_AreEscapedVisibly()
    {
        var line = Render("User-Agent {UserAgent}", "curl\u001b[31m\u2028x\t");

        Assert.Equal("User-Agent curl\\u001b[31m\\u2028x\\t", line);
    }

    [Fact]
    public void OrdinaryValues_AreLeftAlone()
    {
        Assert.Equal("User jána.novák from 2001:db8::1", Render("User {Username} from {IP}", "jána.novák", "2001:db8::1"));
    }

    [Fact]
    public void NonTextValues_AreLeftAlone()
    {
        Assert.Equal("Count 42", Render("Count {Count}", 42));
    }

    [Fact]
    public void ALineBreakInsideAStructuredValue_CannotStartAForgedLogLine()
    {
        // Audit events log their metadata as an object, with values from requests inside it.
        var text = Render("Security Event: {EventType}, Metadata: {@Metadata}", "Daemon.AuthorityAdded",
            new { name = "office\n2026-12-06 [Information] forged", path = "/api\r\nx" });

        Assert.DoesNotContain('\n', text);
        Assert.DoesNotContain('\r', text);
        Assert.Contains("office\\n2026-12-06", text);
    }

    [Fact]
    public void ALineBreakInsideACollection_CannotStartAForgedLogLine()
    {
        var text = Render("Hosts {Hosts}", (object)new[] { "a\nforged", "b" });

        Assert.DoesNotContain('\n', text);
    }

    private static string Render(string template, params object[] values)
    {
        var sink = new CollectingSink();
        using (var logger = new LoggerConfiguration().Enrich.With<ControlCharacterEnricher>().WriteTo.Sink(sink).CreateLogger())
        {
            logger.Information(template, values);
        }

        var writer = new StringWriter();
        new MessageTemplateTextFormatter("{Message:lj}").Format(sink.Events[0], writer);
        return writer.ToString();
    }

    private sealed class CollectingSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = new();

        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }
}
