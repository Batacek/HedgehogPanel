using System;
using System.Text.Json;
using System.Threading.Tasks;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Moq;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Services;

/// <summary>Deleting security events older than the retention.</summary>
public class AuditLogRetentionTests
{
    private readonly Mock<ISecurityEventRepository> _events = new();
    private readonly Mock<IPanelSettings> _settings = new();
    private readonly TestTimeProvider _time = new();
    private readonly Mock<ILoggerService> _log = new();

    private AuditLogRetention Retention(int days)
    {
        _settings.SetupGet(s => s.AuditRetentionDays).Returns(days);
        return new AuditLogRetention(_events.Object, _settings.Object, _time) { Logger = _log.Object };
    }

    [Fact]
    public async Task WithRetentionOff_NothingIsDeleted()
    {
        Assert.Equal(0, await Retention(0).PruneOnceAsync());

        _events.Verify(e => e.DeleteOlderThanAsync(It.IsAny<DateTime>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task EventsOlderThanTheRetention_AreDeletedInBatches_UntilNoneAreLeft()
    {
        var cutoff = _time.GetUtcNow().UtcDateTime.AddDays(-30);
        _events.SetupSequence(e => e.DeleteOlderThanAsync(cutoff, AuditLogRetention.BatchSize))
            .ReturnsAsync(AuditLogRetention.BatchSize)
            .ReturnsAsync(AuditLogRetention.BatchSize)
            .ReturnsAsync(17);

        var deleted = await Retention(30).PruneOnceAsync();

        Assert.Equal(2L * AuditLogRetention.BatchSize + 17, deleted);
        _events.Verify(e => e.DeleteOlderThanAsync(cutoff, AuditLogRetention.BatchSize), Times.Exactly(3));

        // The run says in the audit log itself what it deleted.
        _log.Verify(l => l.LogSecurityEventAsync(It.Is<SecurityEvent>(e =>
            e.EventType == "Audit.Pruned" && e.Success &&
            JsonSerializer.SerializeToElement(e.Metadata, (JsonSerializerOptions?)null).GetProperty("count").GetInt64() == 2L * AuditLogRetention.BatchSize + 17 &&
            JsonSerializer.SerializeToElement(e.Metadata, (JsonSerializerOptions?)null).GetProperty("retentionDays").GetInt32() == 30)), Times.Once);
    }

    [Fact]
    public async Task ARunThatDeletesNothing_RecordsNothing()
    {
        _events.Setup(e => e.DeleteOlderThanAsync(It.IsAny<DateTime>(), It.IsAny<int>())).ReturnsAsync(0);

        Assert.Equal(0, await Retention(30).PruneOnceAsync());

        _log.Verify(l => l.LogSecurityEventAsync(It.IsAny<SecurityEvent>()), Times.Never);
    }

    [Fact]
    public async Task AHugeBacklog_IsWorkedOffOverSeveralRuns()
    {
        _events.Setup(e => e.DeleteOlderThanAsync(It.IsAny<DateTime>(), It.IsAny<int>())).ReturnsAsync(AuditLogRetention.BatchSize);

        var deleted = await Retention(365).PruneOnceAsync();

        Assert.Equal((long)AuditLogRetention.BatchSize * AuditLogRetention.MaxBatchesPerRun, deleted);
        _events.Verify(e => e.DeleteOlderThanAsync(It.IsAny<DateTime>(), It.IsAny<int>()), Times.Exactly(AuditLogRetention.MaxBatchesPerRun));
    }

    [Fact]
    public async Task TheRetentionInForceAtEachRun_IsUsed()
    {
        _events.Setup(e => e.DeleteOlderThanAsync(It.IsAny<DateTime>(), It.IsAny<int>())).ReturnsAsync(0);
        var retention = Retention(365);

        await retention.PruneOnceAsync();
        _settings.SetupGet(s => s.AuditRetentionDays).Returns(30);
        _time.Advance(TimeSpan.FromHours(1));
        await retention.PruneOnceAsync();

        _events.Verify(e => e.DeleteOlderThanAsync(_time.GetUtcNow().UtcDateTime.AddDays(-30), It.IsAny<int>()), Times.Once);
    }
}
