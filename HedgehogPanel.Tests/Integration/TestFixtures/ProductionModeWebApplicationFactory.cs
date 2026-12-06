using System;
using HedgehogPanel.Application.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace HedgehogPanel.Tests.Integration.TestFixtures;

/// <summary>
/// The application in production mode, with a clock the tests control, for the first-run setup.
/// Whether the setup is open depends on what the database held when the host started, so tests
/// clean the database and call <see cref="FirstRunSetup.Begin"/> themselves.
/// </summary>
public class ProductionModeWebApplicationFactory : HedgehogWebApplicationFactory
{
    public TestTimeProvider Time { get; } = new();

    public FirstRunSetup Setup => Services.GetRequiredService<FirstRunSetup>();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IPanelModeProvider>(new FixedPanelMode(PanelMode.Production));
            services.AddSingleton<TimeProvider>(Time);
        });
    }

    private sealed class FixedPanelMode(PanelMode mode) : IPanelModeProvider
    {
        public PanelMode Mode { get; } = mode;
    }
}
