using System.Net;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace DynamicHttp.Tests;

public sealed class AuthorizationTests
{
    [Fact]
    public async Task Policy_requires_claim()
    {
        await using WebApplication app = await StartAppAsync();
        var client = app.GetTestClient();

        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.SendAsync(Request("/api/auth/policy"))).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.SendAsync(Request("/api/auth/policy", User("mario")))).StatusCode);

        Assert.Equal(HttpStatusCode.OK,
            (await client.SendAsync(Request("/api/auth/policy", User("mario"), Permission("read")))).StatusCode);
    }

    [Fact]
    public async Task Policy_and_roles_are_enforced_together()
    {
        // Regression: the Policy branch used to create an AuthorizeAttribute without Roles, so a
        // user who satisfied the policy but lacked the role was allowed through.
        await using WebApplication app = await StartAppAsync();
        var client = app.GetTestClient();

        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.SendAsync(Request("/api/auth/policy-role", User("mario"), Permission("read")))).StatusCode);

        Assert.Equal(HttpStatusCode.OK,
            (await client.SendAsync(Request("/api/auth/policy-role",
                User("mario"),
                Permission("read"),
                Role("Admin")))).StatusCode);
    }

    [Fact]
    public async Task Roles_require_authentication_and_membership()
    {
        await using WebApplication app = await StartAppAsync();
        var client = app.GetTestClient();

        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.SendAsync(Request("/api/auth/role"))).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.SendAsync(Request("/api/auth/role", User("mario")))).StatusCode);

        Assert.Equal(HttpStatusCode.OK,
            (await client.SendAsync(Request("/api/auth/role", User("mario"), Role("Admin")))).StatusCode);
    }

    [Fact]
    public async Task Explicit_authentication_scheme_is_used()
    {
        await using WebApplication app = await StartAppAsync();
        var client = app.GetTestClient();

        // The default scheme rejects every request; only the explicit "Test" scheme succeeds.
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.SendAsync(Request("/api/auth/scheme"))).StatusCode);

        Assert.Equal(HttpStatusCode.OK,
            (await client.SendAsync(Request("/api/auth/scheme", User("mario")))).StatusCode);
    }

    [Fact]
    public async Task Class_level_policy_applies_to_methods()
    {
        await using WebApplication app = await StartAppAsync();
        var client = app.GetTestClient();

        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.SendAsync(Request("/api/auth/inherited", User("mario")))).StatusCode);

        Assert.Equal(HttpStatusCode.OK,
            (await client.SendAsync(Request("/api/auth/inherited", User("mario"), Permission("read")))).StatusCode);
    }

    [Fact]
    public async Task Allow_anonymous_on_method_overrides_class_policy()
    {
        await using WebApplication app = await StartAppAsync();
        var client = app.GetTestClient();

        var response = await client.GetAsync("/api/auth/public");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("\"public\"", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Framework_authorize_attribute_is_enforced()
    {
        await using WebApplication app = await StartAppAsync();
        var client = app.GetTestClient();

        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.SendAsync(Request("/api/framework-auth/protected"))).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.SendAsync(Request("/api/framework-auth/protected", User("mario")))).StatusCode);

        Assert.Equal(HttpStatusCode.OK,
            (await client.SendAsync(Request("/api/framework-auth/protected",
                User("mario"),
                Permission("read")))).StatusCode);
    }

    [Fact]
    public async Task Framework_allow_anonymous_overrides_class_policy()
    {
        await using WebApplication app = await StartAppAsync();
        var client = app.GetTestClient();

        var response = await client.GetAsync("/api/framework-auth/public");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("\"public\"", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Require_authorization_by_default_requires_authentication()
    {
        await using WebApplication app = await StartAppAsync(
            options => options.RequireAuthorizationByDefault = true,
            TestAuthHandler.SchemeName);
        var client = app.GetTestClient();

        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.GetAsync("/api/values/plain")).StatusCode);

        Assert.Equal(HttpStatusCode.OK,
            (await client.SendAsync(Request("/api/values/plain", User("mario")))).StatusCode);

        // [DynamicAllowAnonymous] still opts out of the default requirement.
        Assert.Equal(HttpStatusCode.OK,
            (await client.GetAsync("/api/auth/public")).StatusCode);
    }

    [Fact]
    public async Task Multiple_authorize_attributes_are_all_enforced()
    {
        await using WebApplication app = await StartAppAsync();
        var client = app.GetTestClient();

        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.SendAsync(Request("/api/auth/multiple"))).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.SendAsync(Request("/api/auth/multiple",
                User("mario"),
                Permission("read")))).StatusCode);

        Assert.Equal(HttpStatusCode.OK,
            (await client.SendAsync(Request("/api/auth/multiple",
                User("mario"),
                Permission("read"),
                Role("Admin")))).StatusCode);
    }

    [Fact]
    public async Task Framework_allow_anonymous_on_class_allows_anonymous_access()
    {
        await using WebApplication app = await StartAppAsync();
        var client = app.GetTestClient();

        var response = await client.GetAsync("/api/framework-anon-class");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("\"anon-class\"", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Interface_type_level_authorization_is_enforced()
    {
        await using WebApplication app = await StartAppAsync();
        var client = app.GetTestClient();

        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.SendAsync(Request("/api/interface-auth/protected"))).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.SendAsync(Request("/api/interface-auth/protected",
                User("mario")))).StatusCode);

        Assert.Equal(HttpStatusCode.OK,
            (await client.SendAsync(Request("/api/interface-auth/protected",
                User("mario"),
                Permission("read")))).StatusCode);
    }

    [Fact]
    public async Task Interface_method_level_authorization_is_enforced()
    {
        await using WebApplication app = await StartAppAsync();
        var client = app.GetTestClient();

        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.SendAsync(Request("/api/interface-method-auth/protected"))).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.SendAsync(Request("/api/interface-method-auth/protected",
                User("mario")))).StatusCode);

        Assert.Equal(HttpStatusCode.OK,
            (await client.SendAsync(Request("/api/interface-method-auth/protected",
                User("mario"),
                Role("Admin")))).StatusCode);
    }

    [Fact]
    public void Interface_method_authorize_with_class_allow_anonymous_throws()
    {
        var method = typeof(InterfaceMethodAuthorizeAndClassAnonymous)
            .GetMethod(nameof(InterfaceMethodAuthorizeAndClassAnonymous.Get))!;

        Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.ValidateAuthorization(
                typeof(InterfaceMethodAuthorizeAndClassAnonymous), method));
    }

    [Fact]
    public void Interface_type_authorize_with_class_allow_anonymous_throws()
    {
        var method = typeof(InterfaceTypeAuthorizeAndClassAnonymous)
            .GetMethod(nameof(InterfaceTypeAuthorizeAndClassAnonymous.Get))!;

        Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.ValidateAuthorization(
                typeof(InterfaceTypeAuthorizeAndClassAnonymous), method));
    }

    [Fact]
    public async Task Require_authorization_by_default_requires_authorization_services()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddDynamicHttp(options =>
        {
            options.ScanAssemblies(typeof(AuthorizationService).Assembly);
            options.RequireAuthorizationByDefault = true;
        });

        await using WebApplication app = builder.Build();

        Assert.Throws<DynamicHttpConfigurationException>(() => app.MapDynamicHttp());
    }

    [Fact]
    public async Task Authorization_is_enforced_without_authorization_middleware()
    {
        // Regression: authorization used to be metadata-only. If the application forgot
        // app.UseAuthorization(), every [DynamicAuthorize] endpoint executed anonymously.
        await using WebApplication app = await StartAppAsync(useAuthorization: false);
        var client = app.GetTestClient();

        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.SendAsync(Request("/api/auth/policy"))).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.SendAsync(Request("/api/auth/policy", User("mario")))).StatusCode);

        Assert.Equal(HttpStatusCode.OK,
            (await client.SendAsync(Request("/api/auth/policy",
                User("mario"),
                Permission("read")))).StatusCode);
    }

    [Fact]
    public async Task Allow_anonymous_works_without_authorization_middleware()
    {
        await using WebApplication app = await StartAppAsync(useAuthorization: false);
        var client = app.GetTestClient();

        var response = await client.GetAsync("/api/auth/public");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public void Mapping_requires_authorization_services_for_authorized_endpoints()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddDynamicHttp(options =>
            options.ScanAssemblies(typeof(AuthorizationService).Assembly));

        using WebApplication app = builder.Build();

        var exception = Assert.Throws<DynamicHttpConfigurationException>(
            () => app.MapDynamicHttp());

        Assert.Contains("AddAuthorization", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Mapping_requires_authentication_services_for_authorized_endpoints()
    {
        // AddAuthorization() alone is not enough: PolicyEvaluator.AuthenticateAsync calls
        // HttpContext.AuthenticateAsync, which needs AddAuthentication().
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthorization();
        builder.Services.AddDynamicHttp(options =>
            options.ScanAssemblies(typeof(AuthorizationService).Assembly));

        using WebApplication app = builder.Build();

        var exception = Assert.Throws<DynamicHttpConfigurationException>(
            () => app.MapDynamicHttp());

        Assert.Contains("AddAuthentication", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Mapping_rejects_space_separated_authentication_schemes()
    {
        // AuthorizationPolicy.CombineAsync splits AuthenticationSchemes on commas only, so
        // "Test Rejecting" is one invalid scheme at runtime; startup validation must reject it.
        Assembly assembly = EmitProbeServiceAssembly(
            schemes: $"{TestAuthHandler.SchemeName} {RejectingAuthHandler.SchemeName}");

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services
            .AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { })
            .AddScheme<AuthenticationSchemeOptions, RejectingAuthHandler>(RejectingAuthHandler.SchemeName, _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddDynamicHttp(options => options.ScanAssemblies(assembly));

        using WebApplication app = builder.Build();

        var exception = Assert.Throws<DynamicHttpConfigurationException>(
            () => app.MapDynamicHttp());

        Assert.Contains(
            $"{TestAuthHandler.SchemeName} {RejectingAuthHandler.SchemeName}",
            exception.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Mapping_requires_registered_authentication_schemes_for_authorized_endpoints()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication();
        builder.Services.AddAuthorization();
        builder.Services.AddDynamicHttp(options =>
            options.ScanAssemblies(typeof(AuthorizationService).Assembly));

        using WebApplication app = builder.Build();

        var exception = Assert.Throws<DynamicHttpConfigurationException>(
            () => app.MapDynamicHttp());

        Assert.Contains(TestAuthHandler.SchemeName, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Mapping_requires_a_default_authentication_scheme_for_authorized_endpoints()
    {
        // AddAuthentication() without a default scheme registers IAuthenticationService, so the
        // old check passed and the first authorized request failed with a 500.
        Assembly assembly = EmitProbeServiceAssembly(authorize: true);

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication();
        builder.Services.AddAuthorization();
        builder.Services.AddDynamicHttp(options => options.ScanAssemblies(assembly));

        using WebApplication app = builder.Build();

        var exception = Assert.Throws<DynamicHttpConfigurationException>(
            () => app.MapDynamicHttp());

        Assert.Contains("default authentication scheme", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Mapping_requires_authentication_services_for_a_fallback_policy()
    {
        // The delegate enforces the fallback policy, so a fallback-only application needs
        // AddAuthentication() even though it has no explicit authorization metadata.
        Assembly assembly = EmitProbeServiceAssembly();

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthorization(options =>
            options.FallbackPolicy = new AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser()
                .Build());
        builder.Services.AddDynamicHttp(options => options.ScanAssemblies(assembly));

        using WebApplication app = builder.Build();

        var exception = Assert.Throws<DynamicHttpConfigurationException>(
            () => app.MapDynamicHttp());

        Assert.Contains("AddAuthentication", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Mapping_succeeds_without_a_default_scheme_when_every_endpoint_names_a_scheme()
    {
        // Explicit AuthenticationSchemes make a default scheme unnecessary; the default-scheme
        // check must not reject this valid configuration.
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddDynamicHttp(options =>
            options.ScanAssemblies(typeof(AuthorizationService).Assembly));
        builder.Services
            .AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { })
            .AddScheme<AuthenticationSchemeOptions, RejectingAuthHandler>(RejectingAuthHandler.SchemeName, _ => { });
        builder.Services.AddAuthorizationBuilder()
            .AddPolicy("read", policy => policy.RequireClaim("perm", "read"));

        await using WebApplication app = builder.Build();
        app.UseDynamicHttpExceptionHandling();
        app.MapDynamicHttp();
        await app.StartAsync();

        HttpResponseMessage response = await app.GetTestClient()
            .SendAsync(Request("/api/auth/scheme", User("mario")));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public void Mapping_rejects_unregistered_scheme_in_default_policy()
    {
        // A bare [DynamicAuthorize] inherits the default policy; a scheme it names must be
        // validated at startup instead of returning 500 on the first protected request.
        Assembly assembly = EmitProbeServiceAssembly(authorize: true);

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services
            .AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
        builder.Services.AddAuthorization(options =>
        {
            options.DefaultPolicy = new AuthorizationPolicyBuilder("Missing")
                .RequireAuthenticatedUser()
                .Build();
        });
        builder.Services.AddDynamicHttp(options => options.ScanAssemblies(assembly));

        using WebApplication app = builder.Build();

        var exception = Assert.Throws<DynamicHttpConfigurationException>(
            () => app.MapDynamicHttp());

        Assert.Contains("Missing", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Mapping_succeeds_when_default_policy_names_its_authentication_scheme()
    {
        // The default policy supplies the scheme for a bare [DynamicAuthorize], so no explicit
        // default scheme is required.
        Assembly assembly = EmitProbeServiceAssembly(authorize: true);

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services
            .AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { })
            .AddScheme<AuthenticationSchemeOptions, RejectingAuthHandler>(RejectingAuthHandler.SchemeName, _ => { });
        builder.Services.AddAuthorization(options =>
        {
            options.DefaultPolicy = new AuthorizationPolicyBuilder(TestAuthHandler.SchemeName)
                .RequireAuthenticatedUser()
                .Build();
        });
        builder.Services.AddDynamicHttp(options => options.ScanAssemblies(assembly));

        await using WebApplication app = builder.Build();
        app.UseDynamicHttpExceptionHandling();
        app.MapDynamicHttp();
        await app.StartAsync();

        HttpResponseMessage response = await app.GetTestClient()
            .SendAsync(Request("/api/anonymous-probe", User("mario")));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public void Mapping_requires_a_default_scheme_when_named_policy_does_not_name_one()
    {
        // A named policy suppresses the default policy. Default-policy schemes must not make a
        // named-policy endpoint look as if it has a scheme when it does not.
        Assembly assembly = EmitProbeServiceAssembly(policy: "read");

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services
            .AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { })
            .AddScheme<AuthenticationSchemeOptions, RejectingAuthHandler>(RejectingAuthHandler.SchemeName, _ => { });
        builder.Services.AddAuthorization(options =>
        {
            options.DefaultPolicy = new AuthorizationPolicyBuilder(TestAuthHandler.SchemeName)
                .RequireAuthenticatedUser()
                .Build();
            options.AddPolicy("read", policy => policy.RequireClaim("perm", "read"));
        });
        builder.Services.AddDynamicHttp(options => options.ScanAssemblies(assembly));

        using WebApplication app = builder.Build();

        var exception = Assert.Throws<DynamicHttpConfigurationException>(
            () => app.MapDynamicHttp());

        Assert.Contains("default authentication scheme", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Mapping_succeeds_when_named_policy_names_its_authentication_scheme()
    {
        // A named policy that carries AuthenticationSchemes does not need a default scheme, and
        // the endpoint must challenge with that policy's scheme instead of failing with 500.
        Assembly assembly = EmitProbeServiceAssembly(policy: "read");

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services
            .AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { })
            .AddScheme<AuthenticationSchemeOptions, RejectingAuthHandler>(RejectingAuthHandler.SchemeName, _ => { });
        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy("read", policy => policy
                .AddAuthenticationSchemes(TestAuthHandler.SchemeName)
                .RequireClaim("perm", "read"));
        });
        builder.Services.AddDynamicHttp(options => options.ScanAssemblies(assembly));

        await using WebApplication app = builder.Build();
        app.UseDynamicHttpExceptionHandling();
        app.MapDynamicHttp();
        await app.StartAsync();
        var client = app.GetTestClient();

        HttpResponseMessage unauthorized = await client.SendAsync(
            Request("/api/anonymous-probe"));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        HttpResponseMessage forbidden = await client.SendAsync(
            Request("/api/anonymous-probe", User("mario")));
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        HttpResponseMessage allowed = await client.SendAsync(
            Request("/api/anonymous-probe", User("mario"), Permission("read")));
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
    }

    [Fact]
    public async Task Require_authorization_by_default_does_not_require_services_when_every_endpoint_is_anonymous()
    {
        // The option only adds a bare RequireAuthorization() to non-anonymous endpoints without
        // metadata, so an all-anonymous application still needs no authorization services.
        Assembly assembly = EmitProbeServiceAssembly(allowAnonymous: true);

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddDynamicHttp(options =>
        {
            options.ScanAssemblies(assembly);
            options.RequireAuthorizationByDefault = true;
        });

        await using WebApplication app = builder.Build();
        app.UseDynamicHttpExceptionHandling();
        app.MapDynamicHttp();
        await app.StartAsync();

        HttpResponseMessage response = await app.GetTestClient()
            .GetAsync("/api/anonymous-probe");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Endpoint_without_authorization_metadata_does_not_require_authorization_services()
    {
        // Regression: the delegate used to resolve IAuthorizationPolicyProvider for every
        // request, so an anonymous-only application returned 500 on every endpoint.
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().BuildServiceProvider()
        };
        context.SetEndpoint(new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(),
            "anonymous"));

        Assert.True(await DynamicHttpEndpointRouteBuilderExtensions.AuthorizeAsync(context));
    }

    [Fact]
    public async Task Anonymous_only_application_without_authorization_services_serves_requests()
    {
        // Regression: MapDynamicHttp only requires authorization services when an endpoint
        // needs them, but the delegate used to resolve IAuthorizationPolicyProvider for every
        // request. An application whose services are all anonymous therefore returned 500 on
        // every endpoint. An emitted assembly keeps this test independent from the shared test
        // assembly, which intentionally contains authorized services.
        Assembly assembly = EmitProbeServiceAssembly();

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddDynamicHttp(options => options.ScanAssemblies(assembly));

        await using WebApplication app = builder.Build();
        app.UseDynamicHttpExceptionHandling();
        app.MapDynamicHttp();
        await app.StartAsync();

        HttpResponseMessage response = await app.GetTestClient()
            .GetAsync("/api/anonymous-probe");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("\"anonymous\"", await response.Content.ReadAsStringAsync());
    }

    private static Assembly EmitProbeServiceAssembly(
        bool authorize = false,
        bool allowAnonymous = false,
        string? policy = null,
        string? schemes = null)
    {
        const string route = "/api/anonymous-probe";
        string assemblyName = "DynamicHttp.AnonymousProbe." + Guid.NewGuid().ToString("N");
        AssemblyBuilder assembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName(assemblyName), AssemblyBuilderAccess.Run);
        ModuleBuilder module = assembly.DefineDynamicModule(assemblyName);

        TypeBuilder service = module.DefineType(
            "AnonymousProbeService",
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class);

        service.SetCustomAttribute(new CustomAttributeBuilder(
            typeof(HttpServiceAttribute).GetConstructor([typeof(string)])!,
            [route]));

        if (authorize || policy is not null || schemes is not null)
        {
            ConstructorInfo constructor = typeof(DynamicAuthorizeAttribute)
                .GetConstructor(Type.EmptyTypes)!;
            var properties = new List<PropertyInfo>();
            var values = new List<object>();

            if (policy is not null)
            {
                properties.Add(typeof(DynamicAuthorizeAttribute)
                    .GetProperty(nameof(DynamicAuthorizeAttribute.Policy))!);
                values.Add(policy);
            }

            if (schemes is not null)
            {
                properties.Add(typeof(DynamicAuthorizeAttribute)
                    .GetProperty(nameof(DynamicAuthorizeAttribute.AuthenticationSchemes))!);
                values.Add(schemes);
            }

            service.SetCustomAttribute(properties.Count == 0
                ? new CustomAttributeBuilder(constructor, [])
                : new CustomAttributeBuilder(constructor, [], [.. properties], [.. values]));
        }

        if (allowAnonymous)
        {
            service.SetCustomAttribute(new CustomAttributeBuilder(
                typeof(DynamicAllowAnonymousAttribute).GetConstructor(Type.EmptyTypes)!,
                []));
        }

        MethodBuilder method = service.DefineMethod(
            "Get",
            MethodAttributes.Public | MethodAttributes.HideBySig,
            typeof(string),
            Type.EmptyTypes);

        method.SetCustomAttribute(new CustomAttributeBuilder(
            typeof(HttpGetAttribute).GetConstructor([typeof(string)])!,
            [string.Empty]));

        ILGenerator il = method.GetILGenerator();
        il.Emit(OpCodes.Ldstr, "anonymous");
        il.Emit(OpCodes.Ret);

        service.DefineDefaultConstructor(MethodAttributes.Public);
        service.CreateType();

        return assembly;
    }

    [Fact]
    public async Task Effective_policy_is_resolved_once_per_endpoint()
    {
        CountingPolicyProvider.Calls = 0;

        // Call the mapped delegate's authorization directly so the framework
        // AuthorizationMiddleware (which WebApplication adds automatically when authorization
        // services are registered) does not contribute its own policy resolution.
        var services = new ServiceCollection();
        var authorizationOptions = new AuthorizationOptions();
        authorizationOptions.AddPolicy("read", policy => policy.RequireClaim("perm", "read"));
        services.AddSingleton<IAuthorizationPolicyProvider>(_ =>
            new CountingPolicyProvider(Options.Create(authorizationOptions)));
        services.AddSingleton<IPolicyEvaluator, SucceedingPolicyEvaluator>();
        using ServiceProvider provider = services.BuildServiceProvider();

        var endpoint = new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(new AuthorizeAttribute("read")),
            "policy-cache");

        for (int i = 0; i < 2; i++)
        {
            var context = new DefaultHttpContext { RequestServices = provider };
            context.SetEndpoint(endpoint);

            Assert.True(await DynamicHttpEndpointRouteBuilderExtensions.AuthorizeAsync(context));
        }

        Assert.Equal(1, CountingPolicyProvider.Calls);
    }

    [Fact]
    public async Task Policy_cache_is_evicted_when_resolution_fails()
    {
        // A transient provider failure must not poison the endpoint for the process lifetime.
        var services = new ServiceCollection();
        var authorizationOptions = new AuthorizationOptions();
        authorizationOptions.AddPolicy("read", policy => policy.RequireClaim("perm", "read"));
        var policyProvider = new TransientFaultPolicyProvider(Options.Create(authorizationOptions));
        services.AddSingleton<IAuthorizationPolicyProvider>(policyProvider);
        services.AddSingleton<IPolicyEvaluator, SucceedingPolicyEvaluator>();
        using ServiceProvider provider = services.BuildServiceProvider();

        var endpoint = new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(new AuthorizeAttribute("read")),
            "policy-cache-failure");

        var failingContext = new DefaultHttpContext { RequestServices = provider };
        failingContext.SetEndpoint(endpoint);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DynamicHttpEndpointRouteBuilderExtensions.AuthorizeAsync(failingContext));

        var retryContext = new DefaultHttpContext { RequestServices = provider };
        retryContext.SetEndpoint(endpoint);

        Assert.True(await DynamicHttpEndpointRouteBuilderExtensions.AuthorizeAsync(retryContext));
        Assert.Equal(2, policyProvider.Calls);
    }

    private static HttpRequestMessage Request(string path, params (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);

        foreach (var (name, value) in headers)
        {
            request.Headers.Add(name, value);
        }

        return request;
    }

    private static (string Name, string Value) User(string name) => ("X-Test-User", name);

    private static (string Name, string Value) Role(string role) => ("X-Test-Role", role);

    private static (string Name, string Value) Permission(string permission) => ("X-Test-Permission", permission);

    private static async Task<WebApplication> StartAppAsync(
        Action<DynamicHttpOptions>? configureOptions = null,
        string defaultScheme = RejectingAuthHandler.SchemeName,
        bool useAuthorization = true)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddDynamicHttp(options =>
        {
            options.ScanAssemblies(typeof(AuthorizationService).Assembly);
            configureOptions?.Invoke(options);
        });
        builder.Services
            .AddAuthentication(defaultScheme)
            .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { })
            .AddScheme<AuthenticationSchemeOptions, RejectingAuthHandler>(RejectingAuthHandler.SchemeName, _ => { });
        builder.Services.AddAuthorizationBuilder()
            .AddPolicy("read", policy => policy.RequireClaim("perm", "read"));

        WebApplication app = builder.Build();
        app.UseDynamicHttpExceptionHandling();
        app.UseAuthentication();

        if (useAuthorization)
        {
            app.UseAuthorization();
        }

        app.MapDynamicHttp();

        await app.StartAsync();
        return app;
    }

    private sealed class CountingPolicyProvider(IOptions<AuthorizationOptions> options)
        : DefaultAuthorizationPolicyProvider(options)
    {
        public static int Calls { get; set; }

        // DefaultAuthorizationPolicyProvider reports caching support only for its exact type, so
        // the subclass must opt in explicitly.
        public override bool AllowsCachingPolicies => true;

        public override Task<AuthorizationPolicy?> GetPolicyAsync(string policyName)
        {
            Calls++;
            return base.GetPolicyAsync(policyName);
        }
    }

    private sealed class TransientFaultPolicyProvider(IOptions<AuthorizationOptions> options)
        : DefaultAuthorizationPolicyProvider(options)
    {
        public int Calls { get; private set; }

        public override bool AllowsCachingPolicies => true;

        public override Task<AuthorizationPolicy?> GetPolicyAsync(string policyName)
        {
            Calls++;

            if (Calls == 1)
            {
                throw new InvalidOperationException("transient policy failure");
            }

            return base.GetPolicyAsync(policyName);
        }
    }

    private sealed class SucceedingPolicyEvaluator : IPolicyEvaluator
    {
        public Task<AuthenticateResult> AuthenticateAsync(
            AuthorizationPolicy policy, HttpContext context) =>
            Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity("test")), "test")));

        public Task<PolicyAuthorizationResult> AuthorizeAsync(
            AuthorizationPolicy policy,
            AuthenticateResult authenticationResult,
            HttpContext context,
            object? resource) =>
            Task.FromResult(PolicyAuthorizationResult.Success());
    }
}

