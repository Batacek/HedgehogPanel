using System.Linq;
using System.Text;
using Serilog.Core;
using Serilog.Events;

namespace HedgehogPanel.Infrastructure.Logging;

/// <summary>
/// Escapes control characters in text values before they reach the log, so a value sent by a
/// client (a username, a User-Agent header) cannot start a forged line in a text log file.
/// </summary>
/// <remarks>
/// Only plain text values need it: the log templates render them as they are (<c>:l</c>),
/// while structured values are written as JSON, which already escapes them.
/// </remarks>
public sealed class ControlCharacterEnricher : ILogEventEnricher
{
    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        foreach (var (name, value) in logEvent.Properties.ToList())
        {
            if (value is ScalarValue { Value: string text } && NeedsEscaping(text))
            {
                logEvent.AddOrUpdateProperty(new LogEventProperty(name, new ScalarValue(Escape(text))));
            }
        }
    }

    public static string Escape(string text)
    {
        if (!NeedsEscaping(text)) return text;

        var builder = new StringBuilder(text.Length + 8);
        foreach (var ch in text)
        {
            switch (ch)
            {
                case '\r': builder.Append("\\r"); break;
                case '\n': builder.Append("\\n"); break;
                case '\t': builder.Append("\\t"); break;
                default:
                    if (IsUnsafe(ch)) builder.Append("\\u").Append(((int)ch).ToString("x4"));
                    else builder.Append(ch);
                    break;
            }
        }

        return builder.ToString();
    }

    private static bool NeedsEscaping(string text) => text.Any(IsUnsafe);

    // Control characters, plus the Unicode line and paragraph separators that some viewers break lines on.
    private static bool IsUnsafe(char ch) => char.IsControl(ch) || ch == '\u2028' || ch == '\u2029';
}
