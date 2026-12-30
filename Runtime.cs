using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DynamicHttp;

public sealed class DynamicHttpRegistry
{
    private readonly DynamicHttpOptions _options;
    private readonly ILogger? _logger;
    private readonly Lazy<IReadOnlyList<EndpointDefinition>> _definitions;

    public DynamicHttpRegistry(DynamicHttpOptions options, ILoggerFactory? loggerFactory = null)
    {
        _options = options;
        _logger = loggerFactory?.CreateLogger("DynamicHttp");
        _definitions = new(() => DynamicHttpDiscovery.Build(_options.Assemblies, _logger),
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    internal IReadOnlyList<EndpointDefinition> Definitions => _definitions.Value;

    internal ILogger? Logger => _logger;

    internal bool RequireAuthorizationByDefault => _options.RequireAuthorizationByDefault;

    internal bool RequireAntiforgeryByDefault => _options.RequireAntiforgeryByDefault;

    internal bool RequireAntiforgeryByDefaultSet => _options.RequireAntiforgeryByDefaultSet;

    internal bool ValidateModels => _options.ValidateModels;

    internal long? MaxRequestBodyBytes => _options.MaxRequestBodyBytes;
}

public static class DynamicHttpEndpointRouteBuilderExtensions
{
    private static readonly ConditionalWeakTable<IEndpointRouteBuilder, object> MappedBuilders = new();

    public static IEndpointRouteBuilder MapDynamicHttp(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        if (MappedBuilders.TryGetValue(endpoints, out _))
        {
            // Mapping is idempotent: calling it again must not register duplicate endpoints,
            // which would make routing ambiguous at request time.
            return endpoints;
        }

        var registry = endpoints.ServiceProvider.GetService<DynamicHttpRegistry>();

        if (registry is null)
        {
            throw new DynamicHttpConfigurationException(
                "DynamicHttp configuration error: AddDynamicHttp() must be called before MapDynamicHttp().");
        }

        IReadOnlyList<EndpointDefinition> definitions = registry.Definitions;

        // RequireAuthorizationByDefault only adds a bare RequireAuthorization() to non-anonymous
        // endpoints without authorization metadata, so the option alone must not force
        // authorization services when every endpoint is anonymous.
        bool requiresDefaultAuthorization = registry.RequireAuthorizationByDefault &&
            definitions.Any(definition =>
                !definition.AllowAnonymous && definition.Authorization.Count == 0);

        bool hasAuthorizationMetadata = requiresDefaultAuthorization ||
            definitions.Any(definition =>
                definition.Authorization.Count > 0 && !definition.AllowAnonymous);

        IAuthorizationPolicyProvider? policyProvider =
            endpoints.ServiceProvider.GetService<IAuthorizationPolicyProvider>();

        // The mapped delegate enforces a configured fallback policy too, so a fallback-only
        // application needs exactly the same services as one with explicit authorization metadata.
        AuthorizationPolicy? fallbackPolicy = policyProvider is null
            ? null
            : policyProvider.GetFallbackPolicyAsync().GetAwaiter().GetResult();
        bool hasFallbackPolicy = fallbackPolicy is not null &&
            definitions.Any(definition => !definition.AllowAnonymous);

        if ((hasAuthorizationMetadata || hasFallbackPolicy) &&
            (endpoints.ServiceProvider.GetService<IAuthorizationService>() is null ||
                policyProvider is null ||
                endpoints.ServiceProvider.GetService<IPolicyEvaluator>() is null))
        {
            throw new DynamicHttpConfigurationException(
                "DynamicHttp configuration error: endpoints that require authorization need " +
                "AddAuthorization()/AddAuthorizationBuilder(). DynamicHttp enforces authorization " +
                "itself, so this fails at startup instead of allowing anonymous access. " +
                "UseAuthentication() is still required to populate HttpContext.User.");
        }

        if (hasAuthorizationMetadata || hasFallbackPolicy)
        {
            // PolicyEvaluator.AuthenticateAsync calls HttpContext.AuthenticateAsync, so authorized
            // endpoints need authentication services even when the application uses a custom
            // middleware to populate HttpContext.User. Without this check every protected request
            // would fail with an InvalidOperationException at request time.
            if (endpoints.ServiceProvider.GetService<IAuthenticationService>() is null)
            {
                throw new DynamicHttpConfigurationException(
                    "DynamicHttp configuration error: endpoints that require authorization need " +
                    "AddAuthentication() (with at least one scheme). DynamicHttp enforces " +
                    "authorization itself, so this fails at startup instead of at request time.");
            }

            // Validate the effective schemes the mapped delegate will use for every
            // non-anonymous endpoint. The scheme resolution mirrors
            // AuthorizationPolicy.CombineAsync (including when a named policy suppresses the
            // default policy), so startup checks match runtime behavior without requiring every
            // referenced named policy to be registered at mapping time.
            ValidateAuthorizationPolicies(endpoints.ServiceProvider, policyProvider!, definitions,
                registry.RequireAuthorizationByDefault, fallbackPolicy);
        }

        bool requireAntiforgeryByDefault = registry.RequireAntiforgeryByDefault;

        if (!registry.RequireAntiforgeryByDefaultSet &&
            UsesCookieAuthenticationByDefault(endpoints.ServiceProvider))
        {
            // Cookie authentication is the default scheme and the application did not make an
            // explicit antiforgery choice. Enable CSRF protection for unsafe methods; registering
            // AddAntiforgery() is still required, and the check fails closed without it.
            requireAntiforgeryByDefault = true;
            endpoints.ServiceProvider.GetService<ILoggerFactory>()
                ?.CreateLogger("DynamicHttp")
                .LogWarning(
                    "DynamicHttp: the default authentication scheme uses cookies, so antiforgery " +
                    "validation is enabled for unsafe methods. Register AddAntiforgery() and send a " +
                    "token, or explicitly set RequireAntiforgeryByDefault = false to opt out.");
        }

        foreach (var definition in registry.Definitions)
        {
            var route = endpoints.MapMethods(definition.Route,
                [definition.HttpMethod],
                async (HttpContext context) =>
                {
                    // The registry already owns a logger created from the application factory;
                    // resolving it here would repeat the lookup on every request. Fall back only
                    // when the registry was built without an ILoggerFactory.
                    ILogger logger = registry.Logger ??
                        context.RequestServices
                            .GetRequiredService<ILoggerFactory>()
                            .CreateLogger("DynamicHttp");

                    Stopwatch? stopwatch = logger.IsEnabled(LogLevel.Debug)
                        ? Stopwatch.StartNew()
                        : null;

                    try
                    {
                        // Enforce authorization first: a rejected request must not parse a body or
                        // consume an antiforgery token. This makes authorization fail closed even
                        // when the application forgot app.UseAuthorization().
                        // UseAuthorization() has already evaluated (and enforced) the policy for this
                        // endpoint: running it again would execute every handler twice.
                        if (!context.Items.ContainsKey(AuthorizationMiddlewareInvokedKey) &&
                            !await AuthorizeAsync(context))
                        {
                            return Results.Empty;
                        }

                        // Enforce the body limit first: antiforgery may read a form body, so an
                        // oversized request must be rejected before any body parsing happens.
                        EnforceRequestBodyLimit(context, registry.MaxRequestBodyBytes);

                        // An explicit [DynamicAntiforgery] always validates, even on a safe method
                        // such as GET: the developer deliberately opted in. The option only infers
                        // the requirement for methods that can change state.
                        if (definition.RequireAntiforgery ||
                            (!IsSafeMethod(definition.HttpMethod) &&
                                (requireAntiforgeryByDefault ||
                                    (!registry.RequireAntiforgeryByDefaultSet &&
                                        await UsesCookieSchemeAsync(context)))))
                        {
                            await ValidateAntiforgeryAsync(context);
                        }

                        object?[] arguments = new object?[definition.Parameters.Count];

                        for (int i = 0; i < definition.Parameters.Count; i++)
                        {
                            object? argument = await DynamicHttpBinding.BindAsync(context, definition.Parameters[i]);
                            DynamicHttpBinding.Validate(argument, definition.Parameters[i],
                                context.RequestServices, registry.ValidateModels);
                            arguments[i] = argument;
                        }

                        object service = context.RequestServices.GetRequiredService(definition.ServiceType);
                        object? result = definition.Invoker(service, arguments);

                        result = await DynamicHttpAwaiting.AwaitAsync(result);

                        return result is IResult httpResult ? httpResult : Results.Ok(result);
                    }
                    catch (Exception exception) when (exception is not IHttpException and not BadHttpRequestException)
                    {
                        // Controlled HTTP exceptions (400, 404, …) are intentionally thrown by
                        // the service; DynamicHttpExceptionHandler logs them at Information. Log
                        // only unexpected errors here, and mark them so the handler does not log
                        // the same exception a second time.
                        if (!IsClientDisconnect(exception, context.RequestAborted))
                        {
                            context.Items[DynamicHttpExceptionHandler.LoggedExceptionItemKey] = true;

                            // Do not attach the exception object at Error: messages from the
                            // endpoint or a downstream library can contain connection strings,
                            // query parameters or PII. Keep a stable message and the exception
                            // type; the full exception is available at Debug for diagnostics.
                            logger.LogError(
                                "DynamicHttp invocation failed for {Service}.{Method} with {ExceptionType}",
                                definition.ServiceType.Name,
                                definition.Method.Name,
                                exception.GetType().FullName);

                            if (logger.IsEnabled(LogLevel.Debug))
                            {
                                logger.LogDebug(exception,
                                    "DynamicHttp invocation failed for {Service}.{Method}",
                                    definition.ServiceType.Name,
                                    definition.Method.Name);
                            }
                        }

                        throw;
                    }
                    // Without UseDynamicHttpExceptionHandling() a controlled 4xx would otherwise
                    // surface as a 500. With the middleware, it keeps owning these exceptions.
                    catch (Exception exception) when (
                        (exception is IHttpException || exception is BadHttpRequestException) &&
                        !context.Response.HasStarted &&
                        !context.Items.ContainsKey(DynamicHttpExceptionHandler.PipelineItemKey))
                    {
                        return DynamicHttpExceptionHandler.ToProblem(context, exception);
                    }
                    finally
                    {
                        if (stopwatch is not null)
                        {
                            logger.LogDebug("DynamicHttp {HttpMethod} {Route} completed in {ElapsedMs} ms",
                                definition.HttpMethod,
                                definition.Route,
                                stopwatch.Elapsed.TotalMilliseconds);
                        }
                    }
                });

            route.WithMetadata(definition);

            if (definition.AllowAnonymous)
            {
                route.AllowAnonymous();
            }

            foreach (AuthorizeAttribute authorization in definition.Authorization)
            {
                // Discovery normalizes each attribute (policy/roles/schemes) and applies all of
                // them to the same endpoint, so mixing DynamicHttp and framework attributes is
                // fail-closed.
                route.RequireAuthorization(authorization);
            }

            if (registry.RequireAuthorizationByDefault &&
                definition.Authorization.Count == 0 &&
                !definition.AllowAnonymous)
            {
                route.RequireAuthorization();
            }

            if (definition.Tags.Length > 0)
            {
                route.WithTags(definition.Tags);
            }

            if (definition.GroupName is not null)
            {
                route.WithGroupName(definition.GroupName);
            }

            foreach (var response in definition.Responses)
            {
                if (response.ResponseType is not null)
                {
                    route.Produces(response.StatusCode, response.ResponseType);
                }
                else
                {
                    route.Produces(response.StatusCode);
                }
            }
        }

        MappedBuilders.Add(endpoints, new object());

        return endpoints;
    }

    /// <summary>
    /// Enforces the endpoint's effective authorization policy inside the mapped delegate. This
    /// mirrors <c>AuthorizationMiddleware</c> so the result is the same when
    /// <c>UseAuthorization()</c> is present, and fails closed when it is missing. The endpoint
    /// metadata is the single source of truth, so application-added <c>[Authorize]</c> metadata
    /// and a configured fallback policy are honored too.
    /// </summary>
    internal static async Task<bool> AuthorizeAsync(HttpContext context)
    {
        Endpoint? endpoint = context.GetEndpoint();

        if (endpoint is null || endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null)
        {
            return true;
        }

        AuthorizationPolicy? policy = await GetPolicyAsync(context.RequestServices, endpoint);

        if (policy is null)
        {
            // No authorize metadata, no provider and no fallback policy: anonymous access is
            // intentional. Resolving the policy provider is deferred until metadata requires it,
            // so applications that never use authorization do not need AddAuthorization().
            return true;
        }

        IPolicyEvaluator evaluator = context.RequestServices.GetRequiredService<IPolicyEvaluator>();
        AuthenticateResult authentication = await evaluator.AuthenticateAsync(policy, context);
        PolicyAuthorizationResult result = await evaluator.AuthorizeAsync(
            policy, authentication, context, context);

        if (result.Succeeded)
        {
            return true;
        }

        await ChallengeOrForbidAsync(context, policy, result.Forbidden);

        return false;
    }

    // Set by AuthorizationMiddleware when it ran with a selected endpoint (EndpointMiddleware
    // relies on the same key). It is absent when UseAuthorization() is missing or precedes routing.
    private const string AuthorizationMiddlewareInvokedKey = "__AuthorizationMiddlewareWithEndpointInvoked";

    /// <summary>True when the endpoint's own policy authenticates with a cookie scheme.</summary>
    private static async Task<bool> UsesCookieSchemeAsync(HttpContext context)
    {
        Endpoint? endpoint = context.GetEndpoint();
        IAuthenticationSchemeProvider? schemes =
            context.RequestServices.GetService<IAuthenticationSchemeProvider>();

        if (schemes is null || endpoint is null ||
            endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null)
        {
            return false;
        }

        AuthorizationPolicy? policy = await GetPolicyAsync(context.RequestServices, endpoint);

        foreach (string name in policy?.AuthenticationSchemes ?? [])
        {
            AuthenticationScheme? scheme = await schemes.GetSchemeAsync(name);

            if (scheme is not null &&
                typeof(CookieAuthenticationHandler).IsAssignableFrom(scheme.HandlerType))
            {
                return true;
            }
        }

        return false;
    }

    private static readonly ConditionalWeakTable<Endpoint, Lazy<Task<AuthorizationPolicy?>>> EndpointPolicies = new();

    /// <summary>
    /// Resolves the endpoint's effective policy once when the registered provider allows caching
    /// (the default provider does). Providers that do not allow caching keep the previous
    /// per-request resolution so dynamic policies continue to work. A failed resolution is not
    /// cached, so a transient provider failure can be retried instead of poisoning the endpoint
    /// for the lifetime of the process.
    /// </summary>
    private static async Task<AuthorizationPolicy?> GetPolicyAsync(
        IServiceProvider services, Endpoint endpoint)
    {
        IAuthorizationPolicyProvider? policyProvider = services.GetService<IAuthorizationPolicyProvider>();

        if (policyProvider is null)
        {
            return await ResolvePolicyAsync(null, endpoint);
        }

        if (!policyProvider.AllowsCachingPolicies)
        {
            return await ResolvePolicyAsync(policyProvider, endpoint);
        }

        Lazy<Task<AuthorizationPolicy?>> lazy = EndpointPolicies.GetValue(
            endpoint,
            _ => new Lazy<Task<AuthorizationPolicy?>>(
                () => ResolvePolicyAsync(policyProvider, endpoint),
                LazyThreadSafetyMode.ExecutionAndPublication));

        try
        {
            return await lazy.Value;
        }
        catch
        {
            // Remove only this entry: a concurrent request may already have installed a fresh one.
            if (EndpointPolicies.TryGetValue(endpoint, out Lazy<Task<AuthorizationPolicy?>>? cached) &&
                ReferenceEquals(cached, lazy))
            {
                EndpointPolicies.Remove(endpoint);
            }

            throw;
        }
    }

    private static async Task<AuthorizationPolicy?> ResolvePolicyAsync(
        IAuthorizationPolicyProvider? policyProvider, Endpoint endpoint)
    {
        IReadOnlyList<IAuthorizeData> authorizeData =
            endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>();
        IReadOnlyList<AuthorizationPolicy> policies =
            endpoint.Metadata.GetOrderedMetadata<AuthorizationPolicy>();

        if (authorizeData.Count == 0 && policies.Count == 0)
        {
            return policyProvider is null ? null : await policyProvider.GetFallbackPolicyAsync();
        }

        if (policyProvider is null)
        {
            throw new DynamicHttpConfigurationException(
                "DynamicHttp configuration error: endpoints that require authorization need " +
                "AddAuthorization()/AddAuthorizationBuilder(). DynamicHttp enforces authorization " +
                "itself, so this fails closed instead of allowing anonymous access.");
        }

        return await AuthorizationPolicy.CombineAsync(policyProvider, authorizeData, policies);
    }

    /// <summary>
    /// Validates that every authentication scheme referenced by an enforced authorization policy
    /// is registered, and that policies without explicit schemes have a default challenge/forbid
    /// scheme. The effective schemes are determined the same way
    /// <c>AuthorizationPolicy.CombineAsync</c> combines metadata: named policies contribute their
    /// own schemes and suppress the default policy, while bare (or scheme-only) metadata inherits
    /// the default policy's schemes.
    /// </summary>
    private static void ValidateAuthorizationPolicies(IServiceProvider services,
        IAuthorizationPolicyProvider policyProvider,
        IReadOnlyList<EndpointDefinition> definitions,
        bool requireAuthorizationByDefault,
        AuthorizationPolicy? fallbackPolicy)
    {
        IAuthenticationSchemeProvider? schemeProvider =
            services.GetService<IAuthenticationSchemeProvider>();

        AuthorizationPolicy? defaultPolicy =
            policyProvider.GetDefaultPolicyAsync().GetAwaiter().GetResult();
        var namedPolicies = new Dictionary<string, AuthorizationPolicy?>(StringComparer.Ordinal);
        var schemes = new HashSet<string>(StringComparer.Ordinal);
        bool needsDefaultScheme = false;

        foreach (EndpointDefinition definition in definitions)
        {
            if (definition.AllowAnonymous)
            {
                continue;
            }

            var endpointSchemes = new List<string>();

            if (definition.Authorization.Count == 0)
            {
                if (requireAuthorizationByDefault)
                {
                    AddSchemes(endpointSchemes, defaultPolicy?.AuthenticationSchemes);
                }
                else if (fallbackPolicy is not null)
                {
                    AddSchemes(endpointSchemes, fallbackPolicy.AuthenticationSchemes);
                }
                else
                {
                    continue;
                }
            }
            else
            {
                foreach (AuthorizeAttribute authorization in definition.Authorization)
                {
                    bool usesDefaultPolicy = true;

                    if (!string.IsNullOrWhiteSpace(authorization.Policy))
                    {
                        if (!namedPolicies.TryGetValue(authorization.Policy, out AuthorizationPolicy? named))
                        {
                            named = policyProvider.GetPolicyAsync(authorization.Policy)
                                .GetAwaiter().GetResult();
                            namedPolicies[authorization.Policy] = named;
                        }

                        AddSchemes(endpointSchemes, named?.AuthenticationSchemes);
                        usesDefaultPolicy = false;
                    }

                    if (!string.IsNullOrWhiteSpace(authorization.Roles))
                    {
                        usesDefaultPolicy = false;
                    }

                    AddSchemes(endpointSchemes, SplitSchemes(authorization.AuthenticationSchemes));

                    if (usesDefaultPolicy)
                    {
                        AddSchemes(endpointSchemes, defaultPolicy?.AuthenticationSchemes);
                    }
                }
            }

            if (endpointSchemes.Count == 0)
            {
                needsDefaultScheme = true;
                continue;
            }

            foreach (string scheme in endpointSchemes)
            {
                schemes.Add(scheme);
            }
        }

        foreach (string scheme in schemes)
        {
            if (schemeProvider?.GetSchemeAsync(scheme).GetAwaiter().GetResult() is null)
            {
                throw new DynamicHttpConfigurationException(
                    $"DynamicHttp configuration error: authentication scheme '{scheme}' referenced " +
                    "by an authorized endpoint is not registered. Register it with " +
                    "AddAuthentication() or remove it from the authorization metadata.");
            }
        }

        if (!needsDefaultScheme)
        {
            return;
        }

        if (schemeProvider is not null &&
            schemeProvider.GetDefaultChallengeSchemeAsync().GetAwaiter().GetResult() is not null &&
            schemeProvider.GetDefaultForbidSchemeAsync().GetAwaiter().GetResult() is not null)
        {
            return;
        }

        throw new DynamicHttpConfigurationException(
            "DynamicHttp configuration error: endpoints that require authorization need a default " +
            "authentication scheme, but no default challenge/forbid scheme is registered. Call " +
            "AddAuthentication(\"<scheme>\") (or configure AuthenticationOptions.DefaultScheme); " +
            "endpoints that set AuthenticationSchemes explicitly do not need a default.");
    }

    private static void AddSchemes(List<string> target, IEnumerable<string>? source)
    {
        if (source is null)
        {
            return;
        }

        foreach (string scheme in source)
        {
            if (!string.IsNullOrWhiteSpace(scheme))
            {
                target.Add(scheme);
            }
        }
    }

    // AuthorizationPolicy.CombineAsync splits AuthenticationSchemes on commas only; mirroring
    // that separator keeps startup validation aligned with the runtime policy (for example
    // "Bearer Cookies" is one invalid scheme, not two schemes).
    private static IEnumerable<string> SplitSchemes(string? schemes) =>
        string.IsNullOrWhiteSpace(schemes)
            ? []
            : schemes.Split(',',
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static async Task ChallengeOrForbidAsync(HttpContext context,
        AuthorizationPolicy policy,
        bool forbid)
    {
        if (policy.AuthenticationSchemes.Count > 0)
        {
            foreach (string scheme in policy.AuthenticationSchemes)
            {
                if (forbid)
                {
                    await context.ForbidAsync(scheme);
                }
                else
                {
                    await context.ChallengeAsync(scheme);
                }
            }

            return;
        }

        if (forbid)
        {
            await context.ForbidAsync();
        }
        else
        {
            await context.ChallengeAsync();
        }
    }

    /// <summary>
    /// True when the effective default authentication scheme is a cookie handler. Cookie-
    /// authenticated applications are exposed to CSRF on unsafe methods, so antiforgery is
    /// enabled by default unless the application made an explicit choice. The scheme provider
    /// resolves DefaultAuthenticateScheme/DefaultChallengeScheme ahead of DefaultScheme (and
    /// selects the sole registered scheme on .NET 10/11), so its effective defaults are used
    /// instead of reimplementing option precedence. A PolicyScheme that forwards dynamically
    /// cannot be resolved statically; applications using one should set
    /// RequireAntiforgeryByDefault explicitly.
    /// </summary>
    internal static bool UsesCookieAuthenticationByDefault(IServiceProvider services)
    {
        IAuthenticationSchemeProvider? provider = services
            .GetService<IAuthenticationSchemeProvider>();

        if (provider is null)
        {
            return false;
        }

        AuthenticationScheme? scheme =
            provider.GetDefaultAuthenticateSchemeAsync().GetAwaiter().GetResult() ??
            provider.GetDefaultChallengeSchemeAsync().GetAwaiter().GetResult();

        return scheme is not null &&
            typeof(CookieAuthenticationHandler).IsAssignableFrom(scheme.HandlerType);
    }

    internal static async Task ValidateAntiforgeryAsync(HttpContext context)
    {
        // Validate directly instead of relying on AntiforgeryMiddleware. The framework rejects
        // endpoints carrying antiforgery metadata when app.UseAntiforgery() is missing, turning a
        // missing middleware into a 500. Validating here keeps the check fail-closed with a 400
        // whether or not the middleware is in the pipeline.
        IAntiforgery? antiforgery = context.RequestServices.GetService<IAntiforgery>();

        if (antiforgery is null)
        {
            throw new BadRequestHttpException("The antiforgery token is missing or invalid.");
        }

        try
        {
            await antiforgery.ValidateRequestAsync(context);
        }
        catch (AntiforgeryValidationException)
        {
            throw new BadRequestHttpException("The antiforgery token is missing or invalid.");
        }
    }

    internal static void EnforceRequestBodyLimit(HttpContext context, long? limit)
    {
        if (limit is not long maxRequestBodyBytes)
        {
            return;
        }

        if (context.Request.ContentLength > maxRequestBodyBytes)
        {
            throw PayloadTooLarge(maxRequestBodyBytes);
        }

        IHttpMaxRequestBodySizeFeature? feature =
            context.Features.Get<IHttpMaxRequestBodySizeFeature>();

        if (feature is { IsReadOnly: false })
        {
            // Never raise a limit that the server has already configured lower than ours.
            long current = feature.MaxRequestBodySize ?? long.MaxValue;
            feature.MaxRequestBodySize = Math.Min(current, maxRequestBodyBytes);

            return;
        }

        // The server feature is absent or read-only. For a chunked body the declared length is
        // unknown, so wrap the stream and count bytes as they are read. Keep a lower server-side
        // limit if the read-only feature exposes one.
        if (context.Request.ContentLength is null)
        {
            long effectiveLimit = feature?.MaxRequestBodySize is long serverLimit
                ? Math.Min(serverLimit, maxRequestBodyBytes)
                : maxRequestBodyBytes;

            context.Request.Body = new LimitedReadStream(context.Request.Body, effectiveLimit);
        }
    }

    /// <summary>
    /// True when the exception is the expected consequence of the client going away, so it must
    /// not be logged as a server error. <c>ConnectionResetException</c> derives from
    /// <see cref="System.IO.IOException"/>.
    /// </summary>
    internal static bool IsClientDisconnect(Exception exception, CancellationToken aborted) =>
        aborted.IsCancellationRequested &&
        exception is OperationCanceledException or System.IO.IOException;

    private static bool IsSafeMethod(string httpMethod) =>
        HttpMethods.IsGet(httpMethod) ||
        HttpMethods.IsHead(httpMethod) ||
        HttpMethods.IsOptions(httpMethod) ||
        HttpMethods.IsTrace(httpMethod);

    private static PayloadTooLargeHttpException PayloadTooLarge(long maxRequestBodyBytes) =>
        new($"The request body exceeds the configured limit of {maxRequestBodyBytes} bytes.");

    /// <summary>
    /// Counts bytes read from a request body and rejects the request when the configured limit
    /// is exceeded. Used when the server cannot enforce the limit through
    /// <see cref="IHttpMaxRequestBodySizeFeature"/>.
    /// </summary>
    private sealed class LimitedReadStream(Stream inner, long limit) : Stream
    {
        private long _bytesRead;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            Count(inner.Read(buffer, offset, Clamp(count)));

        public override int Read(Span<byte> buffer) =>
            Count(inner.Read(buffer[..Clamp(buffer.Length)]));

        public override int ReadByte()
        {
            Span<byte> buffer = stackalloc byte[1];
            int read = inner.Read(buffer);

            return read == 0 ? -1 : CountByte(buffer[0]);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            ReadAsyncCore(buffer, cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count,
            CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        private async ValueTask<int> ReadAsyncCore(Memory<byte> buffer,
            CancellationToken cancellationToken)
        {
            int read = await inner.ReadAsync(buffer[..Clamp(buffer.Length)], cancellationToken)
                .ConfigureAwait(false);

            return Count(read);
        }

        private int Count(int read)
        {
            if (read <= 0)
            {
                return read;
            }

            _bytesRead += read;

            if (_bytesRead > limit)
            {
                throw PayloadTooLarge(limit);
            }

            return read;
        }

        private int CountByte(byte value)
        {
            _bytesRead++;

            if (_bytesRead > limit)
            {
                throw PayloadTooLarge(limit);
            }

            return value;
        }

        private int Clamp(int requested)
        {
            if (requested <= 0)
            {
                return 0;
            }

            long remaining = limit - _bytesRead;

            if (remaining < 0)
            {
                throw PayloadTooLarge(limit);
            }

            // Read at most one byte past the limit so the overflow is detected without
            // buffering an arbitrarily large chunk. Only add the extra byte when it cannot
            // overflow: at long.MaxValue, remaining + 1 would wrap to long.MinValue and make
            // Clamp return 0 (a silent truncated body).
            long allowed = remaining >= requested ? requested : remaining + 1;

            return (int)allowed;
        }
    }
}
