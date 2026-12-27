using System;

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
    public LocalIdConfig LocalIds { get; set; } = new();
}

/// <summary>Short addresses of users, servers and services (<c>1.22.3</c>, <c>web.db1.alice</c>).</summary>
public class LocalIdConfig
{
    /// <summary>
    /// Keep every number and label in memory, so looking up an address needs no database query
    /// for them. Whether the user may see what an address points to is still checked in the
    /// database every time.
    /// </summary>
    public bool KeepInMemory { get; set; } = false;

    /// <summary>
    /// How long the copy in memory is used before it is read again, for changes this panel does
    /// not make itself (another panel on the same database, or changes made directly in it).
    /// </summary>
    public int RefreshSeconds { get; set; } = 300;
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

    /// <summary>
    /// Talk to daemons over TLS, pinning each daemon's key. Off only for daemons run with
    /// <c>tls_mode = "disabled"</c> during development.
    /// </summary>
    public bool UseTls { get; set; } = true;

    /// <summary>Accept any daemon key without checking it. For development only; logged as a warning.</summary>
    public bool AllowInsecureConnections { get; set; } = false;

    /// <summary>Whether a daemon has to present the key pinned for its node before the panel sends it anything.</summary>
    public bool ChecksDaemonKeys => UseTls && !AllowInsecureConnections;

    /// <summary>
    /// The only addresses the panel connects to for daemons, as addresses or CIDR networks
    /// separated by semicolons, such as <c>10.0.0.0/8;100.64.0.0/10</c>. Empty: every address
    /// except the ones that are always refused (see
    /// <see cref="HedgehogPanel.Application.Services.DaemonAddressPolicy"/>).
    /// </summary>
    public string AllowedNetworks { get; set; } = "";

    /// <summary>
    /// Addresses the panel never connects to for daemons, written like <see cref="AllowedNetworks"/>
    /// and taking precedence over it.
    /// </summary>
    public string DeniedNetworks { get; set; } = "";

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

    /// <summary>
    /// Reverse proxies whose <c>X-Forwarded-For</c> and <c>X-Forwarded-Proto</c> headers are
    /// believed, as addresses or CIDR networks separated by semicolons, such as
    /// <c>172.18.0.1;10.0.0.0/8</c>. The panel then sees the client's address (for the rate
    /// limits, lockout and audit log) and whether the client used HTTPS. Empty: only a proxy on
    /// the same machine (loopback) is believed; the headers from anyone else are ignored.
    /// </summary>
    public string TrustedProxies { get; set; } = "";

    public HttpsConfig Https { get; set; } = new();

    /// <summary>
    /// The key that encrypts secrets the panel keeps in the database, daemon tokens and two-factor secrets:
    /// 32 bytes, Base64. When empty, it is read from <see cref="SecretKeyFile"/>.
    /// </summary>
    public string? SecretKey { get; set; }

    /// <summary>Where the secret key is kept when <see cref="SecretKey"/> is empty; created on first start.</summary>
    public string SecretKeyFile { get; set; } = "data/secret-key";

    /// <summary>
    /// Where the keys that protect session cookies and antiforgery tokens are kept, so sessions
    /// survive a restart. Apart from <c>data/</c> on purpose: whoever has them can forge a session,
    /// and they need no backup, since losing them only signs everyone out.
    /// </summary>
    public string DataProtectionKeysPath { get; set; } = "keys";

    public RateLimitConfig RateLimit { get; set; } = new();
    public CorsConfig Cors { get; set; } = new();
    public PasswordConfig Passwords { get; set; } = new();

    /// <summary>What happens after failed sign-ins. An administrator can change each value in the panel.</summary>
    public LockoutConfig Lockout { get; set; } = new();
}

/// <summary>What happens to somebody who keeps failing to sign in.</summary>
public enum LockoutMode
{
    /// <summary>Too many failures lock the account for a fixed time.</summary>
    Lock,

    /// <summary>Each further failure means a longer wait before the next attempt.</summary>
    Delay
}

/// <summary>
/// What happens after failed sign-ins. They are counted for the username and the address they
/// come from, and for the username alone. <see cref="HedgehogPanel.Application.Services.LockoutSettings"/>
/// has the bounds. A copy that is in use is never changed; <c>with</c> makes another one.
/// </summary>
public sealed record LockoutConfig
{
    public LockoutMode Mode { get; set; } = LockoutMode.Lock;

    /// <summary>How long a failed sign-in counts.</summary>
    public int WindowMinutes { get; set; } = 15;

    /// <summary>Failures from one address after which the account is locked, or attempts slowed down, for that address.</summary>
    public int MaxFailedAttempts { get; set; } = 5;

    /// <summary>How long an account stays locked for one address.</summary>
    public int LockoutMinutes { get; set; } = 5;

    /// <summary>
    /// Whether failures from all addresses together count too. Without it, somebody with many
    /// addresses can go on guessing the password of one account from each of them.
    /// </summary>
    public bool AccountLimitEnabled { get; set; } = true;

    /// <summary>Failures from all addresses together after which the account is locked, or slowed down, for all of them.</summary>
    public int AccountMaxFailedAttempts { get; set; } = 15;

    /// <summary>How long an account stays locked for all addresses.</summary>
    public int AccountLockoutMinutes { get; set; } = 15;

    /// <summary>With <see cref="LockoutMode.Delay"/>, the first wait. It doubles with each further failure.</summary>
    public int DelaySeconds { get; set; } = 2;

    /// <summary>With <see cref="LockoutMode.Delay"/>, the longest wait.</summary>
    public int MaxDelaySeconds { get; set; } = 300;

