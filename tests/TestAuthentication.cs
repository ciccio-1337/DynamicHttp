using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;

namespace DynamicHttp.Tests;

internal static class TestAuthentication
{
    /// <summary>
    /// Registers the authentication scheme used by the shared test services. The test assembly
    /// contains authorized endpoints, so every application that scans the whole assembly needs
    /// authentication services and the referenced scheme; this mirrors a real application.
    /// </summary>
    public static IServiceCollection AddTestAuthentication(this IServiceCollection services)
    {
        services
            .AddAuthentication(TestAuthHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(
                TestAuthHandler.SchemeName, _ => { });

        return services;
    }
}
