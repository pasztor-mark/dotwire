using Dotwire;
using Dotwire.Api;
using Dotwire.Auth;
using Dotwire.Configuration;
using Dotwire.Crypto;
using Dotwire.Data;
using Dotwire.Readiness;
using Dotwire.Nats;
using Dotwire.Realtime;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using NATS.Client.Core;
using NATS.Client.JetStream;
using Npgsql;
using System.Security.Claims;
using System.Threading.RateLimiting;

if (args is ["--healthcheck", ..])
    return await HealthProbe.RunAsync(new HttpClient { Timeout = TimeSpan.FromSeconds(3) }, HealthProbe.DefaultUri());

DotNetEnv.Env.TraversePath().Load();

var builder = WebApplication.CreateSlimBuilder(args);
builder.WebHost.UseKestrelHttpsConfiguration();
builder.Services.Configure<DotwireOptions>(builder.Configuration.GetSection(DotwireOptions.SectionName));
builder.Services.Configure<NatsOptions>(builder.Configuration.GetSection(NatsOptions.SectionName));
builder.Services.Configure<PostgresOptions>(builder.Configuration.GetSection(PostgresOptions.SectionName));
builder.Services.Configure<EncryptionOptions>(builder.Configuration.GetSection(EncryptionOptions.SectionName));
builder.Services.Configure<WebhooksOptions>(builder.Configuration.GetSection(WebhooksOptions.SectionName));
builder.Services.Configure<SseOptions>(builder.Configuration.GetSection(SseOptions.SectionName));
builder.Services.Configure<RateLimitOptions>(builder.Configuration.GetSection(RateLimitOptions.SectionName));
builder.Services.Configure<RetentionOptions>(builder.Configuration.GetSection(RetentionOptions.SectionName));
builder.Services.Configure<CompressionOptions>(builder.Configuration.GetSection(CompressionOptions.SectionName));
builder.Services.Configure<ComplianceOptions>(builder.Configuration.GetSection(ComplianceOptions.SectionName));
builder.Services.Configure<AccessLogOptions>(builder.Configuration.GetSection(AccessLogOptions.SectionName));
builder.Services.Configure<AuthOptions>(builder.Configuration.GetSection(AuthOptions.SectionName));
builder.Services.AddSingleton<ILsnSource, PostgresLsnSource>();
builder.Services.AddSingleton<MessageCipher>();

var dotwireOptions = builder.Configuration.GetSection(DotwireOptions.SectionName).Get<DotwireOptions>() ??
                     new DotwireOptions();
LogSwitches.Apply(builder.Logging, dotwireOptions, builder.Configuration);
Telemetry.Apply(builder.Services, dotwireOptions, builder.Configuration["OTEL_SERVICE_NAME"]);
builder.WebHost.ConfigureKestrel(k => { k.Limits.MaxRequestBodySize = dotwireOptions.MaxRequestBodyBytes; k.Limits.MaxRequestLineSize = 64 * 1024; k.Limits.MaxRequestHeadersTotalSize = 64 * 1024; k.Limits.Http2.MaxRequestHeaderFieldSize = 64 * 1024; });
builder.WebHost.UseSockets(o => { o.Backlog = 65535; o.UnsafePreferInlineScheduling = dotwireOptions.Kestrel.PreferInlineScheduling; });

var bootLoggers = LoggerFactory.Create(b =>
{
    b.AddConsole();
    LogSwitches.Apply(b, dotwireOptions, builder.Configuration);
});
var authOptions = builder.Configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>() ?? new AuthOptions();
var keyRing = StartupRefusal.Guard(bootLoggers, () =>
{
    SigningKeyRing.RejectRemovedSettings(builder.Configuration.GetSection(AuthOptions.SectionName));
    return new SigningKeyRing(authOptions);
});
var ticketSecret = StartupRefusal.Guard(bootLoggers, () => TicketSecretRules.Resolve(authOptions, dotwireOptions.Role));

