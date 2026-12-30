using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using DynamicHttp.Tests.ReviewFixtures;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace DynamicHttp.Tests;

public sealed class ReviewRegressionTests
{
    private static int _evaluations;

    private static async Task<WebApplication> StartAsync(bool middleware = false)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddDynamicHttp(o => o.ScanAssemblies(typeof(ReviewService).Assembly));
        // The default scheme is deliberately not a cookie.
        builder.Services.AddAuthentication(ReviewService.HeaderScheme)
            .AddCookie(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddScheme<AuthenticationSchemeOptions, AlwaysAuthenticated>(ReviewService.HeaderScheme, null);
        builder.Services.AddAuthorization(o => o.AddPolicy("counted", p => p.RequireAssertion(_ =>
        {
            Interlocked.Increment(ref _evaluations);
            return true;
        })));
        builder.Services.AddAntiforgery();
        builder.Services.AddEndpointsApiExplorer();

        WebApplication app = builder.Build();
        if (middleware)
        {
            app.UseDynamicHttpExceptionHandling();
        }

        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapDynamicHttp();
        await app.StartAsync();
        return app;
    }

    private static StringContent Json(string contentType = "application/json")
    {
        var content = new StringContent("{\"name\":\"\"}", Encoding.UTF8);
        content.Headers.Remove("Content-Type");
        content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        return content;
    }

    [Fact]
    public async Task Policy_is_evaluated_once_with_authorization_middleware()
    {
        await using WebApplication app = await StartAsync();
        _evaluations = 0;

        HttpResponseMessage response = await app.GetTestClient().GetAsync("/review/secure");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, _evaluations);
    }

    [Fact]
    public async Task Endpoint_using_a_cookie_scheme_requires_antiforgery()
    {
        await using WebApplication app = await StartAsync();

        HttpResponseMessage response = await app.GetTestClient().PostAsync("/review/cookie", null);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("antiforgery", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Validation_failure_is_a_400_with_errors(bool middleware)
    {
        await using WebApplication app = await StartAsync(middleware);

        HttpResponseMessage response = await app.GetTestClient().PostAsync("/review/body", Json());

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("\"errors\":{\"Name\"", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("xyz", false)]
    [InlineData("utf-7", false)]
    [InlineData("utf-7", true)]
    [InlineData("\"utf-7\"", true)]
    public async Task Unsupported_charset_is_a_400(string charset, bool middleware)
    {
        await using WebApplication app = await StartAsync(middleware);

        HttpResponseMessage response = await app.GetTestClient()
            .PostAsync("/review/body", Json($"application/json; charset={charset}"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("charset", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Validation_error_entries_are_bounded()
    {
        await using WebApplication app = await StartAsync();
        HttpClient client = app.GetTestClient();

        HttpResponseMessage response = await client.GetAsync("/review/long-error?value=bad");
        string body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True(body.Length < 4096, $"Response body was {body.Length} characters.");
        using JsonDocument document = JsonDocument.Parse(body);
        JsonElement errors = document.RootElement.GetProperty("errors");
        JsonElement messages = Assert.Single(errors.EnumerateObject()).Value;
        string message = Assert.Single(messages.EnumerateArray()).GetString()!;
        Assert.EndsWith("…", message, StringComparison.Ordinal);
        Assert.True(message.Length <= 1025, $"Error message was {message.Length} characters.");
    }

    [Theory]
    [InlineData("2026-01-01T10:00:00%2B02:00", "\"2026-01-01T08:00:00Z\"")]
    [InlineData("2026-01-01T08:00:00Z", "\"2026-01-01T08:00:00Z\"")]
    [InlineData("2026-01-01T08:00:00", "\"2026-01-01T08:00:00\"")]
    public async Task DateTime_does_not_depend_on_the_server_time_zone(string value, string expected)
    {
        await using WebApplication app = await StartAsync();

        string body = await app.GetTestClient().GetStringAsync($"/review/date?value={value}");

        Assert.Equal(expected, body);
    }

    [Fact]
    public async Task DateOnly_and_custom_IParsable_are_bound()
    {
        await using WebApplication app = await StartAsync();
        HttpClient client = app.GetTestClient();

        Assert.Equal("\"2026-12-26|7\"", await client.GetStringAsync("/review/parse?day=2026-12-26&code=7"));
        HttpResponseMessage invalid = await client.GetAsync("/review/parse?day=2026-12-26&code=x");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact]
    public async Task Parameters_and_body_are_visible_to_ApiExplorer()
    {
        await using WebApplication app = await StartAsync();

        ApiDescription api = Assert.Single(app.Services
            .GetRequiredService<IApiDescriptionGroupCollectionProvider>()
            .ApiDescriptionGroups.Items.SelectMany(g => g.Items),
            a => a.RelativePath == "review/item/{id}");

        Assert.Equal("id:Path,q:Query,dto:Body",
            string.Join(",", api.ParameterDescriptions.Select(p => $"{p.Name}:{p.Source.Id}")));
        Assert.Equal("application/json", Assert.Single(api.SupportedRequestFormats).MediaType);
    }

    [Fact]
    public async Task IParsable_null_result_is_rejected_for_non_nullable_parameter()
    {
        await using WebApplication app = await StartAsync();
        HttpClient client = app.GetTestClient();

        HttpResponseMessage invalid = await client.GetAsync("/review/parse-null?code=x");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        HttpResponseMessage nullable = await client.GetAsync("/review/parse-null-optional?code=x");
        Assert.Equal(HttpStatusCode.OK, nullable.StatusCode);
        Assert.Equal("\"null\"", await nullable.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ApiExplorer_IsRequired_matches_binding()
    {
        await using WebApplication app = await StartAsync();
        ApiDescription[] apis = app.Services
            .GetRequiredService<IApiDescriptionGroupCollectionProvider>()
            .ApiDescriptionGroups.Items.SelectMany(g => g.Items)
            .ToArray();

        ApiDescription nullableBody = Assert.Single(apis, a => a.RelativePath == "review/nullable-body");
        ApiParameterDescription body = Assert.Single(nullableBody.ParameterDescriptions,
            p => p.Source == BindingSource.Body);
        Assert.True(body.IsRequired);

        ApiDescription collection = Assert.Single(apis, a => a.RelativePath == "review/collection");
        ApiParameterDescription ids = Assert.Single(collection.ParameterDescriptions, p => p.Name == "ids");
        Assert.False(ids.IsRequired);

        ApiDescription page = Assert.Single(apis, a => a.RelativePath == "review/page/{page=10}");
        ApiParameterDescription pageParameter = Assert.Single(page.ParameterDescriptions,
            p => p.Name == "page");
        Assert.False(pageParameter.IsRequired);

        HttpClient client = app.GetTestClient();
        Assert.Equal("\"\"", await client.GetStringAsync("/review/collection"));
        Assert.Equal("10", await client.GetStringAsync("/review/page"));
        Assert.Equal("5", await client.GetStringAsync("/review/page/5"));
    }

    private sealed class AlwaysAuthenticated(IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(
                new ClaimsPrincipal(new ClaimsIdentity(Scheme.Name)), Scheme.Name)));
    }
}
