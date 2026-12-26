using System;
using System.Threading.Tasks;
using HedgehogPanel.Infrastructure.Persistence.PostgreSQL.Repositories;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Npgsql;
using Xunit;

namespace HedgehogPanel.Tests.Integration.Repositories;

/// <summary>Storing the settings administrators change in the panel.</summary>
[Collection("IntegrationTests")]
public class PanelSettingsRepositoryTests
{
    private readonly PostgreSqlFixture _db;
    private readonly PanelSettingsRepository _repository;

    public PanelSettingsRepositoryTests(PostgreSqlFixture db)
    {
        _db = db;
        _repository = new PanelSettingsRepository(new EndpointTestConnectionFactory(db.ConnectionString));
    }

    [Fact]
    public async Task SettingsAreStored_Replaced_AndLoadedTogether()
    {
        await _db.CleanDatabaseAsync();
        Assert.Empty(await _repository.LoadAllAsync());
        var admin = Guid.NewGuid();

        await _repository.SetAsync("audit.retention_days", "90", admin);
        await _repository.SetAsync("other.setting", "x' OR '1'='1", null);
        await _repository.SetAsync("audit.retention_days", "30", null);

        var stored = await _repository.LoadAllAsync();
        Assert.Equal(2, stored.Count);
        Assert.Equal("30", stored["audit.retention_days"]);
        Assert.Equal("x' OR '1'='1", stored["other.setting"]);

        // The last change and who made it, when known.
        await using var conn = new NpgsqlConnection(_db.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT updated_by IS NULL FROM panel_settings WHERE key = 'audit.retention_days'", conn);
        Assert.True((bool)(await cmd.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task ARemovedSetting_IsGone_AndNoOther()
    {
        await _db.CleanDatabaseAsync();
        await _repository.SetAsync("passwords.min_length", "10", null);
        await _repository.SetAsync("other.setting", "stays", null);

        await _repository.RemoveAsync("passwords.min_length");
        await _repository.RemoveAsync("never.stored");

        Assert.Equal("stays", Assert.Single(await _repository.LoadAllAsync()).Value);
    }
}
