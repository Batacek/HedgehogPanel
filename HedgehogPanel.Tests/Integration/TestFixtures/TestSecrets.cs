using HedgehogPanel.Application.Services;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Security;

namespace HedgehogPanel.Tests.Integration.TestFixtures;

/// <summary>
/// The secret key of the test host, shared with repositories the tests build themselves, so
/// tokens one of them writes the other can read.
/// </summary>
public static class TestSecrets
{
    /// <summary>32 bytes, Base64. Only for tests.</summary>
    public const string Key = "dGVzdC1zZWNyZXQta2V5LWZvci1oZWRnZWhvZy0zMmI=";

    /// <summary>A protector with the test key, loaded and ready.</summary>
    public static ISecretProtector Protector()
    {
        var config = new HedgehogConfig();
        config.Security.SecretKey = Key;
        var key = new SecretKey(config);
        key.TryLoad();
        return new AesGcmSecretProtector(key);
    }
}
