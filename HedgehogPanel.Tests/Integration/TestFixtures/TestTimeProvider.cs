using System;

namespace HedgehogPanel.Tests.Integration.TestFixtures;

/// <summary>A clock the tests move by hand. Timers still run on real time.</summary>
public sealed class TestTimeProvider : TimeProvider
{
    private DateTimeOffset _now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now = _now.Add(by);
}
