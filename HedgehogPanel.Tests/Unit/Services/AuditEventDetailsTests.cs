using System;
using System.Text.Json;
using HedgehogPanel.Application.Services;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Services;

/// <summary>Which parts of a security event's metadata the audit log shows.</summary>
public class AuditEventDetailsTests
{
    [Fact]
    public void TheKeysThePanelWrites_AreShown()
    {
        // As written for a failed sign-in and for a change of the lockout settings.
        var failed = AuditEventDetails.From(JsonSerializer.Serialize(new { username = "alice", failureReason = "Invalid credentials", authMethod = "password" }));
        var settings = AuditEventDetails.From(JsonSerializer.Serialize(new { MaxFailedAttempts = 5, LockoutMinutes = 15 }));

        Assert.Equal("alice", failed["username"]);
        Assert.Equal("Invalid credentials", failed["failureReason"]);
        Assert.Equal("password", failed["authMethod"]);
        Assert.Equal(5L, settings["maxFailedAttempts"]);
        Assert.Equal(15L, settings["lockoutMinutes"]);
    }

    [Fact]
    public void WhatChangedOnANode_IsShown()
    {
        var details = AuditEventDetails.From(JsonSerializer.Serialize(new
        {
            nodeId = Guid.Empty, name = "node-1", address = "10.0.0.6", port = 50052,
            previousAddress = "10.0.0.5", previousPort = 50051, pairingRemoved = true
        }));

        Assert.Equal("10.0.0.6", details["address"]);
        Assert.Equal(50052L, details["port"]);
        Assert.Equal("10.0.0.5", details["previousAddress"]);
        Assert.Equal(50051L, details["previousPort"]);
        Assert.Equal(true, details["pairingRemoved"]);
    }

    [Fact]
    public void AChangeOfTheMinimumPasswordLength_IsShown()
    {
        var details = AuditEventDetails.From(JsonSerializer.Serialize(new { from = 12, to = 20, isDefault = false }));

        Assert.Equal(12L, details["from"]);
        Assert.Equal(20L, details["to"]);
        Assert.Equal(false, details["isDefault"]);
    }

    [Fact]
    public void KeysNotOnTheList_AreLeftOut()
    {
        var details = AuditEventDetails.From("""{"username":"bob","password":"hunter2","token":"abc","sessionCookie":"x"}""");

        Assert.Equal("bob", Assert.Single(details).Value);
    }

    [Fact]
    public void OnlySingleValues_AreShown_NotNestedObjectsOrLists()
    {
        var details = AuditEventDetails.From("""{"reason":{"secret":"s"},"name":["a","b"],"path":null,"replaced":true,"threshold":2.5}""");

        Assert.False(details.ContainsKey("reason"));
        Assert.False(details.ContainsKey("name"));
        Assert.False(details.ContainsKey("path"));
        Assert.Equal(true, details["replaced"]);
        Assert.Equal(2.5, details["threshold"]);
    }

    [Fact]
    public void ALongValue_IsCutOff()
    {
        var details = AuditEventDetails.From(JsonSerializer.Serialize(new { path = "/api/admin/" + new string('x', 10_000) }));

        var path = Assert.IsType<string>(details["path"]);
        Assert.Equal(AuditEventDetails.MaxValueLength, path.Length);
        Assert.EndsWith("…", path);
    }

    [Fact]
    public void CuttingOff_NeverSplitsACharacter()
    {
        // An emoji takes two UTF-16 units; put one across the cut.
        var value = new string('a', AuditEventDetails.MaxValueLength - 2) + "😀😀";

        var path = (string)AuditEventDetails.From(JsonSerializer.Serialize(new { path = value }))["path"];

        Assert.False(char.IsHighSurrogate(path[^2]));
        Assert.EndsWith("…", path);
        Assert.True(path.Length <= AuditEventDetails.MaxValueLength);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("\"username\"")]
    [InlineData("42")]
    [InlineData("{not json")]
    public void MetadataThatIsNotAnObject_ShowsNothing(string? metadata)
    {
        Assert.Empty(AuditEventDetails.From(metadata));
    }

    [Fact]
    public void ANumberThatCannotBeWrittenBack_IsLeftOut()
    {
        var details = AuditEventDetails.From("""{"threshold":1e400,"lockoutMinutes":7}""");

        Assert.False(details.ContainsKey("threshold"));
        Assert.Equal(7L, details["lockoutMinutes"]);
        // And the result can always be written as JSON.
        JsonSerializer.Serialize(details);
    }

    [Fact]
    public void TheSameKeyInAnotherCase_IsShownOnce()
    {
        var details = AuditEventDetails.From("""{"username":"first","Username":"second"}""");

        Assert.Equal("first", Assert.Single(details).Value);
    }

    [Fact]
    public void DeeplyNestedMetadata_DoesNotFail()
    {
        var deep = new string('[', 100) + new string(']', 100);

        var details = AuditEventDetails.From($$"""{"username":"carol","path":{{deep}}}""");

        Assert.Empty(details);
    }
}
