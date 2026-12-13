using System;
using System.Threading.Tasks;
using HedgehogPanel.Application.Contracts.Logging;

namespace HedgehogPanel.Infrastructure.Logging;

/// <summary>
/// Writes to the log file and, for security events, to the database. Loggers are usually kept
/// in static fields, made before or long after the application's database logger exists, so
/// one made by <see cref="ForContext(Type)"/> looks the database logger up each time it records
/// an event instead of keeping the one there was when it was made.
/// </summary>
public class HedgehogLogger : ILoggerService
{
    private readonly FileLoggerService _fileLogger;
    private readonly DatabaseLoggerService? _dbLogger;

    private static volatile DatabaseLoggerService? _dbLoggerInstance;

    /// <param name="contextType">The class the log lines are attributed to.</param>
    /// <param name="dbLogger">Where security events go; when null, the one given to <see cref="Initialize"/> at the time of each event.</param>
    public HedgehogLogger(Type contextType, DatabaseLoggerService? dbLogger = null)
    {
        _fileLogger = new FileLoggerService(contextType);
        _dbLogger = dbLogger;
    }

    /// <summary>Sets the database logger that loggers without one of their own use from now on.</summary>
    public static void Initialize(DatabaseLoggerService dbLogger)
    {
        _dbLoggerInstance = dbLogger ?? throw new ArgumentNullException(nameof(dbLogger));
    }

    public void Debug(string message, params object[] args) => _fileLogger.Debug(message, args);
    public void Information(string message, params object[] args) => _fileLogger.Information(message, args);
    public void Warning(string message, params object[] args) => _fileLogger.Warning(message, args);
    public void Warning(Exception ex, string message, params object[] args) => _fileLogger.Warning(ex, message, args);
    public void Error(string message, params object[] args) => _fileLogger.Error(message, args);
    public void Error(Exception ex, string message, params object[] args) => _fileLogger.Error(ex, message, args);
    public void Fatal(string message, params object[] args) => _fileLogger.Fatal(message, args);
    public void Fatal(Exception ex, string message, params object[] args) => _fileLogger.Fatal(ex, message, args);

    public async Task LogSecurityEventAsync(SecurityEvent securityEvent)
    {
        await _fileLogger.LogSecurityEventAsync(securityEvent);

        var dbLogger = _dbLogger ?? _dbLoggerInstance;
        if (dbLogger != null)
        {
            await dbLogger.LogSecurityEventAsync(securityEvent);
        }
    }

    public static ILoggerService ForContext<T>() => new HedgehogLogger(typeof(T));
    public static ILoggerService ForContext(Type type) => new HedgehogLogger(type);
}
