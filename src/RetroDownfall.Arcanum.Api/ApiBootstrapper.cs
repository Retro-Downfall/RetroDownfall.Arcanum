using System.Diagnostics;
using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using RetroDownfall.Arcanum.Api.Diagnostics;
using Microsoft.AspNetCore.HostFiltering;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using RetroDownfall.Arcanum.Api.A2A;
using RetroDownfall.Arcanum.Api.Middleware;
using RetroDownfall.Arcanum.Api.Health;
using RetroDownfall.Arcanum.Api.Hosting;
using RetroDownfall.Arcanum.Api.Streaming;
using RetroDownfall.Arcanum.Api.Tower;
using RetroDownfall.Arcanum.Api.Primitives;
using RetroDownfall.Arcanum.Api.Conclave;
using RetroDownfall.Arcanum.Api.Configuration;
using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Api.Intelligence.Guardrails;
using RetroDownfall.Arcanum.Api.Intelligence.OpenAi;
using RetroDownfall.Arcanum.Api.Intelligence.Subagents;
using RetroDownfall.Arcanum.Api.Intelligence.Tools;
using RetroDownfall.Arcanum.Api.Intelligence.TurnEngine;
using RetroDownfall.Arcanum.Api.Daemons;
using RetroDownfall.Arcanum.Api.Data;
using RetroDownfall.Arcanum.Api.Mcp;
using RetroDownfall.Arcanum.Api.Operations;
using RetroDownfall.Arcanum.Api.Perception;
using RetroDownfall.Arcanum.Api.ProvingGrounds;
using RetroDownfall.Arcanum.Api.Security;
using RetroDownfall.Arcanum.Api.Spells;
using RetroDownfall.Arcanum.Api.Telemetry;
using RetroDownfall.Arcanum.Api.Workspaces;
using RetroDownfall.Arcanum.Api.Serialization;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Infrastructure.Guild;
using RetroDownfall.Arcanum.Core.Environment;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.ProvingGrounds;
using RetroDownfall.Arcanum.Core.Sanctum;
using RetroDownfall.Arcanum.Core.Storage;
using RetroDownfall.Arcanum.Core.Covenant;
using RetroDownfall.Arcanum.Core.Security;
using Microsoft.Extensions.Logging;
using RetroDownfall.Arcanum.Core.Telemetry;
using RetroDownfall.Arcanum.Core.Tower;
using RetroDownfall.Arcanum.Core.Weave;
using RetroDownfall.Arcanum.Infrastructure.Data;
using RetroDownfall.Arcanum.Infrastructure.DependencyInjection;
using RetroDownfall.Arcanum.Infrastructure.Hosting;
using RetroDownfall.Arcanum.Infrastructure.Security;
using RetroDownfall.Arcanum.Infrastructure.Telemetry;
using RetroDownfall.Arcanum.Infrastructure.Tower;
using Scalar.AspNetCore;

namespace RetroDownfall.Arcanum.Api;

public static class ApiBootstrapper
{
    private const string ArcanumCorsPolicyName = "ArcanumCors";

    internal const string ArcanumRateLimiterPolicyName = "ArcanumRateLimit";

    /// <summary>Fixed <c>endpoint</c> label for requests that matched no route, keeping metric cardinality bounded.</summary>
    internal const string UnmatchedRouteMetricLabel = "unmatched";

    internal const string OtherMethodMetricLabel = "other";

    /// <summary>
    /// Kestrel accepts any RFC 7230 token as a request method, so the raw method is attacker-chosen
    /// and unbounded. Only these known verbs become the <c>method</c> metric label; everything else
    /// collapses to <see cref="OtherMethodMetricLabel"/>.
    /// </summary>
    private static readonly HashSet<string> KnownHttpMethodMetricLabels =
        new(StringComparer.Ordinal)
        {
            "GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS", "TRACE", "CONNECT",
        };

    internal static string ResolveMethodMetricLabel(string? method) =>
        method is not null && KnownHttpMethodMetricLabels.Contains(method)
            ? method
            : OtherMethodMetricLabel;

    private static readonly string[] DefaultCorsAllowedOrigins = new HostSettings().CorsAllowedOrigins;