var webhooksOptions = builder.Configuration.GetSection(WebhooksOptions.SectionName).Get<WebhooksOptions>() ?? new WebhooksOptions();
var natsOptions = builder.Configuration.GetSection(NatsOptions.SectionName).Get<NatsOptions>() ?? new NatsOptions();
StartupRefusal.Guard(bootLoggers, () =>
{
    WebhookUrlRules.Validate(webhooksOptions, builder.Environment.IsDevelopment());
    AuthLookupRules.Validate(dotwireOptions);
    PublishRules.Validate(natsOptions);
    CompressionRules.Validate(
        builder.Configuration.GetSection(CompressionOptions.SectionName).Get<CompressionOptions>() ?? new CompressionOptions(),
        natsOptions);
    ComplianceRules.Validate(
        builder.Configuration.GetSection(ComplianceOptions.SectionName).Get<ComplianceOptions>() ?? new ComplianceOptions(),
        builder.Configuration.GetSection(RetentionOptions.SectionName).Get<RetentionOptions>() ?? new RetentionOptions());
    AccessLogRules.Validate(
        builder.Configuration.GetSection(AccessLogOptions.SectionName).Get<AccessLogOptions>() ?? new AccessLogOptions(),
        natsOptions,
        authOptions,
        builder.Configuration.GetSection(ComplianceOptions.SectionName).Get<ComplianceOptions>() ?? new ComplianceOptions());

    if (!builder.Environment.IsDevelopment())
    {
        TlsRules.ValidateConnection(builder.Configuration, natsOptions);
        TlsRules.ValidateEndpoints(builder.Configuration);
    }
});

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidIssuer = authOptions.Issuer,
            ValidAudience = authOptions.Audience,
            ValidAlgorithms = SlhDsaKeys.Algorithms,
            IssuerSigningKeyResolver = (_, _, kid, _) => keyRing.Resolve(kid),
            NameClaimType = "sub",
            ClockSkew = TimeSpan.FromSeconds(authOptions.ClockSkewSeconds),
        };
        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                var services = context.HttpContext.RequestServices;
                var outcome = ConnectCredentials.Apply(context, authOptions, services.GetRequiredService<ConnectTickets>());
                var transport = ConnectCredentials.TransportOf(context.HttpContext.Request.Path);
                var metrics = services.GetRequiredService<DotwireMetrics>();
                switch (outcome)
                {
                    case ConnectCredentialOutcome.TicketAccepted:
                        metrics.Connect(transport, "ticket");
                        break;
                    case ConnectCredentialOutcome.TokenRefused:
                        metrics.Rejection(transport, "token_connect_refused", "connect");
                        services.GetRequiredService<ConnectCredentialLog>().TokenRefused();
                        break;
                    case ConnectCredentialOutcome.TicketInvalid:
                    case ConnectCredentialOutcome.TicketExpired:
                    case ConnectCredentialOutcome.TicketReplayed:
                    case ConnectCredentialOutcome.TicketStoreFull:
                        metrics.Rejection(transport, outcome switch
                        {
                            ConnectCredentialOutcome.TicketExpired => "ticket_expired",
                            ConnectCredentialOutcome.TicketReplayed => "ticket_replayed",
                            ConnectCredentialOutcome.TicketStoreFull => "ticket_store_full",
                            _ => "ticket_invalid",
                        }, "connect");
                        services.GetRequiredService<ConnectCredentialLog>().TicketRefused(outcome);
                        break;
                }
                return Task.CompletedTask;
            },
            OnTokenValidated = context =>
            {
                var failure = TokenRules.Validate(context.Principal, authOptions, DateTimeOffset.UtcNow);
                if (failure is not null)
                {
                    context.Fail(failure);
                    return Task.CompletedTask;
                }
                var request = context.HttpContext.Request;
                if (TokenRules.IsConnectRoute(request.Method, request.Path))
                {
                    var services = context.HttpContext.RequestServices;
                    services.GetRequiredService<DotwireMetrics>().Connect(ConnectCredentials.TransportOf(request.Path), "token");
                    services.GetRequiredService<ConnectCredentialLog>().TokenAccepted();
                }
                return Task.CompletedTask;
            },
        };
    });
builder.Services.AddAuthorization();
builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.AddSingleton(sp => new ConnectTickets(ticketSecret, sp.GetRequiredService<TimeProvider>(), authOptions.ClockSkewSeconds));
builder.Services.AddSingleton<ConnectCredentialLog>();

