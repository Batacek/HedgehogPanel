using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.FileProviders;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication;
using System.Security.Claims;
using Serilog;
using HedgehogPanel.API;
using HedgehogPanel.API.Auth;
using HedgehogPanel.API.Nodes;
using HedgehogPanel.API.Setup;
using HedgehogPanel.Application.Repositories;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Application.Persistence;
using HedgehogPanel.Infrastructure.Identity;
using HedgehogPanel.Application.Contracts.Logging;
using HedgehogPanel.Infrastructure.Persistence.PostgreSQL.Repositories;
using HedgehogPanel.Infrastructure.Persistence.PostgreSQL;
using HedgehogPanel.Infrastructure.Logging;
using HedgehogPanel.Infrastructure.Configuration;
using HedgehogPanel.Infrastructure.Daemon;
using HedgehogPanel.Infrastructure.Persistence.Store;
using HedgehogPanel.Infrastructure.Security;
using HedgehogPanel.Infrastructure.Exceptions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics;
using DotNetEnv;
using Microsoft.AspNetCore.RateLimiting;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.HostFiltering;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace HedgehogPanel.Extensions;

public static class HedgehogStartupExtensions
{
    public static WebApplicationBuilder AddHedgehogServices(this WebApplicationBuilder builder, string[] args)
    {
        try
        {
            Env.Load();
        }
        catch { /* ignore */ }

        var config = ConfigLoader.Load(args);
        builder.Services.AddSingleton(config);

        InitializeSerilog(config);
        
        var logger = HedgehogLogger.ForContext<WebApplicationBuilder>();
        logger.Information("Starting Hedgehog Panel Web Application...");
        logger.Information("Environment: {Environment}", Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT"));
        logger.Information("Content Root Path: {ContentRootPath}", builder.Environment.ContentRootPath);
        logger.Information("Web Root Path: {WebRootPath}", Path.Combine(builder.Environment.ContentRootPath, "Web", "wwwroot"));

        builder.WebHost.ConfigureKestrel(options =>
        {
            if (System.Net.IPAddress.TryParse(config.Server.ListenAddress, out var addr))
                options.Listen(addr, config.Server.Port);
            else
                options.ListenAnyIP(config.Server.Port);
        });
        logger.Information("Builder initialized. Listening on {Address}:{Port}", config.Server.ListenAddress, config.Server.Port);
        
        builder.Host.UseSerilog();

        ConfigureAllowedHosts(builder, config, logger);
        builder.Services.AddReverseProxySupport(config, logger);

        if (config.Security.Cors.Enabled && config.Security.Cors.AllowedOrigins.Length == 0)
        {
            logger.Warning("CORS is enabled but no origins are allowed; cross-origin requests stay blocked.");
        }
        else if (config.Security.Cors.Enabled)
        {
            if (config.Security.Cors.AllowedOrigins.Contains("*"))
            {
                logger.Warning("CORS allows any origin. Name the origins that may call the API instead of '*'.");
            }

            builder.Services.AddCors(options =>
            {
                options.AddDefaultPolicy(policy =>
                {
                    policy.WithOrigins(config.Security.Cors.AllowedOrigins)
                          .AllowAnyMethod()
                          .AllowAnyHeader();
                    if (!config.Security.Cors.AllowedOrigins.Contains("*"))
                    {
                        policy.AllowCredentials();
                    }
                });
            });
        }

        if (!config.Daemon.UseTls)
        {
            logger.Warning("Daemon.UseTls is off: tokens travel to daemons in plain text. Use this only with daemons run " +
                           "with tls_mode = \"disabled\" for local development.");
        }

        if (config.Daemon.AllowInsecureConnections)
        {
            logger.Warning("Daemon.AllowInsecureConnections is on: certificates of daemons are not checked, " +
                           "so anyone between the panel and a daemon can pose as the daemon.");
        }

        // Created here, so a list that cannot be read stops startup.
        builder.Services.AddSingleton(new DaemonAddressPolicy(config.Daemon));
        if (!string.IsNullOrWhiteSpace(config.Daemon.AllowedNetworks) || !string.IsNullOrWhiteSpace(config.Daemon.DeniedNetworks))
        {
            logger.Information("Addresses for daemons: allowed {Allowed}, denied {Denied}",
                string.IsNullOrWhiteSpace(config.Daemon.AllowedNetworks) ? "any" : config.Daemon.AllowedNetworks,
                string.IsNullOrWhiteSpace(config.Daemon.DeniedNetworks) ? "none" : config.Daemon.DeniedNetworks);
        }

        logger.Information("Configuring services...");

        // Database configuration
        if (string.IsNullOrEmpty(config.Database.Username)) throw new InvalidOperationException("DB_USER (Database.Username) must be set.");
        if (string.IsNullOrEmpty(config.Database.Password)) throw new InvalidOperationException("DB_PASSWORD (Database.Password) must be set.");
        if (string.IsNullOrEmpty(config.Database.Name)) throw new InvalidOperationException("DB_NAME (Database.Name) must be set.");
        ClientNetwork.Validate(config.Security.RateLimit);
        
        var connectionString = config.Database.ConnectionString;
        WarnIfDatabaseTrafficMayBePlain(config.Database, logger);

        builder.Services.AddSingleton<NpgsqlDataSource>(_ => NpgsqlDataSource.Create(connectionString));
        builder.Services.AddSingleton<IDbConnectionFactory, NpgsqlConnectionFactory>();

        builder.Services.AddSingleton<DatabaseLoggerService>();
        builder.Services.AddSingleton<ILoggerService>(sp => sp.GetRequiredService<DatabaseLoggerService>());
        // The static loggers get the application's database logger in UseHedgehogMiddleware,
        // before the first request; they look it up when they record an event.

        builder.Services.AddSingleton<IInMemoryStore, InMemoryStore>();
        builder.Services.AddSingleton<IDataProvider, DataProvider>();
        
        // Logical layers registration
        builder.Services.AddSingleton<IAccountRepository, AccountRepository>();
        builder.Services.AddSingleton<IUserSessionRepository, UserSessionRepository>();
        builder.Services.AddSingleton<IKnownAddressRepository, KnownAddressRepository>();
        builder.Services.AddSingleton<IServerRepository, ServerRepository>();
        // The schema first: everything after it may rely on the current tables and columns.
        builder.Services.AddHostedService<SchemaMigrationStartup>();

        // Daemon tokens and two-factor secrets are encrypted in the database with a key kept outside it.
        builder.Services.AddSingleton<SecretKey>();
        builder.Services.AddSingleton<ISecretProtector, AesGcmSecretProtector>();
        builder.Services.AddSingleton<INodeRepository, NodeRepository>();
        builder.Services.AddSingleton<ITwoFactorRepository, TwoFactorRepository>();
        builder.Services.AddHostedService<DaemonTokenEncryption>();
        builder.Services.AddSingleton<IGroupRepository, GroupRepository>();
        builder.Services.AddSingleton<ISecurityEventRepository, SecurityEventRepository>();

        // Settings administrators change in the panel, loaded before the first request.
        builder.Services.AddSingleton<IPanelSettingsRepository, PanelSettingsRepository>();
        builder.Services.AddSingleton<PanelSettings>();
        builder.Services.AddSingleton<IPanelSettings>(sp => sp.GetRequiredService<PanelSettings>());
        builder.Services.AddHostedService(sp => sp.GetRequiredService<PanelSettings>());
        builder.Services.AddSingleton<IStaySignedInRepository, StaySignedInRepository>();

        // Loaded as a hosted service, so a pepper setting that would lock accounts out stops startup.
        builder.Services.AddSingleton<PasswordPepper>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<PasswordPepper>());
        builder.Services.AddSingleton<IPasswordHasher, BcryptPasswordHasher>();
        builder.Services.AddSingleton<PasswordPolicy>();
        builder.Services.AddSingleton<PasswordChangeLimiter>();

        // Demo or production, and the first-run setup. The initializer runs after the pepper, so
        // the default accounts are hashed with the right settings, and before the first request.
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<IPanelModeProvider, PanelModeProvider>();
        builder.Services.AddSingleton<FirstRunSetup>();
        builder.Services.AddHostedService<PanelModeInitializer>();
        builder.Services.AddHostedService<SetupAnnouncer>();

        // Short addresses (1.22.3, web.db1.alice). Filled in after the initializer, so the demo
        // accounts and servers it creates get theirs too.
        builder.Services.AddSingleton<ILocalIdRepository, LocalIdRepository>();
        builder.Services.AddSingleton<ILocalIdRegistry, LocalIdRegistry>();
        builder.Services.AddSingleton<ILocalIdResolver, LocalIdResolver>();
        builder.Services.AddHostedService<LocalIdBackfill>();

        builder.Services.AddSingleton<IAccountService, AccountService>();
        builder.Services.AddSingleton<IServerService, ServerService>();
        builder.Services.AddSingleton<IGroupService, GroupService>();

        // One instance in both roles: the hosted service resolves the identity at
        // startup, and IPanelIdentityProvider hands that same instance to callers.
        builder.Services.AddSingleton<IPanelIdentityStore, FilePanelIdentityStore>();
        builder.Services.AddSingleton<PanelIdentityProvider>();
        builder.Services.AddSingleton<IPanelIdentityProvider>(sp => sp.GetRequiredService<PanelIdentityProvider>());
        builder.Services.AddHostedService(sp => sp.GetRequiredService<PanelIdentityProvider>());

        // gRPC client factory for daemon communication
        builder.Services.AddSingleton<IDaemonGrpcClientFactory, DaemonGrpcClientFactory>();
        builder.Services.AddSingleton<IDaemonCertificateAuthorities, DaemonCertificateAuthorityStore>();
        builder.Services.AddSingleton<INodeDaemonService, NodeDaemonService>();
        builder.Services.AddSingleton<INodeConnectionService, NodeConnectionService>();
        builder.Services.AddHostedService<NodeHealthPoller>();

        logger.Information("Database services and repositories registered.");

        // The panel's web root, shared by the request limit and the static file middleware so both
        // agree on which files exist.
        var webRoot = new PanelWebRoot(new PhysicalFileProvider(Path.Combine(builder.Environment.ContentRootPath, "Web", "wwwroot")));
        builder.Services.AddSingleton(webRoot);

        // Rate Limiting configuration
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = async (context, token) =>
            {
                // Refused requests are not limited themselves, so they are recorded once per
                // client and window; a flood then costs no database write per request.
                var ip = context.HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                await context.HttpContext.RequestServices.GetRequiredService<SecurityEventThrottle>().LogAsync(new SecurityEvent(
                    "Security.RateLimited",
                    null,
                    null,
                    ip,
                    context.HttpContext.Request.Headers["User-Agent"],
                    false,
                    new { path = context.HttpContext.Request.Path.ToString(), signal = "Rate limit exceeded" }
                ));

                context.HttpContext.Response.ContentType = "application/json";
                var retryAfter = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var ra) ? ra.TotalSeconds : (double?)null;
                if (retryAfter.HasValue)
                {
                    context.HttpContext.Response.Headers["Retry-After"] = Math.Ceiling(retryAfter.Value).ToString();
                }
                var payload = System.Text.Json.JsonSerializer.Serialize(new { error = "Too many requests. Please try again later." });
                await context.HttpContext.Response.WriteAsync(payload, token);
            };

