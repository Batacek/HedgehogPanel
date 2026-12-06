using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace HedgehogPanel.Tests.Unit.Web;

/// <summary>
/// The Content-Security-Policy allows no inline styles, so the pages must not use them: the
/// browser would drop them and the page would lose its look. Keeps new ones from slipping in.
/// </summary>
public class InlineStyleTests
{
    private static readonly string WebRoot = FindWebRoot();

    [Fact]
    public void Pages_HaveNoStyleElementsOrAttributes()
    {
        var offenders = Files("*.html")
            .Where(f => Regex.IsMatch(File.ReadAllText(f), @"<style[\s>]|\sstyle\s*=\s*[""']", RegexOptions.IgnoreCase))
            .Select(Relative)
            .ToList();

        Assert.Empty(offenders);
    }

    [Fact]
    public void Scripts_CreateNoStyleElements()
    {
        var offenders = Files("*.js")
            .Where(f => File.ReadAllText(f).Contains("createElement(\"style\"") || File.ReadAllText(f).Contains("createElement('style'"))
            .Select(Relative)
            .ToList();

        Assert.Empty(offenders);
    }

    [Fact]
    public void Stylesheets_UseNoDataUris()
    {
        var offenders = Files("*.css")
            .Where(f => File.ReadAllText(f).Contains("url(\"data:") || File.ReadAllText(f).Contains("url(data:") || File.ReadAllText(f).Contains("url('data:"))
            .Select(Relative)
            .ToList();

        Assert.Empty(offenders);
    }

    // The archived old frontend is never served, and vendored libraries are not ours to change.
    private static string[] Files(string pattern) =>
        Directory.GetFiles(WebRoot, pattern, SearchOption.AllDirectories)
            .Where(f => !Relative(f).StartsWith("old" + Path.DirectorySeparatorChar)
                        && !Relative(f).Contains(Path.DirectorySeparatorChar + "vendor" + Path.DirectorySeparatorChar))
            .ToArray();

    private static string Relative(string path) => Path.GetRelativePath(WebRoot, path);

    private static string FindWebRoot()
    {
        var directory = AppContext.BaseDirectory;
        while (directory != null && !File.Exists(Path.Combine(directory, "HedgehogPanel.sln")))
        {
            directory = Directory.GetParent(directory)?.FullName;
        }

        return Path.Combine(directory ?? throw new InvalidOperationException("Repository root not found."),
            "HedgehogPanel", "Web", "wwwroot");
    }
}
