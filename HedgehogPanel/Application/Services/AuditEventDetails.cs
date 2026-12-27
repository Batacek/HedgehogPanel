using System;
using System.Collections.Generic;
using System.Text.Json;

namespace HedgehogPanel.Application.Services;

/// <summary>
/// The parts of a security event's stored metadata that the audit log shows. Only the keys
/// listed here come out, each as a single short value, so nothing written into the metadata
/// later is shown by accident. A new kind of detail is added here on purpose.
/// </summary>
public static class AuditEventDetails
{
    /// <summary>The longest text value shown; a longer one is cut off and ends with an ellipsis.</summary>
    public const int MaxValueLength = 256;

    // The keys the panel writes, by the name they are shown with. Matched without regard to
    // case, since some are stored as C# property names (MaxFailedAttempts).
    private static readonly Dictionary<string, string> ShownKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        // Signing in, lockouts and refused requests.
        ["username"] = "username",
        ["authMethod"] = "authMethod",
        ["failureReason"] = "failureReason",
        ["reason"] = "reason",
        ["signal"] = "signal",
        ["scope"] = "scope",
        ["threshold"] = "threshold",
        ["path"] = "path",
        ["recoveryCodesLeft"] = "recoveryCodesLeft",
        // Administration.
        ["performedBy"] = "performedBy",
        ["group"] = "group",
        ["unlockedIp"] = "unlockedIp",
        ["maxFailedAttempts"] = "maxFailedAttempts",
        ["lockoutMinutes"] = "lockoutMinutes",
        // The other settings for failed sign-ins, and what each was before a change.
        ["mode"] = "mode",
        ["previousMode"] = "previousMode",
        ["windowMinutes"] = "windowMinutes",
        ["previousWindowMinutes"] = "previousWindowMinutes",
        ["previousMaxFailedAttempts"] = "previousMaxFailedAttempts",
        ["previousLockoutMinutes"] = "previousLockoutMinutes",
        ["accountLimitEnabled"] = "accountLimitEnabled",
        ["previousAccountLimitEnabled"] = "previousAccountLimitEnabled",
        ["accountMaxFailedAttempts"] = "accountMaxFailedAttempts",
        ["previousAccountMaxFailedAttempts"] = "previousAccountMaxFailedAttempts",
        ["accountLockoutMinutes"] = "accountLockoutMinutes",
        ["previousAccountLockoutMinutes"] = "previousAccountLockoutMinutes",
        ["delaySeconds"] = "delaySeconds",
        ["previousDelaySeconds"] = "previousDelaySeconds",
        ["maxDelaySeconds"] = "maxDelaySeconds",
        ["previousMaxDelaySeconds"] = "previousMaxDelaySeconds",
        ["trustKnownAddresses"] = "trustKnownAddresses",
        ["previousTrustKnownAddresses"] = "previousTrustKnownAddresses",
        ["knownAddressDays"] = "knownAddressDays",
        ["previousKnownAddressDays"] = "previousKnownAddressDays",
        ["trustDevices"] = "trustDevices",
        ["previousTrustDevices"] = "previousTrustDevices",
        ["deviceDays"] = "deviceDays",
        ["previousDeviceDays"] = "previousDeviceDays",
        ["deviceMaxFailedAttempts"] = "deviceMaxFailedAttempts",
        ["previousDeviceMaxFailedAttempts"] = "previousDeviceMaxFailedAttempts",
        ["deviceLockoutMinutes"] = "deviceLockoutMinutes",
        ["previousDeviceLockoutMinutes"] = "previousDeviceLockoutMinutes",
        // Nodes, their daemons and certificate authorities.
        ["nodeId"] = "nodeId",
        ["daemonUuid"] = "daemonUuid",
        ["failure"] = "failure",
        ["fingerprint"] = "fingerprint",
        ["name"] = "name",
        ["id"] = "id",
        ["address"] = "address",
        ["port"] = "port",
        ["previousAddress"] = "previousAddress",
        ["previousPort"] = "previousPort",
        ["pairingRemoved"] = "pairingRemoved",
        // The first-run setup.
        ["replaced"] = "replaced",
        // Summaries of events left out during a flood.
        ["type"] = "type",
        ["count"] = "count",
        ["addresses"] = "addresses",
        ["windowSeconds"] = "windowSeconds",
        // Changes to panel settings, and deleting old events.
        ["from"] = "from",
        ["to"] = "to",
        ["retentionDays"] = "retentionDays",
        ["before"] = "before",
        ["isDefault"] = "isDefault",
        // Session settings and who may stay signed in.
        ["lifetimeHours"] = "lifetimeHours",
        ["previousLifetimeHours"] = "previousLifetimeHours",
        ["staySignedInAllowed"] = "staySignedInAllowed",
        ["previousStaySignedInAllowed"] = "previousStaySignedInAllowed",
        ["idleTimeoutMinutes"] = "idleTimeoutMinutes",
        ["previousIdleTimeoutMinutes"] = "previousIdleTimeoutMinutes",
        ["allowed"] = "allowed"
    };

    /// <summary>
    /// The details shown for <paramref name="metadataJson"/>: strings, numbers and true/false
    /// of the listed keys. Anything else, and metadata that is not a JSON object, gives nothing.
    /// </summary>
    public static IReadOnlyDictionary<string, object> From(string? metadataJson)
    {
        var details = new Dictionary<string, object>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(metadataJson))
            return details;

        try
        {
            using var document = JsonDocument.Parse(metadataJson, new JsonDocumentOptions { MaxDepth = 16 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return details;

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!ShownKeys.TryGetValue(property.Name, out var shownName) || details.ContainsKey(shownName))
                    continue;

                object? value = property.Value.ValueKind switch
                {
                    JsonValueKind.String => Shorten(property.Value.GetString()!),
                    JsonValueKind.Number => Number(property.Value),
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => null
                };
                if (value != null)
                    details[shownName] = value;
            }
        }
        catch (JsonException)
        {
            // The database keeps valid JSON; anything else shows no details rather than failing the page.
            details.Clear();
        }

        return details;
    }

    private static object? Number(JsonElement element)
    {
        if (element.TryGetInt64(out var whole))
            return whole;
        // A number JSON output could not write back, such as one too large, is left out.
        return element.TryGetDouble(out var real) && double.IsFinite(real) ? real : null;
    }

    private static string Shorten(string value)
    {
        if (value.Length <= MaxValueLength)
            return value;

        var cut = MaxValueLength - 1;
        // Never split a character that takes two UTF-16 units.
        if (char.IsHighSurrogate(value[cut - 1]))
            cut--;
        return string.Concat(value.AsSpan(0, cut), "…");
    }
}
