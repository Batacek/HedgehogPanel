using Microsoft.Extensions.FileProviders;

namespace HedgehogPanel.Infrastructure.Configuration;

/// <summary>The files the panel serves from its web root (<c>Web/wwwroot</c>), under <c>/html</c>.</summary>
public sealed record PanelWebRoot(IFileProvider Files);
