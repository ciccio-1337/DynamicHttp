using System.Net;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DynamicHttp.Tests;

public sealed class AntiforgeryCookieTests
{
    [Fact]
    public async Task Implicit_sole_cookie_scheme_enables_antiforgery_for_unsafe_methods()
    {
        // .NET 10/11 auto-selects a sole registered scheme as the default even though
        // AuthenticationOptions has no explicit default. That effective default must be detected.
        Assembly assembly = EmitCookieProbeAssembly();

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAntiforgery();
        builder.Services
            .AddAuthentication()
            .AddCookie();
        builder.Services.AddDynamicHttp(options => options.ScanAssemblies(assembly));

        await using WebApplication app = builder.Build();
        app.UseDynamicHttpExceptionHandling();
        app.MapDynamicHttp();
        await app.StartAsync();
        var client = app.GetTestClient();

        Assert.True(DynamicHttpEndpointRouteBuilderExtensions
            .UsesCookieAuthenticationByDefault(app.Services));

        Assert.Equal(HttpStatusCode.OK,
            (await client.GetAsync("/api/cookie-probe/plain")).StatusCode);

        // RequireAntiforgeryByDefault was not set; the cookie default must still require a token
        // on unsafe methods.
        HttpResponseMessage response = await client.PostAsync("/api/cookie-probe/create",
            new StringContent("""{"name":"mario"}""", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Implicit_sole_cookie_scheme_honors_explicit_antiforgery_opt_out()
    {
        Assembly assembly = EmitCookieProbeAssembly();

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAntiforgery();
        builder.Services
            .AddAuthentication()
            .AddCookie();
        builder.Services.AddDynamicHttp(options =>
        {
            options.ScanAssemblies(assembly);
            options.RequireAntiforgeryByDefault = false;
        });

        await using WebApplication app = builder.Build();
        app.UseDynamicHttpExceptionHandling();
        app.MapDynamicHttp();
        await app.StartAsync();
        var client = app.GetTestClient();

        HttpResponseMessage response = await client.PostAsync("/api/cookie-probe/create",
            new StringContent("""{"name":"mario"}""", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public void Explicit_authenticate_scheme_overrides_default_cookie_scheme()
    {
        var services = new ServiceCollection();
        services.AddAuthentication(options =>
            {
                options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                options.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                options.DefaultChallengeScheme = TestAuthHandler.SchemeName;
                options.DefaultForbidScheme = TestAuthHandler.SchemeName;
            })
            .AddCookie()
            .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(
                TestAuthHandler.SchemeName, _ => { });
        using ServiceProvider provider = services.BuildServiceProvider();

        Assert.False(DynamicHttpEndpointRouteBuilderExtensions
            .UsesCookieAuthenticationByDefault(provider));
    }

    [Fact]
    public void Explicit_cookie_authenticate_scheme_overrides_non_cookie_default_scheme()
    {
        var services = new ServiceCollection();
        services.AddAuthentication(options =>
            {
                options.DefaultScheme = TestAuthHandler.SchemeName;
                options.DefaultAuthenticateScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                options.DefaultForbidScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            })
            .AddCookie()
            .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(
                TestAuthHandler.SchemeName, _ => { });
        using ServiceProvider provider = services.BuildServiceProvider();

        Assert.True(DynamicHttpEndpointRouteBuilderExtensions
            .UsesCookieAuthenticationByDefault(provider));
    }

    private static Assembly EmitCookieProbeAssembly()
    {
        string assemblyName = "DynamicHttp.CookieProbe." + Guid.NewGuid().ToString("N");
        AssemblyBuilder assembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName(assemblyName), AssemblyBuilderAccess.Run);
        ModuleBuilder module = assembly.DefineDynamicModule(assemblyName);

        TypeBuilder service = module.DefineType(
            "CookieProbeService",
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class);

        service.SetCustomAttribute(new CustomAttributeBuilder(
            typeof(HttpServiceAttribute).GetConstructor([typeof(string)])!,
            ["/api/cookie-probe"]));

        AddEndpoint(service, "Plain", typeof(HttpGetAttribute), "/plain", "plain");
        AddEndpoint(service, "Create", typeof(HttpPostAttribute), "/create", "created");

        service.DefineDefaultConstructor(MethodAttributes.Public);
        service.CreateType();

        return assembly;
    }

    private static void AddEndpoint(TypeBuilder service,
        string name,
        Type httpAttributeType,
        string template,
        string result)
    {
        MethodBuilder method = service.DefineMethod(
            name,
            MethodAttributes.Public | MethodAttributes.HideBySig,
            typeof(string),
            Type.EmptyTypes);

        method.SetCustomAttribute(new CustomAttributeBuilder(
            httpAttributeType.GetConstructor([typeof(string)])!,
            [template]));

        ILGenerator il = method.GetILGenerator();
        il.Emit(OpCodes.Ldstr, result);
        il.Emit(OpCodes.Ret);
    }
}