    /// <summary>
    /// Whether an address the account signed in from is left alone by the limit for all addresses.
    /// Everybody behind the same address gets this, so it is of little use where strangers share one.
    /// </summary>
    public bool TrustKnownAddresses { get; set; } = true;

    /// <summary>How long an address stays known, counted from the last sign-in from it.</summary>
    public int KnownAddressDays { get; set; } = 30;

    /// <summary>Whether a browser the account signed in from is left alone by the limit for all addresses. It gets a cookie for that.</summary>
    public bool TrustDevices { get; set; } = true;

    /// <summary>How long a browser stays known, counted from the last sign-in in it.</summary>
    public int DeviceDays { get; set; } = 90;

    /// <summary>Failures after which a known browser counts as an unknown one.</summary>
    public int DeviceMaxFailedAttempts { get; set; } = 5;

    /// <summary>For how long it does.</summary>
    public int DeviceLockoutMinutes { get; set; } = 15;
}

public class PasswordConfig
{
    /// <summary>
    /// The shortest password that can be set, 1 to 64 characters; an administrator can set another
    /// minimum in the panel, which then counts instead. Below 8 is meant for development and logged
    /// as a warning. Passwords that are already set keep working whatever their length.
    /// </summary>
    public int MinLength { get; set; } = 12;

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

/// <summary>How the panel insists on HTTPS. None of it applies in Development.</summary>
public class HttpsConfig
{
    /// <summary>
    /// Sends <c>Strict-Transport-Security</c> on HTTPS responses, so browsers use only HTTPS for
    /// the panel's host from then on. Behind a proxy that terminates TLS, the proxy has to be in
    /// <see cref="SecurityConfig.TrustedProxies"/> so the panel knows the request was HTTPS.
    /// </summary>
    public bool Hsts { get; set; } = true;

    public int HstsMaxAgeDays { get; set; } = 365;

    /// <summary>
    /// Redirects plain HTTP requests to HTTPS. Off by default: a proxy usually does this
    /// itself, and without a trusted proxy every request would look like HTTP and loop.
    /// </summary>
    public bool RedirectToHttps { get; set; } = false;

    /// <summary>
    /// Refuses the sign-in and setup pages, and every request that carries a password, over plain
    /// HTTP, except under the name of the panel's own machine (<c>localhost</c>). Behind a proxy
    /// that terminates TLS, the proxy has to send <c>X-Forwarded-Proto</c> and be in
    /// <see cref="SecurityConfig.TrustedProxies"/>, or nobody can sign in.
    /// </summary>
    public bool RequireHttps { get; set; } = true;
}

public class RateLimitConfig
{
    public bool Enabled { get; set; } = true;

    /// <summary>Requests per minute from one address, for everything except the panel's static files.</summary>
    public int RequestsPerMinute { get; set; } = 120;

    /// <summary>
    /// Requests per minute from one address for files in the panel's web root: scripts, styles,
    /// images and pages. One page load fetches about twenty.
    /// </summary>
    public int StaticFilesPerMinute { get; set; } = 600;

    /// <summary>
    /// Counts all addresses of one IPv6 network as one client, for the request limits, the
    /// sign-in and setup limits, lockouts and the throttle of the audit log. Off by default:
    /// everyone in a shared network, such as an office, then shares the limits.
    /// </summary>
    public bool GroupIpv6Networks { get; set; } = false;

    /// <summary>The size of that network, 32 to 128; a /64 is the usual size for one connection.</summary>
    public int Ipv6PrefixLength { get; set; } = 64;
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

    /// <summary>
    /// TLS to the database, as Npgsql's SSL mode: Disable, Allow, Prefer (the default), Require,
    /// VerifyCA or VerifyFull. Prefer falls back to plain text when the server offers no TLS, so
    /// a database on another machine should use Require or better.
    /// </summary>
    public string? SslMode { get; set; }

    /// <summary>CA certificate (PEM) to check the database's certificate with VerifyCA or VerifyFull.</summary>
    public string? RootCertificate { get; set; }

    /// <summary>
    /// Built with Npgsql's builder, so a password containing <c>;</c>, <c>=</c> or quotes cannot
    /// break the string or add settings to it.
    /// </summary>
    public string ConnectionString
    {
        get
        {
            var builder = new Npgsql.NpgsqlConnectionStringBuilder
            {
                Host = Host,
                Port = Port,
                Username = Username,
                Password = Password,
                Database = Name,
                // The panel signs in with a password. Trying GSS encryption first only fails, noisily,
                // on Alpine, which has no Kerberos library.
                GssEncryptionMode = Npgsql.GssEncryptionMode.Disable
            };

            if (!string.IsNullOrWhiteSpace(SslMode))
            {
                if (!Enum.TryParse<Npgsql.SslMode>(SslMode.Trim(), ignoreCase: true, out var mode))
                {
                    throw new InvalidOperationException(
                        $"Database.SslMode is '{SslMode}'; use Disable, Allow, Prefer, Require, VerifyCA or VerifyFull.");
                }

                builder.SslMode = mode;
            }

            if (!string.IsNullOrWhiteSpace(RootCertificate))
            {
                builder.RootCertificate = RootCertificate;
            }

            return builder.ConnectionString;
        }
    }
}

public class CacheConfig
{
    public bool Enabled { get; set; } = true;
    /// <summary>
    /// Most entries the memory store keeps per kind (entities, relations) before evicting the
    /// oldest. 0 means no limit.
    /// </summary>
    public int EntityLimit { get; set; } = 10000;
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