            options.GlobalLimiter = RequestRateLimits.Create(config.Security.RateLimit, webRoot.Files);

            options.AddPolicy("LoginRateLimit", httpContext =>
            {
                var ip = ClientNetwork.KeyOf(httpContext.Connection.RemoteIpAddress, config.Security.RateLimit);
                return RateLimitPartition.GetSlidingWindowLimiter($"login:{ip}", _ => new SlidingWindowRateLimiterOptions
                {
                    PermitLimit = 10,
                    Window = TimeSpan.FromMinutes(5),
                    SegmentsPerWindow = 5,
                    QueueLimit = 0,
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst
                });
            });

            // The second step of signing in, apart from the first one: each sign-in needs both. What keeps
            // codes from being guessed is WrongCodeLimit, which counts for the account.
            options.AddPolicy(AuthEndpoints.CodeRateLimitPolicy, httpContext =>
            {
                var ip = ClientNetwork.KeyOf(httpContext.Connection.RemoteIpAddress, config.Security.RateLimit);
                return RateLimitPartition.GetSlidingWindowLimiter($"code:{ip}", _ => new SlidingWindowRateLimiterOptions
                {
                    PermitLimit = 10,
                    Window = TimeSpan.FromMinutes(5),
                    SegmentsPerWindow = 5,
                    QueueLimit = 0,
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst
                });
            });