[HttpService("/api/auth")]
[DynamicAuthorize(Policy = "read", AuthenticationSchemes = TestAuthHandler.SchemeName)]
public sealed class AuthorizationService
{
    [HttpGet("/inherited")]
    public string Inherited() => "inherited";

    [HttpGet("/public")]
    [DynamicAllowAnonymous]
    public string Public() => "public";

    [HttpGet("/policy-role")]
    [DynamicAuthorize(Policy = "read", Roles = "Admin")]
    public string PolicyRole() => "policy-role";
}

[HttpService("/api/auth")]
[DynamicAuthorize(AuthenticationSchemes = TestAuthHandler.SchemeName)]
public sealed class AuthorizationRulesService
{
    [HttpGet("/policy")]
    [DynamicAuthorize(Policy = "read")]
    public string Policy() => "policy";

    [HttpGet("/role")]
    [DynamicAuthorize(Roles = "Admin")]
    public string Role() => "role";

    [HttpGet("/scheme")]
    [DynamicAuthorize(AuthenticationSchemes = TestAuthHandler.SchemeName)]
    public string Scheme() => "scheme";

    [HttpGet("/multiple")]
    [DynamicAuthorize(Policy = "read")]
    [DynamicAuthorize(Roles = "Admin")]
    public string Multiple() => "multiple";
}

