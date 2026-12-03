using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DynamicHttp.Tests;

internal sealed record LogRecord(LogLevel Level, string Message, Exception? Exception = null);

public sealed class LoggingTests
{
    [Fact]
    public async Task Controlled_http_exceptions_are_not_logged_as_errors()
    {
        var provider = new CapturingLoggerProvider();
        await using WebApplication app = await StartAppAsync(provider);
        var client = app.GetTestClient();

        // Missing required query parameter -> controlled BadRequestHttpException (400).
        var response = await client.GetAsync("/api/values/query");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        // The exception handler is the only component that should log a controlled error, and it
        // does so at Information. The endpoint must not double-log it at Error level.
        Assert.DoesNotContain(provider.Records, r => r.Level == LogLevel.Error);

        Assert.Contains(provider.Records,
            r => r.Level == LogLevel.Information && r.Message.Contains("400", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Unexpected_exceptions_are_still_logged_as_errors()
    {
        var provider = new CapturingLoggerProvider();
        await using WebApplication app = await StartAppAsync(provider);
        var client = app.GetTestClient();

        var response = await client.GetAsync("/api/explode");

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);

        var error = Assert.Single(provider.Records, r => r.Level == LogLevel.Error);
        Assert.Contains(nameof(ExplodingService), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unexpected_exceptions_log_the_type_but_not_the_exception_at_error()
    {
        var provider = new CapturingLoggerProvider();
        await using WebApplication app = await StartAppAsync(provider);
        var client = app.GetTestClient();

        var response = await client.GetAsync("/api/explode");

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);

        // The exception object (and therefore its message, which may contain secrets) is only
        // attached at Debug. The Error record carries a stable message with the exception type.
        var error = Assert.Single(provider.Records, r => r.Level == LogLevel.Error);
        Assert.Null(error.Exception);
        Assert.Contains(nameof(InvalidOperationException), error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("boom", error.Message, StringComparison.Ordinal);

        Assert.Contains(provider.Records,
            r => r.Level == LogLevel.Debug && r.Exception is not null);
    }

    [Fact]
    public async Task Rejected_request_values_are_not_logged()
    {
        var provider = new CapturingLoggerProvider();
        await using WebApplication app = await StartAppAsync(provider);
        var client = app.GetTestClient();

        // A value that fails conversion must not be echoed into logs (secret/PII leak and
        // CRLF/ANSI log injection vector).
        var response = await client.GetAsync("/api/values/query?page=logging-secret-value");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain(provider.Records,
            r => r.Message.Contains("DynamicHttp", StringComparison.Ordinal) &&
                r.Message.Contains("logging-secret-value", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Request_path_values_are_not_logged_when_a_route_template_exists()
    {
        var provider = new CapturingLoggerProvider();
        await using WebApplication app = await StartAppAsync(provider);
        var client = app.GetTestClient();

        var response = await client.GetAsync("/api/values/notfound/supersecret-token");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.DoesNotContain(provider.Records,
            record => record.Message.Contains("DynamicHttp", StringComparison.Ordinal) &&
                record.Message.Contains("supersecret-token", StringComparison.Ordinal));
        Assert.Contains(provider.Records,
            record => record.Message.Contains("DynamicHttp request failed", StringComparison.Ordinal) &&
                record.Message.Contains("/api/values/notfound/{token}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Client_disconnect_is_not_logged_as_an_error()
    {
        var provider = new CapturingLoggerProvider();
        await using WebApplication app = await StartAppAsync(provider);
        var client = app.GetTestClient();

        try
        {
            await client.GetAsync("/api/values/abort");
        }
        catch (Exception)
        {
            // Aborting the request can surface as a connection error on the client; the point of
            // this test is the server-side logging behavior.
        }

        Assert.DoesNotContain(provider.Records, r => r.Level == LogLevel.Error);
    }

    [Fact]
    public async Task Io_failure_after_client_disconnect_is_not_logged_as_an_error()
    {
        var provider = new CapturingLoggerProvider();
        await using WebApplication app = await StartAppAsync(provider);
        var client = app.GetTestClient();

        try
        {
            await client.GetAsync("/api/values/io-abort");
        }
        catch (Exception)
        {
            // The abort can surface as a connection error on the client.
        }

        // The exception handler must apply the same client-disconnect predicate as the endpoint
        // delegate, otherwise the IOException is logged as an unexpected error.
        Assert.DoesNotContain(provider.Records, r => r.Level == LogLevel.Error);
    }

    private static async Task<WebApplication> StartAppAsync(CapturingLoggerProvider provider)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.AddProvider(provider);
        builder.Logging.SetMinimumLevel(LogLevel.Debug);
        builder.Services.AddAuthorization();
        builder.Services.AddTestAuthentication();
        builder.Services.AddDynamicHttp(options =>
            options.ScanAssemblies(typeof(ValuesService).Assembly));

        WebApplication app = builder.Build();
        app.UseDynamicHttpExceptionHandling();
        app.MapDynamicHttp();

        await app.StartAsync();
        return app;
    }
}

[HttpService("/api/explode")]
public sealed class ExplodingService
{
    [HttpGet]
    public string Explode() => throw new InvalidOperationException("boom");
}

internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    private readonly List<LogRecord> _records = [];

    public IReadOnlyList<LogRecord> Records
    {
        get { lock (_records) { return _records.ToArray(); } }
    }

    public ILogger CreateLogger(string categoryName) => new Logger(this);

    public void Dispose() { }

    private sealed class Logger(CapturingLoggerProvider provider) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (provider._records)
            {
                provider._records.Add(new LogRecord(logLevel, formatter(state, exception), exception));
            }
        }
    }
}