            // Changing one's own password or two-factor authentication: the same as for signing in, but counted apart from it.
            options.AddPolicy(AccountEndpoints.RateLimitPolicy, httpContext =>
            {
                var ip = ClientNetwork.KeyOf(httpContext.Connection.RemoteIpAddress, config.Security.RateLimit);
                return RateLimitPartition.GetSlidingWindowLimiter($"password:{ip}", _ => new SlidingWindowRateLimiterOptions
                {
                    PermitLimit = 10,
                    Window = TimeSpan.FromMinutes(5),
                    SegmentsPerWindow = 5,
                    QueueLimit = 0,
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst
                });
            });

            // Changes to nodes, and calls that make the panel contact a daemon. The Nodes page lists
            // at most 100 nodes, so even pinging or opening every one of them within five minutes
            // stays below this; a script trying out addresses through the panel does not.
            options.AddPolicy(NodeEndpoints.RateLimitPolicy, httpContext =>
            {
                var ip = ClientNetwork.KeyOf(httpContext.Connection.RemoteIpAddress, config.Security.RateLimit);
                return RateLimitPartition.GetSlidingWindowLimiter($"nodes:{ip}", _ => new SlidingWindowRateLimiterOptions
                {
                    PermitLimit = 120,
                    Window = TimeSpan.FromMinutes(5),
                    SegmentsPerWindow = 5,
                    QueueLimit = 0,
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst
                });
            });