public sealed class TestAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Test";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string user = Request.Headers["X-Test-User"].ToString();

        if (string.IsNullOrEmpty(user))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        List<Claim> claims = [new(ClaimTypes.Name, user)];
        string role = Request.Headers["X-Test-Role"].ToString();

        if (!string.IsNullOrEmpty(role))
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        string permission = Request.Headers["X-Test-Permission"].ToString();

        if (!string.IsNullOrEmpty(permission))
        {
            claims.Add(new Claim("perm", permission));
        }

        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName));

        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName)));
    }
}

public sealed class RejectingAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Rejecting";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
        Task.FromResult(AuthenticateResult.NoResult());
}

[HttpService("/api/framework-auth")]
[Authorize(Policy = "read", AuthenticationSchemes = TestAuthHandler.SchemeName)]
public sealed class FrameworkAuthorizationService
{
    [HttpGet("/protected")]
    public string Protected() => "protected";

    [HttpGet("/public")]
    [AllowAnonymous]
    public string Public() => "public";
}

[HttpService("/api/framework-anon-class")]
[AllowAnonymous]
public sealed class FrameworkAnonymousClassService
{
    [HttpGet]
    public string Get() => "anon-class";
}

[DynamicAuthorize(Policy = "read", AuthenticationSchemes = TestAuthHandler.SchemeName)]
public interface IInterfaceAuthorizedService
{
    string Get();
}

[HttpService("/api/interface-auth")]
public sealed class InterfaceAuthorizedService : IInterfaceAuthorizedService
{
    [HttpGet("/protected")]
    public string Get() => "protected";
}

public interface IInterfaceMethodAuthorizedService
{
    [DynamicAuthorize(Roles = "Admin",
        AuthenticationSchemes = TestAuthHandler.SchemeName)]
    string Get();
}

[HttpService("/api/interface-method-auth")]
public sealed class InterfaceMethodAuthorizedService : IInterfaceMethodAuthorizedService
{
    [HttpGet("/protected")]
    public string Get() => "protected";
}

public interface IInterfaceMethodAuthorize
{
    [DynamicAuthorize(Policy = "p")]
    string Get();
}

public sealed class InterfaceMethodAuthorizeAndClassAnonymous : IInterfaceMethodAuthorize
{
    [DynamicAllowAnonymous]
    public string Get() => "x";
}

[DynamicAuthorize(Policy = "p")]
public interface IInterfaceTypeAuthorize
{
    string Get();
}

[DynamicAllowAnonymous]
public sealed class InterfaceTypeAuthorizeAndClassAnonymous : IInterfaceTypeAuthorize
{
    public string Get() => "x";
}
