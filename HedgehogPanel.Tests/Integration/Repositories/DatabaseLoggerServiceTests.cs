using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Application.Persistence;
using HedgehogPanel.Infrastructure.Logging;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Npgsql;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Repositories;

/// <summary>That an event reaches the audit log whatever text it carries, and that a failure to store one is reported.</summary>
[Collection("IntegrationTests")]
public class DatabaseLoggerServiceTests
{
    private readonly PostgreSqlFixture _db;

    public DatabaseLoggerServiceTests(PostgreSqlFixture db)
    {
        _db = db;
    }

    [Fact]
    public async Task ControlCharactersAnywhere_AreWrittenOut_AndTheEventIsStored()
    {
        var stored = await StoreAsync(new SecurityEvent("Test.Control\0", null, null, "203.0.113.9\0", "agent\0 \r\n\u001b[31m", true, new
        {
            username = "nul\0",
            nested = new { deeper = new object[] { "a\0b", new Dictionary<string, object?> { ["key\0"] = "line\r\nbreak", ["none"] = null } } },
            letter = '\0',
            count = 3,
            ok = true
        }));

        Assert.Equal("Test.Control\\u0000", stored.EventType);
        Assert.Equal("203.0.113.9\\u0000", stored.IpAddress);
        Assert.Equal("agent\\u0000 \\r\\n\\u001b[31m", stored.UserAgent);
        Assert.Equal("nul\\u0000", stored.Metadata.GetProperty("username").GetString());
        var list = stored.Metadata.GetProperty("nested").GetProperty("deeper");
        Assert.Equal("a\\u0000b", list[0].GetString());
        Assert.Equal("line\\r\\nbreak", list[1].GetProperty("key\\u0000").GetString());
        Assert.Equal(JsonValueKind.Null, list[1].GetProperty("none").ValueKind);
        Assert.Equal("\\u0000", stored.Metadata.GetProperty("letter").GetString());
        Assert.Equal(3, stored.Metadata.GetProperty("count").GetInt32());
        Assert.True(stored.Metadata.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task OrdinaryText_IsStoredAsItIs()
    {
        const string name = "P\u0159\u00ed\u0161 \U0001f994 O'Brien <img src=x onerror=alert(1)> \\u0000";

        var stored = await StoreAsync(new SecurityEvent("Test.Plain", null, null, "2001:db8::1", "Mozilla/5.0 " + name, false, new { name }));

        Assert.Equal("Mozilla/5.0 " + name, stored.UserAgent);
        Assert.Equal(name, stored.Metadata.GetProperty("name").GetString());
        Assert.Equal("2001:db8::1", stored.IpAddress);
    }

    [Fact]
    public async Task OverlongValues_AreCutToWhatTheirColumnsHold()
    {
        // Text that does not compress, or the index on the username would take it.
        var random = new Random(1);
        var username = new string(Enumerable.Range(0, 5000).Select(_ => (char)random.Next(0x4e00, 0x9fff)).ToArray());

        var stored = await StoreAsync(new SecurityEvent(new string('E', 101), null, null, new string('1', 46), new string('a', 20_000), true,
            new { username, exact = new string('x', 512), split = new string('y', 510) + "\U0001f994\U0001f994" }));

        Assert.Equal(new string('E', 99) + "…", stored.EventType);
        Assert.Equal(new string('1', 44) + "…", stored.IpAddress);
        Assert.Equal(20_000, stored.UserAgent!.Length); // text without a limit
        Assert.Equal(username[..511] + "…", stored.Metadata.GetProperty("username").GetString());
        Assert.Equal(new string('x', 512), stored.Metadata.GetProperty("exact").GetString());
        Assert.Equal(new string('y', 510) + "…", stored.Metadata.GetProperty("split").GetString()); // never half an emoji
    }

    [Fact]
    public async Task HalfOfATwoUnitCharacter_IsReplaced()
    {
        var stored = await StoreAsync(new SecurityEvent("Test.Surrogate", null, null, "203.0.113.9", "agent\ud83e", true, new { name = "x\ud800y" }));

        Assert.Equal("agent\ufffd", stored.UserAgent);
        Assert.Equal("x\ufffdy", stored.Metadata.GetProperty("name").GetString());
    }

    [Fact]
    public async Task MetadataThatIsNoJson_CostsTheDetails_NotTheEvent()
    {
        var circular = new Dictionary<string, object> { ["secret"] = "hunter2" };
        circular["self"] = circular;

        var (stored, log) = await StoreWithLogAsync(new SecurityEvent("Test.Circular", null, null, "203.0.113.9", null, true, circular));

        Assert.Equal(JsonValueKind.Object, stored.Metadata.ValueKind);
        Assert.Empty(stored.Metadata.EnumerateObject());
        Assert.Null(stored.UserAgent);
        var line = Assert.Single(log);
        Assert.Contains("Test.Circular", line);
        Assert.Contains("without its details", line);
        Assert.DoesNotContain("hunter2", line);

        var numbers = await StoreAsync(new SecurityEvent("Test.Numbers", null, null, "203.0.113.9", null, true, new { ratio = double.NaN }));
        Assert.Equal("NaN", numbers.Metadata.GetProperty("ratio").GetString());
    }

    [Fact]
    public async Task AnEventTheDatabaseRefuses_IsReportedInTheLog_WithoutItsContent()
    {
        await _db.CleanDatabaseAsync();
        var refusing = new NpgsqlConnectionStringBuilder(_db.ConnectionString) { Options = "-c default_transaction_read_only=on" };

        var log = await LogOfAsync(service => service.LogSecurityEventAsync(
            new SecurityEvent("Test.Refused", null, null, "203.0.113.9", "agent-of-someone", true, new { username = "someone-private" })),
            new EndpointTestConnectionFactory(refusing.ConnectionString));

        var line = Assert.Single(log);
        Assert.Contains("Test.Refused", line);
        Assert.Contains("could not be stored", line);
        Assert.Contains(PostgresErrorCodes.ReadOnlySqlTransaction, line);
        Assert.DoesNotContain("someone", line);
        Assert.DoesNotContain("203.0.113.9", line);
        await using var conn = new NpgsqlConnection(_db.ConnectionString);
        await conn.OpenAsync();
        await using var count = new NpgsqlCommand("SELECT count(*) FROM user_security_events", conn);
        Assert.Equal(0L, await count.ExecuteScalarAsync());
    }

    [Fact]
    public async Task ADatabaseThatCannotBeReached_IsReportedOnce_AndDoesNotThrow()
    {
        // The text of an exception can hold anything, so only its type is logged.
        var log = await LogOfAsync(service => service.LogSecurityEventAsync(
            new SecurityEvent("Test.Unreachable", null, null, "203.0.113.9", null, false, new { username = "someone-private" })),
            new FailingConnectionFactory("no connection for someone-private"));

        var line = Assert.Single(log);
        Assert.Contains("Test.Unreachable", line);
        Assert.Contains(nameof(InvalidOperationException), line);
        Assert.DoesNotContain("someone-private", line);
    }

    private sealed record StoredEvent(string EventType, string IpAddress, string? UserAgent, JsonElement Metadata);

    private async Task<StoredEvent> StoreAsync(SecurityEvent securityEvent)
    {
        var (stored, log) = await StoreWithLogAsync(securityEvent);
        Assert.Empty(log);
        return stored;
    }

    private async Task<(StoredEvent Stored, IReadOnlyList<string> Log)> StoreWithLogAsync(SecurityEvent securityEvent)
    {
        await _db.CleanDatabaseAsync();
        var log = await LogOfAsync(service => service.LogSecurityEventAsync(securityEvent), new EndpointTestConnectionFactory(_db.ConnectionString));

        await using var conn = new NpgsqlConnection(_db.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT event_type, ip_address, user_agent, metadata::text FROM user_security_events", conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync(), "The event was not stored. " + string.Join(" ", log));
        var stored = new StoredEvent(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
            JsonDocument.Parse(reader.GetString(3)).RootElement.Clone());
        Assert.False(await reader.ReadAsync());
        return (stored, log);
    }

    /// <summary>What the service writes to the ordinary log meanwhile, exceptions included.</summary>
    private static async Task<IReadOnlyList<string>> LogOfAsync(Func<DatabaseLoggerService, Task> use, IDbConnectionFactory connections)
    {
        var sink = new CollectingSink();
        var previous = Log.Logger;
        using var logger = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        DatabaseLoggerService service;
        Log.Logger = logger;
        try
        {
            service = new DatabaseLoggerService(connections);
        }
        finally
        {
            Log.Logger = previous;
        }

        await use(service);
        return sink.Lines;
    }

    private sealed class CollectingSink : ILogEventSink
    {
        public List<string> Lines { get; } = new();

        public void Emit(LogEvent logEvent)
        {
            var line = new StringWriter();
            logEvent.RenderMessage(line);
            line.Write(logEvent.Exception);
            Lines.Add(line.ToString());
        }
    }

    private sealed class FailingConnectionFactory(string message) : IDbConnectionFactory
    {
        public IDbConnection CreateConnection() => throw new InvalidOperationException(message);

        public ValueTask<IDbConnection> CreateConnectionAsync(CancellationToken cancellationToken = default) => throw new InvalidOperationException(message);
    }
}