            // Setup codes: on top of five wrong codes replacing the code, one address cannot keep trying.
            options.AddPolicy(SetupEndpoints.RateLimitPolicy, httpContext =>
            {
                var ip = ClientNetwork.KeyOf(httpContext.Connection.RemoteIpAddress, config.Security.RateLimit);
                return RateLimitPartition.GetSlidingWindowLimiter($"setup:{ip}", _ => new SlidingWindowRateLimiterOptions
                {
                    PermitLimit = 20,
                    Window = TimeSpan.FromMinutes(5),
                    SegmentsPerWindow = 5,
                    QueueLimit = 0,
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst
                });
            });
        });

        builder.Services.AddHttpClient("FontProxy", client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("HedgehogPanel/1.0 FontProxy");
            client.Timeout = System.TimeSpan.FromSeconds(10);
        });

        builder.Services.AddMemoryCache();
        builder.Services.AddSingleton<SecurityEventThrottle>();
        builder.Services.AddHostedService<SecurityEventThrottleFlush>();
        builder.Services.AddHostedService<AuditLogRetention>();
        builder.Services.AddHostedService<SessionCleanup>();
        builder.Services.AddHostedService<KnownAddressCleanup>();
        // One instance: it keeps the failed sign-ins in memory.
        builder.Services.AddSingleton<IAccountLockoutService, AccountLockoutService>();
        builder.Services.AddSingleton<TrustedClients>();
        builder.Services.AddSingleton<PendingSignIns>();
        builder.Services.AddSingleton<TwoFactorSetups>();

        logger.Information("Setting up authentication and authorization...");
        // The keys that protect the session cookie and the antiforgery tokens outlive the process.
        builder.Services.AddPersistentDataProtection();

        // Sessions live only in an HttpOnly cookie. There are no bearer tokens, so there is no
        // signing secret that could leak and let someone mint a session.
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                options.LoginPath = "/html/login.html";
                options.Cookie.Name = CookieName(builder.Environment, "HedgehogAuth");
                options.Cookie.Path = "/";
                options.Cookie.HttpOnly = true;
                options.Cookie.SameSite = builder.Environment.IsDevelopment() ? SameSiteMode.Lax : SameSiteMode.Strict;
                options.Cookie.SecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
                options.SlidingExpiration = true;
                // Every cookie is checked against its session and its account, so signing out, or
                // deleting, locking or changing the account, ends the session at once.
                options.EventsType = typeof(SessionCookieEvents);
            });
        builder.Services.AddSingleton<SessionCookieEvents>();

        builder.Services.AddAuthorization(options =>
        {
            options.FallbackPolicy = new AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser()
                .Build();
        });
        
        builder.Services.AddAntiforgery(options =>
        {
            options.HeaderName = "X-CSRF-Token";
            options.Cookie.Name = CookieName(builder.Environment, "HedgehogCsrf");
            options.Cookie.Path = "/";
            // Secure is added by the cookie policy in UseHedgehogMiddleware. With SecurePolicy.Always
            // here, the service would throw on every request that does not look like HTTPS to the panel,
            // such as those through a proxy it does not trust.
        });

        return builder;
    }

    public static WebApplication UseHedgehogMiddleware(this WebApplication app)
    {
        var config = app.Services.GetRequiredService<HedgehogConfig>();
        var logger = HedgehogLogger.ForContext<WebApplication>();

        // First of all, so every middleware below sees the client instead of a reverse proxy.
        app.UseReverseProxySupport(config, app.Environment.IsDevelopment());

        // Before anything that sets or deletes a cookie. Outside Development browsers get every one as
        // Secure, whether or not the panel can tell that they came over HTTPS: a proxy may not say.
        if (!app.Environment.IsDevelopment())
        {
            app.UseCookiePolicy(new CookiePolicyOptions { Secure = CookieSecurePolicy.Always });
        }

        // Initialize static logger with database logger
        var dbLogger = app.Services.GetRequiredService<DatabaseLoggerService>();
        HedgehogLogger.Initialize(dbLogger);
        logger.Information("HedgehogLogger initialized with DatabaseLoggerService.");

        // Content Security Policy (CSP) and other security headers
        app.UseSecurityHeaders();

        // Archived old frontend lives under wwwroot/old but must never be served
        app.Use(async (context, next) =>
        {
            var p = context.Request.Path;
            if (p.StartsWithSegments("/old") || p.StartsWithSegments("/html/old"))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                if (!await TryServeErrorPageAsync(context, StatusCodes.Status403Forbidden))
                {
                    await context.Response.WriteAsync("Forbidden");
                }
                return;
            }
            await next();
        });

        app.UseSerilogRequestLogging();
        if (config.Security.Cors.Enabled && config.Security.Cors.AllowedOrigins.Length > 0)
        {
            app.UseCors();
        }

        app.UseExceptionHandler(errApp =>
        {
            errApp.Run(async context =>
            {
                var error = context.Features.Get<IExceptionHandlerFeature>()?.Error;

                var (statusCode, message) = error switch
                {
                    DatabaseConnectionException => (
                        StatusCodes.Status503ServiceUnavailable,
                        "The service is temporarily unavailable. Please try again later."),
                    _ => (
                        StatusCodes.Status500InternalServerError,
                        "An error occurred while processing your request.")
                };

                logger.Error(error!, "Unhandled exception for {Method} {Path} -> {StatusCode}.",
                    context.Request.Method, context.Request.Path, statusCode);

                context.Response.StatusCode = statusCode;
                if (statusCode == StatusCodes.Status503ServiceUnavailable)
                {
                    context.Response.Headers["Retry-After"] = "30";
                }

                // Prefer the styled HTML error page for browser requests; fall back to JSON.
                if (!await TryServeErrorPageAsync(context, statusCode))
                {
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsJsonAsync(new { error = message, status = statusCode });
                }
            });
        });

        app.UseStatusCodePages(async statusContext =>
        {
            var ctx = statusContext.HttpContext;
            await TryServeErrorPageAsync(ctx, ctx.Response.StatusCode);
        });

        app.UseRateLimiter();
        app.UseAuthentication();

        // Unauthorized access logging middleware
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/api/admin"))
            {
                var isAuthenticated = context.User?.Identity?.IsAuthenticated == true;
                var isAdmin = isAuthenticated && (context.User.IsInRole("Admin") || context.User.Claims.Any(c => c.Type == ClaimTypes.Role && c.Value == "Admin"));
                if (!isAdmin)
                {
                    var username = context.User?.FindFirst("username")?.Value ?? context.User?.Identity?.Name ?? "Anonymous";
                    var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                    var attempt = new SecurityEvent(
                        "Security.UnauthorizedAccessAttempt",
                        null,
                        null,
                        ip,
                        context.Request.Headers["User-Agent"],
                        false,
                        new { username, path = context.Request.Path.ToString() }
                    );

                    // Once per client, user and window, in the log file as in the database:
                    // each request would otherwise be a write.
                    if (context.RequestServices.GetRequiredService<SecurityEventThrottle>().ShouldRecord(attempt, username))
                    {
                        logger.Warning("Unauthorized access attempt to Admin API by {User}. Authenticated={Authenticated}", username, isAuthenticated);
                        await logger.LogSecurityEventAsync(attempt);
                    }
                }
            }
            await next();
        });

        // Page protection middleware
        app.Use(async (context, next) =>
        {
            var path = context.Request.Path;
            bool isApi = path.StartsWithSegments("/api");
            bool isLoginPage = path.Equals("/html/login.html", StringComparison.OrdinalIgnoreCase);
            bool isSetupPage = path.Equals("/html/setup.html", StringComparison.OrdinalIgnoreCase);
            bool isCss = path.StartsWithSegments("/html/css") || path.Value?.EndsWith(".css", StringComparison.OrdinalIgnoreCase) == true;
            bool isJs = path.StartsWithSegments("/html/js") || path.Value?.EndsWith(".js", StringComparison.OrdinalIgnoreCase) == true;
            bool isAsset = isCss || isJs || path.StartsWithSegments("/favicon.ico") || path.StartsWithSegments("/html/images") || path.StartsWithSegments("/html/assets");

            var isAuthenticated = context.User?.Identity?.IsAuthenticated == true;

            if (!isApi)
            {
                if (!isAuthenticated)
                {
                    if (path == "/" || (path.StartsWithSegments("/html") && !isLoginPage && !isSetupPage && !isAsset))
                    {
                        context.Response.Redirect("/html/login.html");
                        return;
                    }
                }
                else
                {
                    if (isLoginPage)
                    {
                        context.Response.Redirect("/");
                        return;
                    }
                }
            }

            await next();
        });

        // After the redirects above, which show no form, and before anything that sets a cookie or
        // reads the request's body.
        app.UseHttpsRequirement(config);

        app.UseAntiforgery();

        // Antiforgery validation middleware
        app.Use(async (context, next) =>
        {
            var path = context.Request.Path;
            var method = context.Request.Method;
            var isApi = path.StartsWithSegments("/api");
            var isStateChanging = method == "POST" || method == "PUT" || method == "PATCH" || method == "DELETE";

            if (isApi && isStateChanging)
            {
                var antiforgery = context.RequestServices.GetRequiredService<Microsoft.AspNetCore.Antiforgery.IAntiforgery>();
                try
                {
                    await antiforgery.ValidateRequestAsync(context);
                }
                catch (Microsoft.AspNetCore.Antiforgery.AntiforgeryValidationException)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await context.Response.WriteAsJsonAsync(new { error = "Antiforgery token validation failed." });
                    return;
                }
            }
            await next();
        });

        // Antiforgery token distribution middleware
        app.Use(async (context, next) =>
        {
            var antiforgery = context.RequestServices.GetRequiredService<Microsoft.AspNetCore.Antiforgery.IAntiforgery>();
            var tokens = antiforgery.GetAndStoreTokens(context);
            // Scripts may read this one on purpose: the pages find it by this name and send it back in
            // the X-CSRF-Token header. It is worth nothing without the HttpOnly cookie it belongs to.
            context.Response.Cookies.Append("XSRF-TOKEN", tokens.RequestToken!, 
                new CookieOptions { HttpOnly = false, SameSite = SameSiteMode.Strict, Secure = !app.Environment.IsDevelopment() });
            await next();
        });

        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = app.Services.GetRequiredService<PanelWebRoot>().Files,
            RequestPath = RequestRateLimits.StaticFilesPath
        });

        app.UseAuthorization();

        // Endpoints
        app.MapGet("/", async (HttpContext ctx, IWebHostEnvironment env) =>
        {
            if (ctx.User?.Identity?.IsAuthenticated == true)
            {
                var indexPath = Path.Combine(env.ContentRootPath, "Web", "wwwroot", "index.html");
                var html = await File.ReadAllTextAsync(indexPath);
                return Results.Content(html, "text/html; charset=utf-8");
            }
            return Results.Redirect("/html/login.html");
        }).AllowAnonymous();

        app.MapGet("/error", (HttpContext ctx) =>
        {
            var exception = ctx.Features.Get<IExceptionHandlerFeature>()?.Error;
            if (app.Environment.IsDevelopment())
            {
                return Results.Problem(
                    title: "An error occurred while processing your request.",
                    detail: exception?.ToString(),
                    statusCode: 500);
            }
            return Results.Problem(
                title: "An error occurred while processing your request.",
                statusCode: 500);
        }).AllowAnonymous();

        app.MapGet("/html/login.html", async (HttpContext ctx, IWebHostEnvironment env, FirstRunSetup setup) =>
        {
            // Nobody can sign in as an administrator until the first one exists.
            if (setup.IsRequired) return Results.Redirect("/html/setup.html");
            return await PageWithNonceAsync(ctx, env, "login.html");
        }).AllowAnonymous().RequireHttps();

        app.MapGet("/html/setup.html", async (HttpContext ctx, IWebHostEnvironment env, FirstRunSetup setup) =>
        {
            if (!setup.IsRequired) return Results.Redirect("/html/login.html");
            return await PageWithNonceAsync(ctx, env, "setup.html");
        }).AllowAnonymous().RequireHttps();
        
        if (app.Environment.IsDevelopment())
        {
            app.MapGet("/dev/status/{code:int}", (int code) => Results.StatusCode(code)).AllowAnonymous();
        }

        app.MapApi();

        return app;
    }

    /// <summary>
    /// The name a cookie goes by. Outside Development it starts with <c>__Host-</c>, which makes browsers
    /// take it only as Secure, for all paths and for this host alone, so no other host of the same
    /// domain can set one in its place.
    /// </summary>
    internal static string CookieName(IHostEnvironment environment, string name) =>
        environment.IsDevelopment() ? name : "__Host-" + name;

    /// <summary>
    /// Serves the sign-in or the setup page from wwwroot with this request's CSP nonce on its inline script,
    /// which the Content-Security-Policy would block otherwise.
    /// </summary>
    private static async Task<IResult> PageWithNonceAsync(HttpContext ctx, IWebHostEnvironment env, string fileName)
    {
        var html = await File.ReadAllTextAsync(Path.Combine(env.ContentRootPath, "Web", "wwwroot", fileName));
        var nonce = ctx.Items[SecurityHeaders.NonceItem]?.ToString() ?? "";
        html = html.Replace("<script>", $"<script nonce=\"{nonce}\">");
        // Anyone can open the sign-in and setup pages, but search engines have no reason to list them.
        ctx.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        return Results.Content(html, "text/html; charset=utf-8");
    }

    /// <summary>
    /// Writes the static HTML error page for <paramref name="statusCode"/> (from wwwroot/error-pages)
    /// to the response. Only browser (non-API) requests receive HTML; returns false for API paths or
    /// when no page exists for the code, so the caller can fall back to a machine-readable response.
    /// </summary>
    private static async Task<bool> TryServeErrorPageAsync(HttpContext context, int statusCode)
    {
        if (context.Request.Path.StartsWithSegments("/api"))
            return false;

        var env = context.RequestServices.GetRequiredService<IWebHostEnvironment>();
        var pagePath = Path.Combine(env.ContentRootPath, "Web", "wwwroot", "error-pages", $"{statusCode}.html");
        if (!File.Exists(pagePath))
            return false;

        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.SendFileAsync(pagePath);
        return true;
    }

    /// <summary>
    /// Feeds <see cref="SecurityConfig.AllowedHosts"/> to ASP.NET Core's host filtering, which
    /// refuses requests whose Host header names anything else. The framework adds the middleware
    /// itself; without these options it would fall back to allowing every host.
    /// </summary>
    private static void ConfigureAllowedHosts(WebApplicationBuilder builder, HedgehogConfig config, ILoggerService logger)
    {
        var hosts = (config.Security.AllowedHosts ?? string.Empty)
            .Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (hosts.Length == 0)
        {
            hosts = new SecurityConfig().AllowedHosts.Split(';');
            logger.Warning("Security.AllowedHosts is empty; only {Hosts} are allowed.", string.Join(";", hosts));
        }

        if (hosts.Contains("*"))
        {
            logger.Warning("Security.AllowedHosts allows any host. Name the host names the panel is reached by instead of '*'.");
        }
        else
        {
            logger.Information("Allowed hosts: {Hosts}", string.Join(";", hosts));
        }

        builder.Services.Configure<HostFilteringOptions>(options => options.AllowedHosts = hosts);
    }

    /// <summary>
    /// Warns when the database looks like it is on another network but TLS is not required. A
    /// name without a dot (such as a Docker service) or a private address counts as local.
    /// </summary>
    private static void WarnIfDatabaseTrafficMayBePlain(DatabaseConfig database, ILoggerService logger)
    {
        var mode = (database.SslMode ?? "Prefer").Trim().ToLowerInvariant();
        if (mode is "require" or "verifyca" or "verify-ca" or "verifyfull" or "verify-full") return;

        var host = database.Host.Trim();
        bool remote;
        if (System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var address))
        {
            remote = !System.Net.IPAddress.IsLoopback(address) && !IsPrivate(address);
        }
        else
        {
            remote = host.Contains('.') && !host.Equals("localhost", StringComparison.OrdinalIgnoreCase);
        }

        if (remote)
        {
            logger.Warning("The database at {Host} is reached without requiring TLS (Database.SslMode {Mode}). " +
                           "Set DB_SSL_MODE=Require, or VerifyFull with DB_ROOT_CERT, when it is on another network.",
                host, database.SslMode ?? "Prefer");
        }
    }

    private static bool IsPrivate(System.Net.IPAddress address)
    {
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            return address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal;

        var b = address.GetAddressBytes();
        return b[0] == 10
               || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
               || (b[0] == 192 && b[1] == 168)
               || (b[0] == 100 && b[1] >= 64 && b[1] <= 127); // carrier-grade NAT, also used by Tailscale
    }

    private static void InitializeSerilog(HedgehogConfig config)
    {
        try
        {
            var loggerConfig = new LoggerConfiguration()
                .MinimumLevel.Is(Enum.TryParse<Serilog.Events.LogEventLevel>(config.Logging.Level, true, out var level) ? level : Serilog.Events.LogEventLevel.Information)
                .Enrich.FromLogContext()
                .Enrich.WithMachineName()
                .Enrich.WithThreadId()
                // Last, so it also covers properties the other enrichers added.
                .Enrich.With<ControlCharacterEnricher>();

            if (config.Logging.LogToConsole)
            {
                loggerConfig.WriteTo.Console(
                    restrictedToMinimumLevel: Serilog.Events.LogEventLevel.Debug,
                    outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level}] ({SourceContext}) {Message:lj}{NewLine}{Exception}"
                );
            }

            if (config.Logging.LogToFile)
            {
                loggerConfig.WriteTo.File(
                    config.Logging.File.Path.Replace("{Date}", ""),
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: config.Logging.File.MaxFiles,
                    fileSizeLimitBytes: config.Logging.File.MaxSizeMB * 1024 * 1024,
                    shared: true,
                    restrictedToMinimumLevel: Serilog.Events.LogEventLevel.Debug,
                    outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level}] ({SourceContext}) {Message:lj}{NewLine}{Exception}"
                );
            }

            Log.Logger = loggerConfig.CreateLogger();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to initialize logger: {ex}");
        }
    }
}