namespace HedgehogPanel.Infrastructure.Configuration;

public class HedgehogConfig
{
    public ServerConfig Server { get; set; } = new();
    public DaemonConfig Daemon { get; set; } = new();
    public SecurityConfig Security { get; set; } = new();
    public FeaturesConfig Features { get; set; } = new();
    public LoggingConfig Logging { get; set; } = new();
    public DatabaseConfig Database { get; set; } = new();
    public CacheConfig Cache { get; set; } = new();
    public IdentityConfig Identity { get; set; } = new();
    public PanelConfig Panel { get; set; } = new();
    public SetupConfig Setup { get; set; } = new();
}

public class PanelConfig
{
    /// <summary>
    /// <c>Production</c> or <c>Demo</c>. A demo panel keeps the well-known default accounts
    /// and sample servers; a production panel locks those accounts and asks for its first
    /// administrator in a setup. When empty: Demo in Development, Production otherwise.
    /// </summary>
    public string? Mode { get; set; }
}

/// <summary>The first-run setup of a production panel that has no administrator yet.</summary>
public class SetupConfig
{
    /// <summary>
    /// Always ask for the setup code, even right after startup. For a panel that is reachable
    /// from the internet before its administrator gets to it.
    /// </summary>
    public bool RequireCode { get; set; } = false;

    /// <summary>How long after startup the setup can be started without the code.</summary>
    public int OpenMinutes { get; set; } = 10;

    /// <summary>
    /// How long a started setup stays reserved for the browser that started it without any
    /// activity. After that someone else may start it.
    /// </summary>
    public int ReservationMinutes { get; set; } = 10;

    /// <summary>Where the setup code is written next to the console log.</summary>
    public string CodeFile { get; set; } = "data/setup-code";
}

public class IdentityConfig
{
    /// <summary>
    /// Where this install keeps its panel UUID. Machine-local on purpose: see
    /// <see cref="HedgehogPanel.Application.Persistence.IPanelIdentityStore"/>.
    /// </summary>
    public string FilePath { get; set; } = "data/panel-identity";
}

public class ServerConfig
{
    public string ListenAddress { get; set; } = "0.0.0.0";
    public int Port { get; set; } = 5050;
}

public class DaemonConfig
{
    public string ApiVersion { get; set; } = "v1";
    public int RequestTimeoutSeconds { get; set; } = 10;
    public int RetryCount { get; set; } = 3;

    /// <summary>Wait before retry n is n times this, so retries back off linearly.</summary>
    public int RetryDelayMilliseconds { get; set; } = 200;

    public bool AllowInsecureConnections { get; set; } = false;

    /// <summary>Whether the panel checks on its paired daemons in the background.</summary>
    public bool PollingEnabled { get; set; } = true;

    /// <summary>Pause between the end of one round of checks and the start of the next. At least one second.</summary>
    public int PollIntervalSeconds { get; set; } = 30;

    /// <summary>How many daemons are checked at the same time, so one that never answers does not hold up the rest.</summary>
    public int PollMaxParallelism { get; set; } = 8;
}

public class SecurityConfig
{
    /// <summary>
    /// Host names the panel answers to, separated by semicolons, such as
    /// <c>panel.example.com;localhost</c>. A request for any other host is refused. Only the
    /// local machine by default, so a deployment has to name its own address; <c>*</c> turns
    /// the check off.
    /// </summary>
    public string AllowedHosts { get; set; } = "localhost;127.0.0.1;[::1]";
    public RateLimitConfig RateLimit { get; set; } = new();
    public CorsConfig Cors { get; set; } = new();
    public PasswordConfig Passwords { get; set; } = new();
}

public class PasswordConfig
{
    /// <summary>
    /// bcrypt work factor: each step doubles the time one hash takes. Passwords hashed with
    /// a lower factor are rehashed when their owner next signs in. Values below 10 are
    /// accepted only in Development, where they keep tests fast.
    /// </summary>
    public int WorkFactor { get; set; } = 12;

    /// <summary>
    /// Mixes a secret that is kept outside the database into every password hash, so a copy
    /// of the database alone is not enough to guess passwords. Losing the pepper locks every
    /// account out, so it has to be backed up together with the panel.
    /// </summary>
    public bool UsePepper { get; set; } = false;

    /// <summary>The pepper, at least 32 bytes. When empty, it is read from <see cref="PepperFile"/>.</summary>
    public string? Pepper { get; set; }

    /// <summary>Where the pepper is kept when <see cref="Pepper"/> is empty; created on first start.</summary>
    public string PepperFile { get; set; } = "data/password-pepper";
}

public class RateLimitConfig
{
    public bool Enabled { get; set; } = true;
    public int RequestsPerMinute { get; set; } = 120;
}

/// <summary>
/// Cross-origin access to the API. The panel's own pages are served from the same origin
/// and do not need it, so it is off unless a deployment names the origins it trusts.
/// </summary>
public class CorsConfig
{
    public bool Enabled { get; set; } = false;
    public string[] AllowedOrigins { get; set; } = [];
}

public class FeaturesConfig
{
    public bool EmailVerification { get; set; } = false;
    public bool ApiKeys { get; set; } = false;
    public bool AuditLogging { get; set; } = true;
}

public class LoggingConfig
{
    public string Level { get; set; } = "Information";
    public bool LogToConsole { get; set; } = true;
    public bool LogToFile { get; set; } = true;
    public FileLoggingConfig File { get; set; } = new();
}

public class FileLoggingConfig
{
    public string Path { get; set; } = "logs/hedgehog-panel-{Date}.log";
    public string DateFormat { get; set; } = "yyyyMMdd";
    public int MaxSizeMB { get; set; } = 10;
    public int MaxFiles { get; set; } = 5;
}

public class DatabaseConfig
{
    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 5432;
    public string? Username { get; set; }
    public string? Password { get; set; }
    public string? Name { get; set; }

    public string ConnectionString => $"Host={Host};Port={Port};Username={Username};Password={Password};Database={Name}";
}

public class CacheConfig
{
    public bool Enabled { get; set; } = true;
    public int EntityLimit { get; set; } = 0; // 0 = unlimited
    public int TtlMinutes { get; set; } = 0; // 0 = unlimited
    public WarmupConfig Warmup { get; set; } = new();
    public ConflictStrategy ConflictStrategy { get; set; } = ConflictStrategy.RefreshFromDb;
}

public class WarmupConfig
{
    public bool Enabled { get; set; } = true;
    public int Depth { get; set; } = 3; // e.g. 1=user, 2=user+servers, 3=user+servers+services
}

public enum ConflictStrategy
{
    ThrowError,
    RefreshFromDb
}