var corsSettings = builder.Configuration.GetSection(CorsSettings.SectionName).Get<CorsSettings>() ?? new CorsSettings();
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.AllowAnyHeader().AllowAnyMethod();
        if (corsSettings.AllowedOrigins.Length > 0)
            policy.WithOrigins(corsSettings.AllowedOrigins);
        else
            policy.AllowAnyOrigin();
    });
});

builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, DotwireJsonContext.Default));

builder.Services.AddSingleton<HubExceptionUnwrapFilter>();
builder.Services.AddSingleton<HubRateLimitFilter>();
builder.Services.AddSignalR(options =>
{
    options.EnableDetailedErrors = false;
    options.KeepAliveInterval = TimeSpan.FromSeconds(30);
    options.ClientTimeoutInterval = TimeSpan.FromSeconds(60);
    options.AddFilter<HubExceptionUnwrapFilter>();
    options.AddFilter<HubRateLimitFilter>();
}).AddJsonProtocol(options =>
{
    options.PayloadSerializerOptions.TypeInfoResolverChain.Insert(0, DotwireJsonContext.Default);
});

// Token-bucket rate limits (spec §3.10). Partitioned by the `sub` claim; idle partitions are
// evicted by the runtime. Disabled buckets (Dotwire:RateLimits:Enabled=false) never reject.
builder.Services.AddRateLimiter(options =>
{
    options.OnRejected = async (context, ct) =>
    {
        var retryAfterSeconds = 1;
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
            retryAfterSeconds = (int)Math.Ceiling(retryAfter.TotalSeconds);
        await ApiResults.RateLimited(retryAfterSeconds).ExecuteAsync(context.HttpContext);
    };

    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
    {
        var rateLimits = httpContext.RequestServices.GetRequiredService<IOptions<RateLimitOptions>>().Value;
        if (!rateLimits.Enabled || httpContext.User.Identity?.IsAuthenticated == true)
            return RateLimitPartition.GetNoLimiter("authenticated");

        var bucket = rateLimits.Unauthenticated;
        return RateLimitPartition.GetTokenBucketLimiter($"ip:{httpContext.Connection.RemoteIpAddress}",
            _ => BucketOptions(bucket));
    });

    if (!dotwireOptions.HubSend.Enabled)
        AddUserBucketPolicy(options, "send", o => o.Send);
    AddUserBucketPolicy(options, "read", o => o.Read);
    AddUserBucketPolicy(options, "admin", o => o.Admin);
});

builder.Services.AddKeyedSingleton<NpgsqlDataSource>(PostgresDataSources.Read,
    (sp, _) => PostgresDataSources.Create(
        RequireConnectionString(sp.GetRequiredService<IConfiguration>(), "PostgresRead"), "read",
        noResetOnClose: true));
builder.Services.AddKeyedSingleton<NpgsqlDataSource>(PostgresDataSources.Write,
    (sp, _) => PostgresDataSources.Create(
        RequireConnectionString(sp.GetRequiredService<IConfiguration>(), "PostgresWrite"), "write"));

builder.Services.AddKeyedSingleton<NpgsqlDataSource>(PostgresDataSources.ProbeRead,
    (sp, _) => PostgresDataSources.CreateProbe(
        RequireConnectionString(sp.GetRequiredService<IConfiguration>(), "PostgresRead"),
        PostgresDataSources.ProbeRead));
builder.Services.AddKeyedSingleton<NpgsqlDataSource>(PostgresDataSources.ProbeWrite,
    (sp, _) => PostgresDataSources.CreateProbe(
        RequireConnectionString(sp.GetRequiredService<IConfiguration>(), "PostgresWrite"),
        PostgresDataSources.ProbeWrite));

builder.Services.AddSingleton<IAccessStore, PostgresAccessStore>();
if (dotwireOptions.AuthBatching.Enabled)
    builder.Services.AddSingleton<AccessLookupBatcher>();

