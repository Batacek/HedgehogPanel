using System;
using System.IO;
using Npgsql;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HedgehogPanel.Application.Persistence;
using HedgehogPanel.Application.Contracts.Logging;
using System.Data;
using System.Threading.Tasks;

namespace HedgehogPanel.Infrastructure.Logging;

/// <summary>
/// Stores security events in the database. An event must not be lost because of the text in it,
/// which may come from a client, so the text is made storable here, whoever records the event:
/// control characters are written out, because PostgreSQL has no way to store a NUL, and long
/// text is cut to what its column, or the index on it, can hold.
/// </summary>
public class DatabaseLoggerService : ILoggerService
{
    private const int MaxEventTypeLength = 100;
    private const int MaxIpAddressLength = 45;

    // For each text in the metadata, twice what the audit log shows. The username there is indexed,
    // and PostgreSQL refuses a row whose index entry is over about 2700 bytes.
    private const int MaxMetadataTextLength = 512;

    private static readonly JsonSerializerOptions MetadataOptions = new()
    {
        // NaN and the infinities are not numbers in JSON; without this they fail the whole event.
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    private readonly IDbConnectionFactory _connectionFactory;

    // Writes to the log file only, so reporting an event that could not be stored cannot come back here.
    private readonly FileLoggerService _log = new(typeof(DatabaseLoggerService));

    public DatabaseLoggerService(IDbConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
    }

    public void Debug(string message, params object[] args) { }
    public void Information(string message, params object[] args) { }
    public void Warning(string message, params object[] args) { }
    public void Warning(Exception ex, string message, params object[] args) { }
    public void Error(string message, params object[] args) { }
    public void Error(Exception ex, string message, params object[] args) { }
    public void Fatal(string message, params object[] args) { }
    public void Fatal(Exception ex, string message, params object[] args) { }

    public async Task LogSecurityEventAsync(SecurityEvent securityEvent)
    {
        try
        {
            using var conn = await _connectionFactory.CreateConnectionAsync();
            if (conn is not NpgsqlConnection npgsqlConn)
            {
                throw new InvalidOperationException("Expected NpgsqlConnection");
            }

            const string sql = @"
                INSERT INTO user_security_events (
                    id, user_id, actor_user_id, event_type, occurred_at_utc, 
                    ip_address, user_agent, success, metadata
                ) VALUES (
                    @id, @user_id, @actor_user_id, @event_type, @occurred_at_utc, 
                    @ip_address, @user_agent, @success, @metadata::jsonb
                )";

            await using var cmd = new NpgsqlCommand(sql, npgsqlConn);
            cmd.Parameters.AddWithValue("@id", Guid.NewGuid());
            cmd.Parameters.AddWithValue("@user_id", (object?)securityEvent.UserId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@actor_user_id", (object?)securityEvent.ActorUserId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@event_type", Storable(securityEvent.EventType, MaxEventTypeLength));
            cmd.Parameters.AddWithValue("@occurred_at_utc", DateTime.UtcNow);
            cmd.Parameters.AddWithValue("@ip_address", Storable(securityEvent.IpAddress, MaxIpAddressLength));
            cmd.Parameters.AddWithValue("@user_agent",
                securityEvent.UserAgent == null ? DBNull.Value : Storable(securityEvent.UserAgent));
            cmd.Parameters.AddWithValue("@success", securityEvent.Success);
            cmd.Parameters.AddWithValue("@metadata", MetadataJson(securityEvent));

            await cmd.ExecuteNonQueryAsync();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to log security event to database: {ex.Message}");
            // Only what kind of event and failure it was: the exception may quote the event itself.
            _log.Error("The security event {EventType} could not be stored in the database ({Failure}).",
                securityEvent.EventType, Describe(ex));
        }
    }

    /// <summary>The metadata as JSON the database can store, or an empty object when it cannot be written as JSON at all.</summary>
    private string MetadataJson(SecurityEvent securityEvent)
    {
        if (securityEvent.Metadata == null) return "{}";

        try
        {
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                WriteStorable(writer, JsonSerializer.SerializeToElement(securityEvent.Metadata, MetadataOptions));
            }

            return Encoding.UTF8.GetString(buffer.ToArray());
        }
        catch (Exception ex)
        {
            // The event itself is worth more than its details.
            _log.Error("The security event {EventType} is stored without its details, which could not be written as JSON ({Failure}).",
                securityEvent.EventType, Describe(ex));
            return "{}";
        }
    }

    private static void WriteStorable(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject())
                {
                    writer.WritePropertyName(Storable(property.Name, MaxMetadataTextLength));
                    WriteStorable(writer, property.Value);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray()) WriteStorable(writer, item);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(Storable(element.GetString()!, MaxMetadataTextLength));
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    /// <summary>
    /// The text without what the database refuses: control characters are written out as in the
    /// log file, half of a two-unit character becomes the replacement character, and text over
    /// <paramref name="maxLength"/> is cut and ends with an ellipsis.
    /// </summary>
    private static string Storable(string text, int maxLength = int.MaxValue)
    {
        var storable = new StringBuilder();
        foreach (var rune in ControlCharacterEnricher.Escape(text).EnumerateRunes())
        {
            storable.Append(rune.ToString());
            if (storable.Length <= maxLength) continue;

            // One too many: drop whole characters until the ellipsis fits.
            while (storable.Length > maxLength - 1)
                storable.Length -= char.IsLowSurrogate(storable[^1]) ? 2 : 1;
            return storable.Append('…').ToString();
        }

        return storable.ToString();
    }

    private static string Describe(Exception ex) =>
        ex is PostgresException postgres ? $"{ex.GetType().Name} {postgres.SqlState}" : ex.GetType().Name;
}