    private static void RegisterRateLimiter(IServiceCollection services, IConfiguration configuration)
    {
        if (!IsRateLimitEnabled(configuration))
        {
            return;
        }

        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

            // W3.5: emit the uniform ApiResponse envelope on rejection (explicit JsonTypeInfo, AOT-safe)
            // instead of a bare 429 with no body, matching every other /api and /v1 route. The limiter is
            // global, so the body shape branches on the request path exactly as the other dual-surface
            // failure paths do (IdempotencyEndpointFilters, ArcanumExceptionHandler): /v1 always speaks
            // OpenAI shapes, everything else the Arcanum envelope. Retry-After is emitted on both shapes
            // from the lease metadata so a client backs off on the server's window instead of a guess.
            options.OnRejected = static async (context, cancellationToken) =>
            {
                HttpContext http = context.HttpContext;

                if (http.Response.HasStarted)
                {
                    return;
                }

                http.Response.StatusCode = StatusCodes.Status429TooManyRequests;

                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out TimeSpan retryAfter))
                {
                    // Retry-After is whole seconds (RFC 9110 §10.2.3); round up so the advertised delay
                    // never lands inside the window that is still rejecting, and never advertises 0.
                    int retryAfterSeconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));

                    http.Response.Headers.RetryAfter = retryAfterSeconds.ToString(CultureInfo.InvariantCulture);
                }

                const string RejectionMessage = "Too many requests; please slow down and retry.";

                if (http.Request.Path.StartsWithSegments("/v1", StringComparison.OrdinalIgnoreCase))
                {
                    OpenAiErrorResponse openAiError = new(
                        new OpenAiErrorDetail(
                            RejectionMessage,
                            "rate_limit_error",
                            Param: null,
                            Code: "rate_limit_exceeded"));

                    await http.Response.WriteAsJsonAsync(
                        openAiError,
                        ArcanumJsonContext.Default.OpenAiErrorResponse,
                        cancellationToken: cancellationToken).ConfigureAwait(false);

                    return;
                }

                string traceId = Activity.Current?.Id ?? http.TraceIdentifier;

                Result<string> rejected = Result<string>.Failure(
                    new Error(ErrorCodes.RateLimit.TooManyRequests, RejectionMessage));

                ApiResponse<string> envelope = ApiResponse<string>.FromResult(rejected, traceId);

                await http.Response.WriteAsJsonAsync(
                    envelope,
                    ArcanumJsonContext.Default.ApiResponseString,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            };

            // §11.13: the window is code-owned — every value comes from ArcanumRuntimeDefaults and
            // nothing is bound from Arcanum:Host:RateLimit — so it is clamped once here at
            // registration. The per-request delegate must stay allocation- and DI-free; the only
            // thing that varies per request is the partition key.
            HostRateLimitSettings rl = ArcanumRuntimeDefaults.HostRateLimit;

            int permitLimit = ArcanumSettingClamps.RateLimitPermitLimit(rl.PermitLimit);

            int windowSeconds = ArcanumSettingClamps.RateLimitWindowSeconds(rl.WindowSeconds);

            int queueLimit = ArcanumSettingClamps.RateLimitQueueLimit(rl.QueueLimit);

            options.AddPolicy(ArcanumRateLimiterPolicyName, ctx =>
            {
                string partitionKey = ResolveRateLimitPartitionKey(ctx);

                return RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey,
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = permitLimit,
                        Window = TimeSpan.FromSeconds(windowSeconds),
                        QueueLimit = queueLimit,
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        AutoReplenishment = true,
                    });
            });
        });
    }

    private static string ResolveRateLimitPartitionKey(HttpContext context)
    {
        System.Net.IPAddress? ip = context.Connection.RemoteIpAddress;

        return "ip:" + (ip?.ToString() ?? "unknown");
    }

    /// <summary>
    /// Gzip + Brotli response compression for large JSON responses (Kestrel built-in — no new NuGet
    /// dependency). <see cref="ResponseCompressionOptions.EnableForHttps"/> is left at its framework
    /// default (<see langword="false"/>) — Arcanum typically serves over loopback HTTP, or behind a
    /// reverse proxy that terminates TLS and can compress itself; the default conservatively avoids
    /// any BREACH/CRIME-style compression-oracle risk on an HTTPS listener until there is a concrete
    /// need for it. <see cref="ResponseCompressionDefaults.MimeTypes"/> already excludes
    /// <c>text/event-stream</c> and <c>application/x-ndjson</c>, but they are explicitly subtracted
    /// here too so streaming endpoints (SSE, NDJSON) stay uncompressed by contract, not by accident of
    /// today's defaults — compressing an incrementally-flushed stream would buffer frames and defeat
    /// the anti-buffering headers those endpoints already set (§8.9).
    /// </summary>
    private static void RegisterResponseCompression(IServiceCollection services)
    {
        services.AddResponseCompression(options =>
        {
            options.Providers.Add<BrotliCompressionProvider>();

            options.Providers.Add<GzipCompressionProvider>();

            options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Except(
                ["text/event-stream", "application/x-ndjson"],
                StringComparer.OrdinalIgnoreCase);
        });
    }

    private static bool ReadConfiguredListenAny(IConfiguration configuration)
    {
        string? configured = configuration["Arcanum:Host:ListenAny"];

        if (string.IsNullOrWhiteSpace(configured))
        {
            return new HostSettings().ListenAny;
        }

        return bool.TryParse(configured.Trim(), out bool parsed) && parsed;
    }

    /// <summary>
    /// The host names a loopback-only host answers to: the three spellings of the loopback address a local
    /// client or browser uses to reach it. A port on the request's Host header is ignored.
    /// </summary>
    internal static readonly string[] LoopbackHostNames = ["localhost", "127.0.0.1", "[::1]"];

    /// <summary>
    /// Whether the Host-header allow-list applies: on a loopback-only bind, and not on an all-interfaces
    /// bind (<c>Arcanum:Host:ListenAny</c> / <c>ARCANUM_HOST_ANY</c>), which is the topology that
    /// legitimately answers other names.
    /// </summary>
    internal static bool IsHostFilteringEffective(IConfiguration configuration) =>
        !ArcanumEnvironment.IsHostAnyEnabled(ReadConfiguredListenAny(configuration));

    /// <summary>
    /// Gives the framework's host-filtering middleware the names a loopback-only host answers to, and
    /// leaves it unconfigured on an all-interfaces bind.
    /// </summary>
    /// <remarks>
    /// <para>
    /// There is deliberately no <c>UseHostFiltering</c> call of Arcanum's own. <c>WebApplication.CreateSlimBuilder</c>
    /// (what <c>arcanum serve</c> and the dev host both use) registers the framework's host-filtering startup
    /// filter, which puts the middleware first in the pipeline on every host and enforces whatever
    /// <see cref="HostFilteringOptions.AllowedHosts"/> holds. Its own fallback, <c>*</c>, applies only while
    /// that list is empty. So the one decision this method makes is whether to put anything in the list, and
    /// a list registered on an all-interfaces bind would refuse every network client and every reverse proxy
    /// relaying a public name, whatever any later <c>Use</c> call chose.
    /// </para>
    /// <para>
    /// The effective bind is decided once, here, from the same configuration Kestrel is configured from. The
    /// callback authority is read from the startup settings when the middleware first needs the list, as the
    /// route that receives the callback is mapped from them, so a change to it takes effect on restart.
    /// </para>
    /// </remarks>
    internal static IServiceCollection AddArcanumHostFiltering(this IServiceCollection services, IConfiguration configuration) =>
        IsHostFilteringEffective(configuration)
            ? services.AddArcanumLoopbackHostFiltering()
            : services;

    /// <summary>
    /// Gives the host-filtering middleware the loopback allow-list whatever the configuration says about
    /// the bind.
    /// </summary>
    /// <remarks>
    /// For a host that binds loopback regardless of <c>Arcanum:Host:ListenAny</c> and <c>ARCANUM_HOST_ANY</c>
    /// (the dev host): <see cref="AddArcanumHostFiltering"/> reads those settings to learn the bind, and on such
    /// a host they describe a bind that never happens, which left a loopback listener with no allow-list.
    /// Registering it again where the configuration already did is harmless: both assign the same list.
    /// </remarks>
    public static IServiceCollection AddArcanumLoopbackHostFiltering(this IServiceCollection services)
    {
        // The registration OptionsBuilder<T>.Configure<TDep> adds, written out: the hosted-producer
        // recovery-composition proof reads exact service registrations and does not follow an OptionsBuilder.
        services.AddTransient<IConfigureOptions<HostFilteringOptions>>(static provider =>
            new ConfigureNamedOptions<HostFilteringOptions, IOptionsMonitor<ArcanumSettings>>(
                Options.DefaultName,
                provider.GetRequiredService<IOptionsMonitor<ArcanumSettings>>(),
                static (options, settings) =>
                    options.AllowedHosts = [.. ResolveAllowedHostNames(settings.CurrentValue)]));

        return services;
    }

    /// <summary>
    /// Confines a request addressed to the callback base URL's host to the callback route.
    /// </summary>
    /// <remarks>
    /// A loopback-only host answers that one operator-configured name (<see cref="ResolveAllowedHostNames"/>)
    /// because it is where the operator told peers to post their callbacks. It is not a name the rest of the
    /// API is reached by, so a request carrying it is refused, as the host-filtering middleware refuses any
    /// other name, unless routing matched the callback route. A no-op when the allow-list is not in force (an
    /// all-interfaces bind answers every name) or does not hold the name.
    /// </remarks>
    internal static void UseArcanumCallbackAuthorityScope(this WebApplication app)
    {
        string? callbackHost = ResolveCallbackAuthorityHost(
            app.Services.GetRequiredService<IOptionsMonitor<ArcanumSettings>>().CurrentValue);

        if (callbackHost is null
            || LoopbackHostNames.Contains(callbackHost, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        IOptions<HostFilteringOptions> hostFiltering = app.Services.GetRequiredService<IOptions<HostFilteringOptions>>();

        // Both spellings of the name. The host-filtering middleware puts its list through IDNA before
        // comparing, so an internationalised name configured in Unicode is answered in the ASCII spelling a
        // client sends, and MatchesAny converts neither side: a pattern in the configured spelling alone
        // would never match the request the allow-list let in, which would then reach every route.
        StringSegment[] callbackPattern = [new(callbackHost), new(new HostString(callbackHost).ToUriComponent())];

        app.Use(async (context, next) =>
        {
            if (hostFiltering.Value.AllowedHosts.Contains(callbackHost, StringComparer.OrdinalIgnoreCase)
                && HostString.MatchesAny(new StringSegment(context.Request.Headers.Host.ToString()), callbackPattern)
                && context.GetEndpoint()?.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName
                    != A2ACallbackEndpoints.RouteName)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;

                if (context.Features.Get<IStatusCodePagesFeature>() is { } statusPages)
                {
                    statusPages.Enabled = false;
                }

                return;
            }

            await next(context).ConfigureAwait(false);
        });
    }

    /// <summary>
    /// The names a loopback-only host answers to: the loopback names, plus the host of the callback base
    /// URL the operator told peers to post to when the callback surface is on.
    /// </summary>
    internal static string[] ResolveAllowedHostNames(ArcanumSettings settings)
    {
        string? callbackHost = ResolveCallbackAuthorityHost(settings);

        return callbackHost is null
            ? [.. LoopbackHostNames]
            : [.. LoopbackHostNames, callbackHost];
    }

    /// <summary>
    /// The host of <c>Arcanum:Integrations:A2A:PushCallbackBaseUrl</c>, in the form a client puts in a
    /// <c>Host</c> header, or <see langword="null"/> when there is none to answer.
    /// </summary>
    /// <remarks>
    /// <c>null</c> unless the callback route is mapped (<see cref="A2ACallbackEndpoints.IsSurfaceEnabled"/>):
    /// the name is the operator's statement of where a peer reaches that route, and with the surface off
    /// there is no route and no peer. A value that is not an absolute http or https URL adds nothing (the
    /// configuration validator refuses one at startup). The URI parser also refuses a host with a <c>*</c>
    /// in it, so a configured URL can never widen the list into one of the middleware's wildcard patterns.
    /// </remarks>
    internal static string? ResolveCallbackAuthorityHost(ArcanumSettings settings)
    {
        if (!A2ACallbackEndpoints.IsSurfaceEnabled(settings))
        {
            return null;
        }

        if (!Uri.TryCreate(settings.ResolveA2A().PushCallbackBaseUrl, UriKind.Absolute, out Uri? baseUrl)
            || (baseUrl.Scheme != Uri.UriSchemeHttp && baseUrl.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        // Host, not IdnHost: an IPv6 literal stays bracketed, the form the middleware compares it in, and the
        // middleware puts a Unicode name through IDNA itself. Anything else that compares a Host header with
        // this value has to do the same (UseArcanumCallbackAuthorityScope does).
        return baseUrl.Host;
    }

    private static bool IsRateLimitEnabled(IConfiguration configuration)
        => ArcanumEnvironment.IsRateLimitEnabled(
            rateLimitConfigEnabled: false,
            listenAnyConfigValue: ReadConfiguredListenAny(configuration));

    /// <summary>
    /// Effective <c>/metrics</c> auth gate. Default is on
    /// (<see cref="SecuritySettings.MetricsRequireApiKey"/>).
    /// Explicit <c>false</c> is honored only on a loopback bind; an all-interfaces bind
    /// (<c>Arcanum:Host:ListenAny</c> / <c>ARCANUM_HOST_ANY</c>) forces the gate on regardless —
    /// the same zero-trust downgrade pattern applied to CORS wildcards
    /// (<see cref="AddArcanumApiServices"/>) and the rate limiter (<see cref="IsRateLimitEnabled"/>).
    /// </summary>
    private static bool IsMetricsRequireApiKeyEffective(IConfiguration configuration)
    {
        if (ArcanumEnvironment.IsHostAnyEnabled(ReadConfiguredListenAny(configuration)))
        {
            return true;
        }

        string? configured =
            configuration["Arcanum:Security:MetricsRequireApiKey"]?.Trim();

        if (string.IsNullOrEmpty(configured))
        {
            return true;
        }

        return !bool.TryParse(configured, out bool parsed) || parsed;
    }

    private static string[] ReadCorsAllowedOriginsFromConfiguration(IConfiguration configuration)
    {
        IConfigurationSection section = configuration.GetSection("Arcanum:Host:CorsAllowedOrigins");

        if (!section.Exists())
        {
            return DefaultCorsAllowedOrigins;
        }

        List<string> values = [];

        foreach (IConfigurationSection child in section.GetChildren())
        {
            string? value = child.Value;

            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            values.Add(value.Trim().TrimEnd('/'));
        }

        return values.ToArray();
    }

    public static IServiceCollection AddArcanumApiServices(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddExceptionHandler<ArcanumExceptionHandler>();

        // The framework's default is to throw a binder failure into the exception handler only in
        // Development and to write an empty 400 everywhere else. Pinned on so a bound-body route answers a
        // body that is not valid JSON, a missing Content-Type, and a parameter that cannot be bound, with the
        // same envelope in every environment, through ArcanumExceptionHandler's BadHttpRequestException arm.
        // It does not reach the faults Kestrel raises while the generated reader pulls the body (too large,
        // too slow, trailers too long), which the generated code records as a status and returns from, nor a
        // Content-Type the route does not declare it accepts, which routing refuses with a bare 415 before
        // the route is chosen; UseArcanumExceptionHandler's status-code hook answers those.
        services.Configure<RouteHandlerOptions>(static options => options.ThrowOnBadRequest = true);

        services.AddArcanumHostFiltering(configuration);

        services.AddProblemDetails();

        services.AddSingleton<IGrimoireLivenessProbe, GrimoireLivenessProbe>();

        services.AddSingleton<ArcanumHealthChecker>();

        services.AddSingleton<RepairActivationDrain>();

        services.AddScoped<GrimoireStatsService>();

        services.AddSingleton<IHumanPromptRegistry, HumanPromptRegistry>();

        services.AddArcanumInfrastructure(configuration);

        services.AddArcanumDaemonServices(configuration);

        services.AddSingleton<Microsoft.AspNetCore.Hosting.IStartupFilter, ConfigurationStartupValidator>();

        services.AddSingleton<ApiKeyAuthenticator>();

        services.AddSingleton<A2APeerAuthenticator>();

        services.AddSingleton<ArcanumProcessCapabilityService>();

        services.AddSingleton<ApiKeyEndpointFilter>();

        services.AddCors(options =>
        {
            options.AddPolicy(
                ArcanumCorsPolicyName,
                policy =>
                {
                    string[] origins = ReadCorsAllowedOriginsFromConfiguration(configuration);

                    bool wildcard = origins.Any(static o => string.Equals(o, "*", StringComparison.Ordinal));

                    bool listenAny = ArcanumEnvironment.IsHostAnyEnabled(
                        configuration.GetValue<bool?>("Arcanum:Host:ListenAny") ?? false);

                    if (wildcard && listenAny)
                    {
                        origins = DefaultCorsAllowedOrigins;

                        wildcard = false;
                    }

                    if (wildcard)
                    {
                        policy.AllowAnyOrigin();
                    }
                    else if (origins.Length == 0)
                    {
                        policy.WithOrigins(DefaultCorsAllowedOrigins);
                    }
                    else
                    {
                        policy.WithOrigins(origins);
                    }

                    // DESIGN §11.4: any header / any method are retained unconditionally because callers
                    // always present custom headers (X-Arcanum-Key, Idempotency-Key) and use varied verbs.
                    policy.AllowAnyMethod();

                    policy.AllowAnyHeader();

                    // Custom response headers are invisible to browser JavaScript unless exposed, which
                    // would make the documented cursor-pagination contract unfollowable from a browser.
                    policy.WithExposedHeaders(
                        ArcanumApiHeaders.AuditNextCursor,
                        ArcanumApiHeaders.StructuredOutputWarning,
                        // Echoed back so a browser client can confirm the policy the server actually
                        // applied. AllowAnyHeader already admits it on the request; a client that
                        // could send it but never read back what was honoured would be guessing.
                        ArcanumApiHeaders.ContextPolicy);
                });
        });

        services.AddOpenApi();

        RegisterRateLimiter(services, configuration);

        RegisterResponseCompression(services);

        services.ConfigureHttpJsonOptions(options => options.SerializerOptions.TypeInfoResolverChain.Insert(0, ArcanumJsonContext.Default));

        services.AddTransient<OpenAiRequestAugmentingHandler>();

        services.AddHttpClient(
            "OpenAiCompatibleProvider",
            static (sp, client) =>
            {
                _ = sp;

                client.Timeout = Timeout.InfiniteTimeSpan;
            })
            // DESIGN §11.11: live inference and embedding traffic uses the same pinned provider egress
            // handler as the probes. Without it a validated endpoint could 3xx-redirect or DNS-rebind to a
            // link-local metadata address after the one-time PUT /api/config validation.
            .ConfigurePrimaryHttpMessageHandler(static () => OutboundUrlGuard.CreateProviderEgressHandler())
            .AddHttpMessageHandler<OpenAiRequestAugmentingHandler>();

        services.AddSingleton(sp => new PromptCacheConfigurationEpoch(sp.GetRequiredService<IOptionsMonitor<ArcanumSettings>>(),
            sp.GetRequiredService<RetroDownfall.Arcanum.Infrastructure.Data.Covenant.CovenantProcessBootIdentity>().BootId));

        services.AddSingleton<IChatClientFactory>(sp => new ChatClientFactory(
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<IOptionsMonitor<ArcanumSettings>>(),
            sp.GetRequiredService<IProviderApiKeyResolver>(),
            sp.GetRequiredService<RetroDownfall.Arcanum.Infrastructure.Familiars.IFamiliarProcessRunner>(),
            sp.GetRequiredService<ILoggerFactory>(),
            sp.GetRequiredService<PromptCacheConfigurationEpoch>(),
            sp.GetRequiredService<RetroDownfall.Arcanum.Core.Weave.Tapestry.ITapestryProviderValidator>(),
            sp.GetService<LocalRuntimeInspector>(),
            sp.GetService<InferenceTokenizerResolver>()));

        services.AddSingleton(sp => new LongRestConfigurationEpoch(sp.GetRequiredService<IOptionsMonitor<ArcanumSettings>>(),
            sp.GetRequiredService<RetroDownfall.Arcanum.Infrastructure.Data.Covenant.CovenantProcessBootIdentity>().BootId));

        services.AddSingleton<RetroDownfall.Arcanum.Core.LongRest.ILongRestConfigurationProvider>(sp => sp.GetRequiredService<LongRestConfigurationEpoch>());

        services.AddScoped<LongRestProviderClientFactory>();

        services.AddScoped<RetroDownfall.Arcanum.Core.LongRest.ILongRestProvider, LongRestProvider>();

        services.AddScoped<LongRestMaintenance>();

        services.AddScoped<RetroDownfall.Arcanum.Core.LongRest.ILongRestMaintenance>(static sp => sp.GetRequiredService<LongRestMaintenance>());

        services.AddScoped<RetroDownfall.Arcanum.Infrastructure.Operations.LongRest.ILongRestAdmittedMaintenance>(static sp => sp.GetRequiredService<LongRestMaintenance>());

        services.AddScoped<ICampaignRollupProviderClientFactory, CampaignRollupProviderClientFactory>();

        services.AddSingleton<CampaignRollupDeferralWarnings>();

        services.AddScoped<ICampaignRollupMaintenance, CampaignRollupMaintenance>();

        services.AddScoped<CampaignRollupTurnPreparer>();

        services.AddSingleton<IEmbeddingGeneratorFactory, EmbeddingGeneratorFactory>();

        services.AddSingleton<IWeaveService, WeaveService>();

        services.AddSingleton<InferenceTokenizerResolver>();

        services.AddSingleton<IModelTokenEstimator, ModelTokenEstimator>();

        services.AddSingleton<StructuredOutputValidator>();

        services.AddSingleton<PromptCacheDispatchValidator>();

        services.AddSingleton<TapestryInvocationValidator>();

        services.AddSingleton<ProviderWorkCoordinator>();

        services.AddArcanumLocalRuntimeAdapters();

        services.AddSingleton<LocalRuntimeInspector>();

        services.AddSingleton<IModelCallExecutor, ModelCallExecutor>();

        services.AddSingleton<IToolResultMaterializer, ToolResultMaterializer>();

        services.AddSingleton<IManaMeter, ManaMeter>();

        services.AddSingleton<PromptRenderer>();

        services.AddSingleton<SessionTurnConcurrencyGate>();

        services.AddSingleton(new MetamagicVerifier(System.Environment.GetEnvironmentVariable("ARCANUM_METAMAGIC_GRADER_PUBLIC_KEY")));

        services.AddScoped<MetamagicStore>();

        services.AddSingleton<InferenceWorkRegistry>();

        services.AddScoped<InferenceWorkMessagePreparation>();

        services.AddScoped<GrimoireTurnWriter>();

        services.AddScoped<IContextCompressionService, ContextCompressionService>();

        services.AddScoped<InferenceContextBuilder>();
        services.AddScoped<SessionContextPinMaterializer>();

        services.AddScoped<ToolExecutionPipeline>(static sp => new ToolExecutionPipeline(
            sp.GetRequiredService<IOptionsSnapshot<ArcanumSettings>>(),
            sp.GetRequiredService<IOptionsMonitor<ArcanumSettings>>(),
            sp.GetRequiredService<IWard>(),
            sp.GetRequiredService<ISanctumGuard>(),
            sp.GetRequiredService<ISessionAttachmentStore>(),
            sp.GetRequiredService<ILogger<ToolExecutionPipeline>>(),
            sp.GetRequiredService<IToolInvocationStore>(),
            sp.GetService<IToolResultMaterializer>(),
            sp.GetService<GrimoireTurnWriter>(),
            sp.GetService<IAttachmentSourceResolver>(),
            sp.GetService<CovenantToolEgressGuard>(),
            sp.GetService<ICovenantAuthoritySnapshotProvider>()));

        services.AddScoped<DiagnosticMcpInvocationService>();

        services.AddHostDefectDiagnostics();

        services.AddScoped<SemanticSpellRouter>();

        services.AddSingleton<GuardrailsPipeline>();

        services.AddScoped<ISubagentRunner>(static sp =>
            ActivatorUtilities.CreateInstance<SubagentRunner>(
                sp,
                new Lazy<ITurnExecutionFacade>(
                    sp.GetRequiredService<ITurnExecutionFacade>)));

        services.AddScoped<RetroDownfall.Arcanum.Core.Intelligence.MemoryDelegation.IMemoryDelegationSourceReader,
            RetroDownfall.Arcanum.Infrastructure.Data.MemoryDelegation.MemoryDelegationSourceReader>();

        // The one seam through which a live turn reaches the Covenant. Registered in the API rather
        // than the shared Infrastructure composition because its whole job is per-turn: it exists only
        // where there is an invocation context, and the CLI bootstrap has no turn to adopt.
        services.AddScoped<Intelligence.MemoryRecall.MemoryRecallResponseLifetime>();

        services.AddScoped<CovenantDispatchGate>(static sp => new CovenantDispatchGate(
            sp.GetRequiredService<ICovenantContextProvider>(),
            sp.GetRequiredService<ICovenantDisclosureJournal>(),
            sp.GetRequiredService<IArtifactSensitivityLedger>(),
            sp.GetRequiredService<ICovenantAuthoritySnapshotProvider>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<CovenantDispatchGate>>()));

        services.AddSingleton(static sp => new WizardIntelligenceProvider.CompatibilityDiagnostics(
            sp.GetRequiredService<IOptionsMonitor<ArcanumSettings>>()));

        services.AddScoped<WizardIntelligenceProvider>(static sp =>
            ActivatorUtilities.CreateInstance<WizardIntelligenceProvider>(
                sp,
                new Lazy<ITurnExecutionFacade>(sp.GetRequiredService<ITurnExecutionFacade>)));

        services.AddScoped<ITurnPipelineRunner>(static sp => sp.GetRequiredService<WizardIntelligenceProvider>());

        services.AddScoped<TurnEngine>();

        services.AddScoped<ITurnEventSource>(static sp => sp.GetRequiredService<TurnEngine>());

        services.AddScoped<TurnExecutionCoordinator>();

        services.AddScoped<ITurnExecutionFacade>(static sp => sp.GetRequiredService<TurnExecutionCoordinator>());

        services.AddScoped<IArcanumIntelligenceProvider>(static sp => sp.GetRequiredService<WizardIntelligenceProvider>());

        services.AddScoped<IGuildLocalInferenceRuntime>(static sp => sp.GetRequiredService<WizardIntelligenceProvider>());

        services.AddScoped<IContextPreviewService>(static sp => sp.GetRequiredService<WizardIntelligenceProvider>());

        // The one Campaign-resolution seam for inference. Registered here rather than in the shared
        // Infrastructure composition because its callers are all HTTP endpoints: the CLI bootstrap has
        // no authenticated boundary at which a Campaign authority decision could be established.
        services.AddScoped<ICanonicalCampaignContextResolver>(static sp => new CanonicalCampaignContextResolver(
            sp.GetRequiredService<ISessionCampaignBindingReader>(),
            sp.GetRequiredService<ICampaignPathIdentityReader>(),
            sp.GetRequiredService<ICampaignAvailabilityReader>()));

        // Long Rest-scoped enrichment of that answer: the registered root, added only while Long Rest is on, at its request and fence paths.
        services.AddScoped<ICanonicalCampaignRootEnricher>(static sp => new CanonicalCampaignRootEnricher(
            sp.GetRequiredService<ICampaignPathIdentityReader>(),
            sp.GetRequiredService<IOptionsMonitor<ArcanumSettings>>()));

        services.AddScoped<WebResearchWorkflowService>();

        services.AddScoped<IBuiltInToolRegistry, BuiltInToolRegistry>();

        services.AddSingleton<BatchProcessingService>();

        services.AddSingleton<IBatchRecoveryService, BatchRecoveryService>();

        services.AddInstallationResetRecoveryAwareHostedService<BatchProcessingService>();

        services.AddScoped<IProvingGroundsArbiter, ProvingGroundsArbiter>();

        services.AddScoped<ProvingGroundsRunner>();

        services.AddSingleton<ProvingGrounds.MemoryEvaluation.MemoryEvaluationExecutionSlot>();

        services.AddSingleton<ProvingGrounds.MemoryEvaluation.MemoryEvaluationProviderEpoch>();

        services.AddScoped<ProvingGrounds.MemoryEvaluation.MemoryEvaluationProviderClientFactory>();

        services.AddScoped<RetroDownfall.Arcanum.Core.ProvingGrounds.MemoryEvaluation.IMemoryEvaluationProvider, ProvingGrounds.MemoryEvaluation.MemoryEvaluationProvider>();

        services.AddScoped<ProvingGrounds.MemoryEvaluation.MemoryEvaluationRequestScopeFactory>();

        services.AddScoped<ProvingGrounds.MemoryEvaluation.MemoryEvaluationRunner>();

        services.AddSingleton<SpellWorkspaceResolver>();

        return services;
    }

    /// <summary>
    /// Activates centralized exception handling for all Arcanum API hosts.
    /// </summary>
    public static void UseArcanumExceptionHandler(this WebApplication app)
    {
        app.UseExceptionHandler();

        // A route that binds its body as a handler parameter reads it in framework-generated code that
        // catches the exceptions Kestrel raises for a bad body, writes the status onto the response and
        // returns -- it does not rethrow, whatever ThrowOnBadRequest says, so ArcanumExceptionHandler never
        // sees them and the response would reach the client with a status and no body. A Content-Type the
        // route does not declare it accepts never reaches that code at all: routing's accepts policy picks
        // an endpoint that sets 415 and writes nothing. This hook is what gives those empty responses the
        // envelope. Matched bodyless API query/route/header refusals also receive the 400 envelope.
        // Presence explicitly opts out when returning its deliberate anonymous challenge refusal.
        app.UseStatusCodePages(WriteBodyFaultEnvelopeAsync);
    }

    /// <summary>
    /// Puts the documented error envelope on empty body-read faults and matched bodyless API 400 refusals.
    /// </summary>
    /// <remarks>
    /// 408 (a body under the minimum data rate), 413 (a body past the ceiling) and 431 (trailers over the
    /// header ceiling) only ever come from reading a body, so for a matched endpoint they are answered
    /// here. 415 is answered whatever the endpoint: routing sets it, before any route is chosen, for a
    /// Content-Type no candidate route accepts, and the endpoint it reports is routing's own rejection
    /// endpoint. An empty 400 is covered only for a matched API GET/HEAD/DELETE with no request body.
    /// This answers optional-parameter failures recorded by generated binders without an exception.
    /// Endpoints with deliberately empty protocol refusals disable status-code pages explicitly.
    /// </remarks>
    internal static async Task WriteBodyFaultEnvelopeAsync(StatusCodeContext context)
    {
        HttpContext httpContext = context.HttpContext;

        int statusCode = httpContext.Response.StatusCode;

        bool isParameterBinding = statusCode == StatusCodes.Status400BadRequest
            && httpContext.GetEndpoint() is not null
            && httpContext.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase)
            && (HttpMethods.IsGet(httpContext.Request.Method) || HttpMethods.IsHead(httpContext.Request.Method)
                || HttpMethods.IsDelete(httpContext.Request.Method))
            && !ApiRequestJson.CarriesABody(httpContext.Request);

        bool isBodyRead = statusCode is StatusCodes.Status408RequestTimeout
            or StatusCodes.Status413PayloadTooLarge
            or StatusCodes.Status431RequestHeaderFieldsTooLarge;

        if (!isParameterBinding && statusCode != StatusCodes.Status415UnsupportedMediaType
            && !(isBodyRead && httpContext.GetEndpoint() is not null))
        {
            return;
        }

        bool isOpenAiRoute = httpContext.Request.Path.StartsWithSegments("/v1", StringComparison.OrdinalIgnoreCase);

        IResult envelope = isParameterBinding
            ? ApiRequestJson.InvalidBodyResult(httpContext, ApiRequestJson.ParameterBindingFailedMessage)
            : isOpenAiRoute
            ? OpenAiV1Endpoints.CreateRequestBodyReadErrorResult(statusCode)
            : statusCode == StatusCodes.Status415UnsupportedMediaType
                ? ApiRequestJson.UnacceptedMediaTypeResult(httpContext)
                : ApiRequestJson.UnreadableBodyResult(httpContext, statusCode);

        await envelope.ExecuteAsync(httpContext).ConfigureAwait(false);
    }

    /// <summary>
    /// Activates Gzip/Brotli response compression. Placed early in the pipeline (right after the
    /// exception handler, before CORS/rate limiting/endpoints) so it wraps everything — including
    /// error responses — matching ASP.NET Core's own middleware-ordering guidance for
    /// <c>UseResponseCompression</c>.
    /// </summary>
    public static void UseArcanumResponseCompression(this WebApplication app)
    {
        app.UseResponseCompression();
    }

    /// <summary>
    /// Applies the configurable Arcanum CORS policy from <c>Arcanum:Host:CorsAllowedOrigins</c>.
    /// Default is localhost loopback; use <c>["*"]</c> for permissive (browser-callable from any origin).
    /// </summary>
    public static void UseArcanumCors(this WebApplication app)
    {
        app.UseCors(ArcanumCorsPolicyName);
    }

    /// <summary>
    /// Activates the Arcanum rate-limiter middleware for an all-interfaces bind via ListenAny /
    /// <c>ARCANUM_HOST_ANY</c>; otherwise no-op (zero overhead).
    /// </summary>
    public static void UseArcanumRateLimiter(this WebApplication app)
    {
        if (IsRateLimitEnabled(app.Configuration))
        {
            // The limiter's partition key is Connection.RemoteIpAddress
            // (ResolveRateLimitPartitionKey below), and ListenAny — the only bind that turns this
            // limiter on — is documented above as the "behind a reverse proxy that terminates TLS"
            // topology. Without this, every caller behind that proxy collapses into the proxy's own
            // address: one partition, one noisy client 429s everyone else. Framework defaults (no
            // explicit KnownProxies/KnownIPNetworks override) trust only a loopback-adjacent proxy —
            // the same-host case — which is the improvement this can make without a new configuration
            // surface or risking IP-spoofing from an untrusted hop; a proxy on a different host still
            // needs its address added explicitly, which is not yet exposed as an Arcanum setting.
            app.UseForwardedHeaders(new ForwardedHeadersOptions
            {
                ForwardedHeaders = ForwardedHeaders.XForwardedFor,
            });

            app.UseRateLimiter();
        }
    }

    /// <summary>
    /// Records <c>arcanum_http_requests_total</c> for every request. Uses the matched route pattern
    /// (for example <c>/api/sessions/{id}/stream</c>), not the raw request path, to keep the
    /// <c>endpoint</c> label bounded — a raw URL would leak unbounded identifiers (session ids, etc.) as
    /// label values. Requests to <c>/metrics</c> itself are skipped so a Prometheus scraper cannot create
    /// a self-referential feedback loop (every scrape incrementing the very counter it just read).
    /// Requests that match no route carry the fixed <see cref="UnmatchedRouteMetricLabel"/> sentinel — the
    /// raw path there is attacker-chosen and would grow the exporter's series map without bound.
    /// The counter is emitted from a <c>finally</c> so a request whose pipeline throws is still counted:
    /// <c>UseArcanumExceptionHandler</c> is registered upstream of this middleware, so an unhandled
    /// exception unwinds through here <em>before</em> the handler writes its envelope, and a plain
    /// post-<c>next()</c> record would drop every unhandled-exception response from the counter.
    /// Because the terminal status has not been written yet on that path, a fault that escapes before the
    /// response started is recorded as <c>500</c> — the status <c>UseExceptionHandler</c> writes by
    /// default — rather than the not-yet-final <c>200</c> that would inflate the success distribution.
    /// A fault after the response started keeps the status already on the wire, which is what the client
    /// actually received.
    /// </summary>
    public static void UseArcanumMetrics(this WebApplication app)
    {
        // The exporter's MeterListener observes only what is recorded after it starts, and the exporter is a lazy singleton that nothing but the
        // /metrics endpoint resolves. Left to that, every measurement recorded before the first scrape (the Long Rest sweeps parked and readmitted by
        // the worker among them) is lost, against the exporter's own contract. Host composition resolves it, before any hosted service starts. A host
        // composed without the exporter (a probe host) simply has none to start.
        _ = app.Services.GetService<PrometheusMetricsExporter>();

        app.Use(async (HttpContext context, Func<Task> next) =>
        {
            if (context.Request.Path.StartsWithSegments("/metrics"))
            {
                await next().ConfigureAwait(false);

                return;
            }

            bool completed = false;

            try
            {
                await next().ConfigureAwait(false);

                completed = true;
            }
            finally
            {
                string routeLabel = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText
                    ?? UnmatchedRouteMetricLabel;

                int statusCode = completed || context.Response.HasStarted
                    ? context.Response.StatusCode
                    : StatusCodes.Status500InternalServerError;

                ArcanumMetrics.HttpRequestsTotal.Add(
                    1,
                    new KeyValuePair<string, object?>("endpoint", routeLabel),
                    new KeyValuePair<string, object?>("method", ResolveMethodMetricLabel(context.Request.Method)),
                    new KeyValuePair<string, object?>("status_code", statusCode.ToString(CultureInfo.InvariantCulture)));
            }
        });
    }

    /// <summary>
    /// Enforces the API key after routing has matched an endpoint but <b>before</b> the endpoint
    /// delegate — and therefore before parameter binding — runs. Minimal-API endpoint filters run
    /// after binding, so gating on <see cref="ApiKeyEndpointFilter"/> alone let an unauthenticated
    /// caller have its body read, buffered and deserialized first: <c>POST /v1/files</c> raises the
    /// multipart ceiling to the 513 MiB upload envelope, so anonymous requests spooled that much to
    /// the temp filesystem before the 401, and a malformed body produced a binding 400 instead of the
    /// 401 DESIGN §11.3 specifies. Installed from <see cref="MapArcanumEndpoints"/> rather than left
    /// to each host so the gate cannot be forgotten by a composition root; it lands between the
    /// framework's implicit <c>UseRouting</c> and <c>UseEndpoints</c>, and inside
    /// <see cref="UseArcanumMetrics"/> so 401s still carry the matched route label.
    /// </summary>
    internal static void UseArcanumApiKeyAuthentication(this WebApplication app)
    {
        app.Use(static async (HttpContext context, Func<Task> next) =>
        {
            if (context.GetEndpoint()?.Metadata.GetMetadata<ProvingGrounds.MemoryEvaluation.MemoryEvaluationRouteMetadata>() is not null
                || context.GetEndpoint()?.Metadata.GetMetadata<Intelligence.MemoryDelegation.MemoryDelegationRouteMetadata>() is not null)
                CovenantRequestFeatures.MarkProtectedResponse(context);

            if (context.GetEndpoint()?.Metadata.GetMetadata<ApiKeyRequirementMetadata>() is null)
            {
                if (await HideRecoveryIneligibleAnonymousRouteAsync(context).ConfigureAwait(false))
                {
                    return;
                }

                if (!TryAdmitGrimoireRequest(context))
                {
                    _ = await GrimoireMaintenanceRefusal.TryWriteAsync(context).ConfigureAwait(false);

                    return;
                }

                if (context.GetEndpoint()?.Metadata
                        .GetMetadata<InstallationResetRecoveryBlockedRouteMetadata>() is not null
                    && await ApplyInstallationResetRecoveryAdmissionAsync(context).ConfigureAwait(false))
                {
                    return;
                }

                await ContinueWithMaintenanceRefusalAsync(context, next).ConfigureAwait(false);

                return;
            }

            ApiKeyAuthenticator authenticator = context.RequestServices.GetRequiredService<ApiKeyAuthenticator>();

            if (await authenticator.IsAuthorizedAsync(context).ConfigureAwait(false))
            {
                using IDisposable? peerScope = A2APeerAuthenticator.EnterScope(context);

                if (!TryAdmitGrimoireRequest(context))
                {
                    _ = await GrimoireMaintenanceRefusal.TryWriteAsync(context).ConfigureAwait(false);

                    return;
                }

                if (await ApplyInstallationResetRecoveryAdmissionAsync(context).ConfigureAwait(false))
                {
                    return;
                }

                // Authentication stays first, so a wrong key plus a malformed context policy is a
                // 401 rather than a 400: a 400 would confirm to an unauthenticated caller that they
                // reached a real route and that their header spelling was the only problem.
                if (await ApplyCovenantPreBindingPolicyAsync(context).ConfigureAwait(false))
                {
                    return;
                }

                await ContinueWithMaintenanceRefusalAsync(context, next).ConfigureAwait(false);

                return;
            }

            await ApiKeyAuthenticator.Unauthorized(context).ExecuteAsync(context).ConfigureAwait(false);
        });
    }

    private static async Task<bool> HideRecoveryIneligibleAnonymousRouteAsync(
        HttpContext context)
    {
        if (context.GetEndpoint()?.Metadata
                .GetMetadata<InstallationResetRecoveryHiddenRouteMetadata>() is null
            || context.RequestServices.GetService<InstallationResetApiAdmission>()?
                .ActiveRecovery is null)
        {
            return false;
        }

        context.Response.StatusCode = StatusCodes.Status404NotFound;

        await context.Response.CompleteAsync().ConfigureAwait(false);

        return true;
    }

    /// <summary>
    /// Runs the rest of the pipeline, answering a gate that closes under an admitted request.
    /// </summary>
    /// <remarks>
    /// Admission refuses what arrives after a transition begins. This is the other half: a request
    /// admitted a moment earlier is drained, and while it drains it can still reach SQLite and be
    /// refused there. Answering it here rather than leaving it to the framework's exception middleware
    /// is what keeps the two answers identical — that middleware registers its own cache-header clear
    /// through <c>OnStarting</c> before any handler runs, and those callbacks run last-registered-first,
    /// so a handler can never put back the exact <c>no-store, private</c> tuple #128 requires. It also
    /// covers the surfaces admission deliberately does not gate: <c>/metrics</c> queries the database
    /// on every scrape, and without this each scrape during a maintenance window would be a <c>500</c>
    /// logged at Error with the request path.
    ///
    /// <para>The refusal is swallowed rather than rethrown once it is answered, and swallowed when the
    /// response has already started too: a response whose first byte has left is finished by its own
    /// writer, and rethrowing only hands the framework something to log at Error about a window that
    /// was expected.</para>
    /// </remarks>
    private static async Task ContinueWithMaintenanceRefusalAsync(HttpContext context, Func<Task> next)
    {
        try
        {
            await next().ConfigureAwait(false);
        }
        catch (GrimoireMaintenanceUnavailableException)
        {
            _ = await GrimoireMaintenanceRefusal.TryWriteAsync(context).ConfigureAwait(false);
        }
        catch (GrimoireConnectionUnavailableException failed)
        {
            // The framework bypasses exception handlers once a response has started and clears cache
            // headers on other failures. Handle this safe typed fault here to preserve both surfaces.
            ArcanumExceptionHandler handler = new(
                context.RequestServices.GetRequiredService<ILogger<ArcanumExceptionHandler>>());

            _ = await handler.TryHandleAsync(context, failed, context.RequestAborted).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Takes this request's Grimoire admission, reporting whether the pipeline may continue.
    /// </summary>
    /// <remarks>
    /// Returns <see langword="false"/> only when the request must be refused; the caller writes the
    /// refusal. It runs in both branches of the gate above, after whichever authentication that
    /// branch performs and before every later decision, because the parent design's order is
    /// authentication, then Grimoire admission, then installation-reset admission and Covenant
    /// pre-binding, then the endpoint.
    ///
    /// <para><b>This method is deliberately synchronous, and that is load-bearing rather than
    /// incidental.</b> Admitting a request records its ordinary lifetime in the gate's static
    /// <c>AsyncLocal</c>, and that lifetime is what lets an already-admitted request keep opening its
    /// connection once maintenance has begun closing — including the reset request that is promoted
    /// out of its own drain. An <c>AsyncLocal</c> written inside an <c>async</c> method does not
    /// survive that method's return, so taking the lease behind an <c>await</c> would discard the
    /// lifetime before the pipeline ever reached the endpoint: every request would appear to have no
    /// live lifetime, and the initiator of an erasure would be refused by its own transition. Taken
    /// from the delegate's own frame, the write is carried forward across its later awaits.</para>
    ///
    /// <para>Selection is by path and never by API-key metadata. That is the whole of the exclusion
    /// rule: <see cref="PathString.StartsWithSegments(PathString, StringComparison)"/> compares whole
    /// segments, so an authenticated <c>/metrics</c> is outside both prefixes, <c>/apiary</c> is not
    /// inside <c>/api</c>, and <c>/v10</c> is not inside <c>/v1</c> — while an anonymous or
    /// peer-authenticated route that really is under <c>/api</c> stays protected.</para>
    ///
    /// <para>A request that matched no route this host mapped is left alone. It takes the anonymous
    /// branch and is never authenticated, so refusing it would answer a maintenance <c>503</c> to a
    /// caller who presented no key — telling them both that the prefix is real and that this
    /// installation is mid-transition — in place of the <c>404</c> or <c>405</c> that costs nothing.
    /// It also runs no endpoint, so there is no work for admission to prevent. The test is
    /// <see cref="RouteEndpoint"/> rather than merely non-null, because routing answers a method
    /// mismatch with an endpoint of its own that no <c>Map</c> call produced.</para>
    ///
    /// <para>The holder is resolved rather than the gate, and it is resolved <i>here</i> on purpose.
    /// It is the first scoped service the request touches, so the container creates it first and
    /// disposes it last — after the pooled context has gone back and after every response-completed
    /// writer has run. Releasing the lease in a <c>finally</c> after <c>next()</c> would invert that
    /// and leave those writers with no live lifetime.</para>
    /// </remarks>
    private static bool TryAdmitGrimoireRequest(HttpContext context)
    {
        if (context.GetEndpoint() is not RouteEndpoint endpoint
            || endpoint.Metadata.GetMetadata<GrimoireAdmissionExemptRouteMetadata>() is not null)
        {
            return true;
        }

        if (!context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase)
            && !context.Request.Path.StartsWithSegments("/v1", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (context.RequestServices.GetService<GrimoireRequestAdmissionScope>() is not { } admission)
        {
            // A host that maps these endpoints without the Arcanum infrastructure stack has no
            // Grimoire, so there is no admission to take and nothing for a refusal to protect. The
            // two stages below answer an absent service exactly this way. That the composed host does
            // register it is a composition contract, held by its own test rather than by a throw here.
            return true;
        }

        // The kind comes from the route's own marker rather than from its path, so a route that moves
        // or is renamed carries its classification with it. Only the declared quiesceable class takes
        // a revocable lease; every other streaming class, and every unmarked route, takes a finite one
        // and is drained through completion. Finite is the safe default on purpose — forgetting the
        // marker on a new streaming route makes a transition slow rather than cutting a response
        // mid-frame, and the streaming-route inventory is what stops it staying forgotten.
        return admission.TryAdmit(
            endpoint.Metadata.GetMetadata<GrimoireStreamRouteMetadata>() is
            { Class: GrimoireStreamClass.GrimoireQuiesceableStream }
                ? GrimoireRequestKind.QuiesceableStream
                : GrimoireRequestKind.Finite);
    }

    /// <summary>
    /// Applies the recovery-host API gate after API-key authentication but before Covenant authority,
    /// request-body limits, parameter binding, or route handlers.
    /// </summary>
    private static async Task<bool> ApplyInstallationResetRecoveryAdmissionAsync(
        HttpContext context)
    {
        if (context.RequestServices.GetService<InstallationResetApiAdmission>()?
                .ActiveRecovery is null)
        {
            return false;
        }

        InstallationResetRecoveryApiRouteMetadata? admitted = context.GetEndpoint()?.Metadata
            .GetMetadata<InstallationResetRecoveryApiRouteMetadata>();

        if (admitted is not null
            && string.Equals(
                context.Request.Method,
                admitted.Method,
                StringComparison.Ordinal))
        {
            return false;
        }

        const string Message =
            "An installation factory reset is active; only its recovery operation is available.";

        IResult blocked;

        if (context.Request.Path.StartsWithSegments(
                "/v1",
                StringComparison.OrdinalIgnoreCase))
        {
            blocked = Results.Json(
                new OpenAiErrorResponse(
                    new OpenAiErrorDetail(
                        Message,
                        "invalid_request_error",
                        Param: null,
                        Code: "installation_reset_in_progress")),
                ArcanumJsonContext.Default.OpenAiErrorResponse,
                statusCode: StatusCodes.Status409Conflict);
        }
        else
        {
            blocked = Results.Json(
                ApiResponse<string>.FromResult(
                    Result<string>.Failure(
                        new Error(ErrorCodes.Data.ResetInProgress, Message)),
                    context.TraceIdentifier),
                ArcanumJsonContext.Default.ApiResponseString,
                statusCode: StatusCodes.Status409Conflict);
        }

        await blocked.ExecuteAsync(context).ConfigureAwait(false);

        return true;
    }

    /// <summary>
    /// Decides this request's Covenant context policy and issues its typed authority, both before the
    /// endpoint delegate — and therefore before parameter binding — runs.
    /// </summary>
    /// <remarks>
    /// Returns <see langword="true"/> when it has already written a refusal and the pipeline must stop.
    ///
    /// <para>Order is the contract: API-key authentication, then context-policy validation, then
    /// authority issuance, then body-size enforcement and binding. Deciding either of these after
    /// binding would mean deciding after the body was read — and <c>POST /v1/files</c> raises the
    /// multipart ceiling to 513 MiB, so "after binding" can mean half a gigabyte spooled to disk for a
    /// caller whose header was never going to be accepted (§10.18).</para>
    ///
    /// <para>A route that did not declare <see cref="CovenantContextPolicyRequirementMetadata"/>
    /// rejects the header outright rather than ignoring it. A caller that sent <c>none</c> to a route
    /// that silently discarded it believes it suppressed durable context it in fact sent.</para>
    /// </remarks>
    private static async Task<bool> ApplyCovenantPreBindingPolicyAsync(HttpContext context)
    {
        Endpoint? endpoint = context.GetEndpoint();

        bool allowsContext =
            endpoint?.Metadata.GetMetadata<CovenantContextPolicyRequirementMetadata>() is not null;

        Result<CovenantContextPolicy> policy = CovenantContextPolicyParser.Parse(context.Request);

        if (policy.IsFailure)
        {
            await CovenantAuthorityRefusal
                .InvalidContextPolicy(context, policy.Error)
                .ExecuteAsync(context)
                .ConfigureAwait(false);

            return true;
        }

        if (policy.Value is CovenantContextPolicy.None && !allowsContext)
        {
            await CovenantAuthorityRefusal
                .InvalidContextPolicy(
                    context,
                    new Error(
                        ErrorCodes.Covenant.InvalidScope,
                        $"{ArcanumApiHeaders.ContextPolicy} is not meaningful on this route."))
                .ExecuteAsync(context)
                .ConfigureAwait(false);

            return true;
        }

        CovenantRequestFeatures.RecordContextPolicy(context, policy.Value);

        if (policy.Value is CovenantContextPolicy.None)
        {
            // Echoed so a client can confirm the policy the server actually applied rather than
            // assuming its header was understood. It is exposed through CORS for the same reason.
            context.Response.Headers[ArcanumApiHeaders.ContextPolicy] = "none";
        }

        if (endpoint?.Metadata.GetMetadata<CovenantAuthorityRequirementMetadata>() is not
            { } requirementMetadata)
        {
            IssueConditionalSensitivityPurgeAuthority(context, endpoint);

            return false;
        }

        IOperatorAuthorityContextIssuer? issuer =
            context.RequestServices.GetService<IOperatorAuthorityContextIssuer>();

        if (issuer is null)
        {
            // A host composed without the Covenant authority stack cannot mint a context, and a
            // route that declared a requirement must not run without one. The filter refuses on the
            // absent feature; nothing here invents authority to fill the gap.
            return false;
        }

        Result<OperatorAuthorityContext> issued = issuer.Issue(requirementMetadata.Requirement);

        if (issued.IsFailure)
        {
            CovenantRequestFeatures.MarkProtectedResponse(context);

            await new CovenantUnavailableAuthorityResult(issued.Error)
                .ExecuteAsync(context)
                .ConfigureAwait(false);

            return true;
        }

        CovenantRequestFeatures.MarkProtectedResponse(context);

        CovenantRequestFeatures.RecordAuthority(
            context,
            new CovenantAuthorityFeature(
                issued.Value,
                requirementMetadata.Requirement,
                issued.Value.AuthorityEpoch));

        return false;
    }

    /// <summary>
    /// Issues a retention-purge authority for a route that <em>may</em> delete a labelled artifact.
    /// </summary>
    /// <remarks>
    /// Best-effort on purpose, and never a refusal. These are pre-existing deletion routes: on an
    /// installation with no Covenant arm there is no issuer, nothing is issued, and the request behaves
    /// exactly as it did before this boundary existed. When a label is actually found without an
    /// authority behind it, the purger refuses — so the failure lands on the one request that would
    /// have removed protected state rather than on every request that would not (§10.20.2).
    ///
    /// <para>The response is marked protected only when a context is actually issued, so a route that
    /// issued nothing keeps its previous headers byte-for-byte.</para>
    /// </remarks>
    private static void IssueConditionalSensitivityPurgeAuthority(HttpContext context, Endpoint? endpoint)
    {
        if (endpoint?.Metadata.GetMetadata<CovenantConditionalSensitivityPurgeMetadata>() is null)
        {
            return;
        }

        if (context.RequestServices.GetService<IOperatorAuthorityContextIssuer>() is not { } issuer)
        {
            return;
        }

        Result<OperatorAuthorityContext> issued =
            issuer.Issue(CovenantAuthorityRequirement.SensitivityRetentionPurge);

        if (issued.IsFailure)
        {
            return;
        }

        CovenantRequestFeatures.MarkProtectedResponse(context);

        CovenantRequestFeatures.RecordAuthority(
            context,
            new CovenantAuthorityFeature(
                issued.Value,
                CovenantAuthorityRequirement.SensitivityRetentionPurge,
                issued.Value.AuthorityEpoch));
    }

    private sealed class CovenantUnavailableAuthorityResult(Error error) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            CovenantProtectedResponseHeaders.Apply(httpContext.Response);

            httpContext.Response.StatusCode = ArcanumErrorMapper.ResolveStatusCode(error.Code);

            httpContext.Response.ContentType = "application/json; charset=utf-8";

            await System.Text.Json.JsonSerializer
                .SerializeAsync(
                    httpContext.Response.Body,
                    ApiResponse<bool>.FromResult(
                        Result<bool>.Failure(error),
                        httpContext.TraceIdentifier),
                    ArcanumJsonContext.Default.ApiResponseBoolean,
                    httpContext.RequestAborted)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Attaches both halves of the API-key gate — the metadata marker the pre-binding middleware reads
    /// and <see cref="ApiKeyEndpointFilter"/> as defence in depth — so a route can never carry one
    /// without the other.
    /// </summary>
    internal static RouteGroupBuilder RequireArcanumApiKey(this RouteGroupBuilder group)
        => group
            .AddEndpointFilter<ApiKeyEndpointFilter>()
            .WithMetadata(ApiKeyRequirementMetadata.Instance);

    /// <inheritdoc cref="RequireArcanumApiKey(RouteGroupBuilder)"/>
    internal static RouteHandlerBuilder RequireArcanumApiKey(this RouteHandlerBuilder route)
        => route
            .AddEndpointFilter<ApiKeyEndpointFilter>()
            .WithMetadata(ApiKeyRequirementMetadata.Instance);

    public static void MapArcanumEndpoints(this WebApplication app)
    {
        // Ahead of authentication, as the host-filtering middleware is: a name admitted only for the
        // callback route is refused everywhere else before anything about the route is answered.
        app.UseArcanumCallbackAuthorityScope();

        // Must be installed before the endpoints it guards can be reached; see the method's remarks
        // for why the key cannot be checked by an endpoint filter alone.
        app.UseArcanumApiKeyAuthentication();

        bool rateLimitEnabled = IsRateLimitEnabled(app.Configuration);

        RouteHandlerBuilder presence = app.MapArcanumPresenceEndpoint();

        if (rateLimitEnabled)
        {
            presence.RequireRateLimiting(ArcanumRateLimiterPolicyName);
        }

        RouteGroupBuilder openAiV1 = app
            .MapGroup("/v1")
            .RequireArcanumApiKey();

        if (rateLimitEnabled)
        {
            openAiV1 = openAiV1.RequireRateLimiting(ArcanumRateLimiterPolicyName);
        }

        openAiV1.MapOpenAiV1ChatCompletions();

        openAiV1.MapOpenAiV1Embeddings();

        openAiV1.MapOpenAiV1Models();

        openAiV1.MapOpenAiV1Moderations();

        openAiV1.MapOpenAiV1ImagesStubs();

        openAiV1.MapOpenAiV1AudioStubs();

        openAiV1.MapOpenAiV1Files();

        openAiV1.MapOpenAiV1Batches();

        var apiGroup = app
            .MapGroup("/api")
            .RequireArcanumApiKey();

        if (rateLimitEnabled)
        {
            apiGroup = apiGroup.RequireRateLimiting(ArcanumRateLimiterPolicyName);
        }

        // Canonical path stays GET /metrics (not /api/metrics). Auth is attached via
        // RequireArcanumApiKey when RequireApiKey is effective (default true; false only on loopback).
        RouteHandlerBuilder metrics = app.MapMetricsEndpoint();

        metrics.WithMetadata(InstallationResetRecoveryBlockedRouteMetadata.Instance);

        if (IsMetricsRequireApiKeyEffective(app.Configuration))
        {
            metrics.RequireArcanumApiKey();

            if (rateLimitEnabled)
            {
                metrics.RequireRateLimiting(ArcanumRateLimiterPolicyName);
            }
        }

        apiGroup.MapOpenApi();

        bool enableScalar = string.Equals(
            app.Configuration["Arcanum:Features:ScalarUi"]?.Trim(),
            bool.TrueString,
            StringComparison.OrdinalIgnoreCase);

        if (enableScalar)
        {
            RouteGroupBuilder scalarGroup = apiGroup
                .MapGroup(string.Empty)
                .AddEndpointFilter(static async (EndpointFilterInvocationContext context, EndpointFilterDelegate next) =>
                {
                    object? result = await next(context).ConfigureAwait(false);

                    HttpResponse response = context.HttpContext.Response;

                    if (!response.Headers.ContainsKey("Content-Security-Policy"))
                    {
                        // Scalar's rendered page ships one inline, src-less <script type="module">
                        // bootstrap alongside its same-origin embedded bundle — script-src 'self' alone
                        // satisfies the bundle but blocks the inline script, so the page renders an
                        // empty <div id="app">. WithNonce() below makes Scalar emit a fresh
                        // per-request nonce on every script tag, including the inline one, and stash it
                        // on HttpContext.Items under NonceHttpContextItemKey for exactly this middleware
                        // to read, so the CSP's nonce source matches what the page actually emits.
                        string? nonce = context.HttpContext.Items[ScalarOptions.NonceHttpContextItemKey] as string;

                        string scriptSrc = string.IsNullOrEmpty(nonce)
                            ? "'self'"
                            : $"'self' 'nonce-{nonce}'";

                        response.Headers.Append(
                            "Content-Security-Policy",
                            $"default-src 'self'; script-src {scriptSrc}; style-src 'self'; img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'");
                    }

                    if (!response.Headers.ContainsKey("X-Content-Type-Options"))
                    {
                        response.Headers.Append("X-Content-Type-Options", "nosniff");
                    }

                    return result;
                });

            scalarGroup.MapScalarApiReference(static options => options.WithNonce());
        }

        apiGroup.MapHealthEndpoints();

        apiGroup.MapServerLifecycleEndpoints();

        apiGroup.MapRepairActivationDrain();

        apiGroup.MapMetamagicEndpoints();

        apiGroup.MapLongRunningOperationEndpoints();

        apiGroup.MapConfigurationEndpoints();

        apiGroup.MapCovenantInspectionEndpoints();

        apiGroup.MapCovenantMutationEndpoints();

        apiGroup.MapDataRetentionEndpoints();

        apiGroup.MapIntelligenceEndpoints();

        apiGroup.MapToolInvokeEndpoints();

        apiGroup.MapWebWorkflowEndpoints();

        apiGroup.MapAuditEndpoints();

        apiGroup.MapGuardrailsAuditEndpoints();

        apiGroup.MapMcpEndpoints();

        apiGroup.MapDiagnosticMcpInvocationEndpoints();

        apiGroup.MapHostDefectEndpoints();

        apiGroup.MapPerceptionEndpoints();

        apiGroup.MapLoreEndpoints();

        apiGroup.MapSagaEndpoints();

        apiGroup.MapMemoryEndpoints();

        apiGroup.MapSagaCurationEndpoints();

        apiGroup.MapLongRestEndpoints();

        apiGroup.MapLexiconCurationEndpoints();

        apiGroup.MapMemoryErasureEndpoints();

        apiGroup.MapSpellEndpoints();

        apiGroup.MapSpellAuthoringEndpoints();

        apiGroup.MapSpellExecutionEndpoints();

        apiGroup.MapCampaignEndpoints();

        apiGroup.MapSessionEndpoints();

        apiGroup.MapSessionDivinationEndpoints();

        apiGroup.MapSanctumEndpoints();

        apiGroup.MapWardEndpoints();

        apiGroup.MapPromptEndpoints();

        apiGroup.MapApprenticeEndpoints();

        apiGroup.MapGuildEndpoints();

        ArcanumSettings startupSettings = app.Services.GetRequiredService<IOptionsMonitor<ArcanumSettings>>().CurrentValue;

        apiGroup.MapConclaveEndpoints();

        apiGroup.MapA2AServer(startupSettings);

        // Mapped on the root app rather than apiGroup: the caller is a peer agent, which does not hold
        // this instance's API key, so the route authenticates on a per-Sending secret instead (issue #67).
        app.MapA2ACallbacks(startupSettings, rateLimitEnabled ? ArcanumRateLimiterPolicyName : null);

        apiGroup.MapCodexEndpoints();

        apiGroup.MapProviderTestEndpoints();

        apiGroup.MapLocalRuntimeEndpoints();

        apiGroup.MapProvingGroundsEndpoints();
        ProvingGrounds.MemoryEvaluation.MemoryEvaluationEndpoints.MapMemoryEvaluationEndpoints(apiGroup);

        apiGroup.MapWorkspaceEndpoints();

        apiGroup.MapWorkspaceDivinationEndpoints();

        apiGroup.MapWorkspaceIndexInspectorEndpoints();

        apiGroup.MapEmbeddingsResetEndpoints();

        apiGroup.MapEventEndpoints();

        apiGroup.MapDaemonEndpoints();
    }
}