builder.Services.AddSingleton(sp => new RoomAccessCheck(
    sp.GetRequiredService<IAccessStore>(),
    sp.GetRequiredService<DotwireMetrics>(),
    sp.GetService<AccessCache>(),
    sp.GetService<AccessLookupBatcher>()));

builder.Services.AddSingleton<INatsConnection>(sp =>
{
    var options = sp.GetRequiredService<IOptions<NatsOptions>>().Value;
    return new NatsConnection(new NatsOpts
    {
        Url = options.Url,
        TlsOpts = new NatsTlsOpts { CaFile = options.TlsCaFile },
    });
});
builder.Services.AddSingleton<INatsJSContext>(sp =>
    new NatsJSContext(sp.GetRequiredService<INatsConnection>()));
foreach (var stream in new[] { JetStreamGroupCommitter.Rooms, JetStreamGroupCommitter.AccessLog })
    builder.Services.AddKeyedSingleton(stream, (sp, _) =>
    {
        var connection = sp.GetRequiredService<INatsConnection>();
        return new JetStreamGroupCommitter(
            connection,
            sp.GetRequiredService<INatsJSContext>(),
            sp.GetRequiredService<DotwireMetrics>(),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("Dotwire.Nats.GroupCommit"),
            sp.GetRequiredService<IOptions<NatsOptions>>().Value.GroupCommit.Enabled,
            stream,
            connection.Opts.RequestTimeout,
            stream == JetStreamGroupCommitter.Rooms
                ? TimeSpan.FromMilliseconds(sp.GetRequiredService<IOptions<NatsOptions>>().Value.Publish.LatencyTargetMs)
                : TimeSpan.Zero);
    });
builder.Services.AddSingleton<RoomsStreamCache>();

builder.Services.AddSingleton<RoomHubLifetimeManager>();
builder.Services.AddSingleton<HubLifetimeManager<RoomHub>>(sp => sp.GetRequiredService<RoomHubLifetimeManager>());
builder.Services.AddSingleton<RoomInterestManager>();
builder.Services.AddSingleton<PresenceCoalescer>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<PresenceCoalescer>());
builder.Services.AddSingleton<TypingThrottle>();
builder.Services.AddSingleton<UserConnectionLimiter>();
builder.Services.AddSingleton<AuditPublisher>();
builder.Services.AddSingleton<AccessLogPublisher>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AccessLogPublisher>());

builder.Services.AddHttpClient(PresendWebhookClient.HttpClientName, client =>
        client.MaxResponseContentBufferSize = PresendWebhookClient.MaxResponseBytes)
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    });
builder.Services.AddSingleton<PresendWebhookClient>();
builder.Services.AddSingleton<SendRateLimiter>();
builder.Services.AddSingleton<PublishFailureLog>();
builder.Services.AddSingleton<MessageSend>();
builder.Services.AddSingleton<PostSendWebhookService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<PostSendWebhookService>());
builder.Services.AddSingleton<ErasureNoticePublisher>();

var nodeRole = dotwireOptions.Role;
if (dotwireOptions.AuthCacheSeconds > 0 && nodeRole is NodeRole.All or NodeRole.Api)
{
    builder.Services.TryAddSingleton(TimeProvider.System);
    builder.Services.AddSingleton<AccessCache>();
    builder.Services.AddHostedService<AccessCacheRevocationListener>();
}

if (nodeRole is NodeRole.All or NodeRole.Api)
{
    builder.Services.AddHostedService<PostgresWriterService>();
    builder.Services.AddHostedService<AuditWriterService>();
    builder.Services.AddHostedService<AccessLogWriterService>();
    builder.Services.AddHostedService<ErasureNotifierService>();
    builder.Services.AddHostedService<ErasureWorkerService>();
}

if (nodeRole is NodeRole.All or NodeRole.Gateway)
    builder.Services.AddHostedService<MembershipSweeper>();

builder.Services.AddSingleton<ReadinessState>();
builder.Services.AddHostedService(sp => new ReadinessService(
    sp.GetRequiredService<ReadinessState>(),
    ReadinessChecks.Build(sp),
    sp.GetRequiredService<ILogger<ReadinessService>>()));

var app = builder.Build();

