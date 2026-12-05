using System;
using HedgehogPanel.Infrastructure.Configuration;
using Microsoft.Extensions.Hosting;

namespace HedgehogPanel.Application.Services;

public enum PanelMode
{
    /// <summary>The default accounts are locked and the first administrator is created in a setup.</summary>
    Production,

    /// <summary>The well-known default accounts and sample servers exist and can be used.</summary>
    Demo
}

/// <summary>Which mode the panel runs in, decided once at startup.</summary>
public interface IPanelModeProvider
{
    PanelMode Mode { get; }
}

public sealed class PanelModeProvider : IPanelModeProvider
{
    public PanelModeProvider(HedgehogConfig config, IHostEnvironment environment)
    {
        Mode = Resolve(config.Panel.Mode, environment.IsDevelopment());
    }

    public PanelMode Mode { get; }

    /// <summary>
    /// Reads <c>Panel.Mode</c>. Without it, a panel started for development is a demo and any
    /// other panel is production, so forgetting the setting never leaves the default accounts open.
    /// </summary>
    public static PanelMode Resolve(string? configured, bool isDevelopment)
    {
        if (string.IsNullOrWhiteSpace(configured))
            return isDevelopment ? PanelMode.Demo : PanelMode.Production;

        return configured.Trim().ToLowerInvariant() switch
        {
            "production" or "prod" => PanelMode.Production,
            "demo" => PanelMode.Demo,
            _ => throw new InvalidOperationException(
                $"Panel.Mode is '{configured}'; use 'Production' or 'Demo', or leave it empty.")
        };
    }
}