if (!string.IsNullOrEmpty(webhooksOptions.PostSend.Url) && string.IsNullOrEmpty(webhooksOptions.Erasure.Url))
    app.Logger.LogWarning(
        "Dotwire:Webhooks:PostSend:Url is set without Dotwire:Webhooks:Erasure:Url; the postsend receiver is never told about erasures.");

if (dotwireOptions.MembershipSweepSeconds == 0 && authOptions.MaxTokenLifetimeMinutes == 0)
    app.Logger.LogWarning(
        "Dotwire:MembershipSweepSeconds and Auth:MaxTokenLifetimeMinutes are both 0; erasure cannot bound late sends from revoked sessions and waits 60 minutes before scanning.");

if (dotwireOptions.AuthCacheSeconds > 0 && !app.Services.GetRequiredService<IOptions<NatsOptions>>().Value.Enabled)
    app.Logger.LogWarning("Dotwire:AuthCacheSeconds is set but NATS is disabled; the auth cache stays off.");

if (nodeRole is NodeRole.All && TicketSecretRules.IsNodeLocal(authOptions))
    app.Logger.LogInformation(
        "Auth:TicketSecret is not set; connect tickets are valid on this node only. Set it on every node when more than one serves connections.");

var complianceOptions = app.Services.GetRequiredService<IOptions<ComplianceOptions>>().Value;
app.Logger.LogInformation(
    "Compliance: AllowChanges={AllowChanges} MinimumKeepDays={MinimumKeepDays} ErasureMode={ErasureMode}",
    complianceOptions.AllowChanges,
    complianceOptions.MinimumKeepDays,
    ErasureModes.ToWire(complianceOptions.Erasure.Mode));

app.UseCors();
app.Use((context, next) =>
{
    if (context.Request.ContentLength > dotwireOptions.MaxRequestBodyBytes)
    {
        context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
        return Task.CompletedTask;
    }

    return next(context);
});
app.Use(EncodedSlashRouteValues.Restore);
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();

if (nodeRole is NodeRole.All or NodeRole.Api)
{
    Messages.MapMessageEndpoints(app, dotwireOptions.HubSend.Enabled);
    Participants.MapParticipantEndpoints(app);
    Admin.MapAdminEndpoints(app);
    Audit.MapAuditEndpoints(app);
}

if (nodeRole is NodeRole.All or NodeRole.Gateway)
{
    app.MapHub<RoomHub>("/hub/rooms", options =>
    {
        options.Transports = HttpTransportType.WebSockets;
        options.CloseOnAuthenticationExpiration = true;
    }).RequireRateLimiting("read");
    Tickets.MapTicketEndpoint(app);
    Events.MapEventEndpoints(app);
}

app.MapGet("/healthz", () => Results.Ok()).DisableRateLimiting();
app.MapGet("/readyz", (ReadinessState readiness, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return readiness.IsReady ? Results.Ok() : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
}).DisableRateLimiting();

var postgres = app.Services.GetRequiredService<IOptions<PostgresOptions>>().Value;
try
{

    if (postgres.Migrate)
    {
        await MigrationRunner.RunAsync(
            RequireConnectionString(app.Configuration, "PostgresMigrator"),
            postgres.AppRolePassword,
            app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(MigrationRunner)));

        // Retention (spec §3.11): unset means leave whatever the API last set via PUT /admin/retention.
        var retentionDays = app.Services.GetRequiredService<IOptions<RetentionOptions>>().Value.MessagesDays;
        if (retentionDays.HasValue)
        {
            await using var dataSource =
                PostgresDataSources.Builder(RequireConnectionString(app.Configuration, "PostgresMigrator"), "migrator").Build();
            await using var conn = await dataSource.OpenConnectionAsync();
            await using var cmd = new NpgsqlCommand("SELECT set_message_retention($1)", conn);
            cmd.Parameters.AddWithValue(retentionDays.Value);
            await cmd.ExecuteScalarAsync();
        }

        {
            await using var dataSource =
                PostgresDataSources.Builder(RequireConnectionString(app.Configuration, "PostgresMigrator"), "migrator").Build();
            await using var conn = await dataSource.OpenConnectionAsync();
            await using var cmd = new NpgsqlCommand("SELECT set_access_log_retention($1)", conn);
            cmd.Parameters.AddWithValue(app.Services.GetRequiredService<IOptions<AccessLogOptions>>().Value
                .RetentionDays);
            await cmd.ExecuteScalarAsync();
        }

        var compressionDays = app.Services.GetRequiredService<IOptions<CompressionOptions>>().Value.AfterDays;
        if (compressionDays.HasValue)
        {
            await using var dataSource =
                PostgresDataSources.Builder(RequireConnectionString(app.Configuration, "PostgresMigrator"), "migrator").Build();
            await using var conn = await dataSource.OpenConnectionAsync();
            await MessageCompression.ApplyAsync(
                conn,
                compressionDays.Value,
                app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(MessageCompression)),
                CancellationToken.None);
        }
    }
}
catch (Exception ex) when (StartupRefusal.IsTlsHandshakeFailure(ex))
{
    StartupRefusal.Log(bootLoggers, StartupRefusal.PostgresTlsHint);
    throw;
}

var nats = app.Services.GetRequiredService<IOptions<NatsOptions>>().Value;
var accessLogOptions = app.Services.GetRequiredService<IOptions<AccessLogOptions>>().Value;
if (nats.Enabled)
{
    try
    {
        await JetStreamProvisioner.ProvisionAsync(
            app.Services.GetRequiredService<INatsJSContext>(),
            nats,
            app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(JetStreamProvisioner)),
            webhooks: webhooksOptions,
            accessLog: accessLogOptions);
    }
    catch (StartupRefusedException ex)
    {
        StartupRefusal.Log(bootLoggers, ex.Message);
        throw;
    }

    try
    {
        await app.Services.GetRequiredService<AuditPublisher>().PublishAsync(
            new AuditEvent("access_log.config", null, null, null, null, accessLogOptions.Enabled ? 1 : 0,
                DateTimeOffset.UtcNow),
            CancellationToken.None);
    }
    catch (Exception ex)
    {
        app.Logger.LogError("Access log config audit event could not be published ({ErrorType}): {Error}",
            ex.GetType().Name, ex.Message);
        app.Services.GetRequiredService<DotwireMetrics>().AuditUnavailable();
    }
}

await PostgresDataSources.WarmAsync(
    app.Services.GetRequiredKeyedService<NpgsqlDataSource>(PostgresDataSources.Read),
    new NpgsqlConnectionStringBuilder(RequireConnectionString(app.Configuration, "PostgresRead")).MinPoolSize,
    TimeSpan.FromSeconds(5),
    app.Logger);

app.Run();
return 0;

static string RequireConnectionString(IConfiguration configuration, string name) =>
    configuration.GetConnectionString(name)
    ?? throw new InvalidOperationException($"ConnectionStrings:{name} is not configured.");

static TokenBucketRateLimiterOptions BucketOptions(RateLimitBucketOptions bucket) => new()
{
    TokenLimit = bucket.PermitLimit,
    TokensPerPeriod = bucket.TokensPerPeriod,
    ReplenishmentPeriod = TimeSpan.FromSeconds(bucket.PeriodSeconds),
    AutoReplenishment = true,
    QueueLimit = 0,
    QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
};

// Per-user (sub claim) token-bucket policy. Disabled globally via Dotwire:RateLimits:Enabled=false.
static void AddUserBucketPolicy(RateLimiterOptions options, string name,
    Func<RateLimitOptions, RateLimitBucketOptions> selector)
{
    options.AddPolicy(name, httpContext =>
    {
        var rateLimits = httpContext.RequestServices.GetRequiredService<IOptions<RateLimitOptions>>().Value;
        if (!rateLimits.Enabled)
            return RateLimitPartition.GetNoLimiter("disabled");

        if (httpContext.User.Identity?.IsAuthenticated != true)
            return RateLimitPartition.GetNoLimiter("unauthenticated");

        var bucket = selector(rateLimits);
        var key = $"user:{httpContext.User.FindFirstValue("sub")}";
        return RateLimitPartition.GetTokenBucketLimiter(key, _ => BucketOptions(bucket));
    });
}

public partial class Program;