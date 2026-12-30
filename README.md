# DynamicHttp

Production-oriented attribute-driven HTTP endpoints for ASP.NET Core Minimal APIs.

Targets `net10.0` and `net11.0`.

## Design

DynamicHttp performs discovery and expression/delegate compilation once during startup. The request path uses the already-built endpoint metadata and compiled invokers.

It integrates with ASP.NET Core instead of replacing it:

- endpoint routing
- dependency injection
- authentication/authorization
- ProblemDetails
- endpoint metadata
- logging

## Example

```csharp
builder.Services.AddDynamicHttp(options =>
{
    options.ScanAssemblies(typeof(UserService).Assembly);
    // Optional; defaults to ServiceLifetime.Scoped.
    options.DefaultServiceLifetime = ServiceLifetime.Scoped;
    // Optional; when true, endpoints without authorization metadata require an authenticated user.
    options.RequireAuthorizationByDefault = false;
    // Optional; when true, every non-safe method requires a valid antiforgery token.
    options.RequireAntiforgeryByDefault = false;
});
// Configure a default authentication scheme (for example JwtBearer) in a real app.
// AddAuthentication() without a scheme is not enough: authorized endpoints need a default.
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie();
builder.Services.AddAuthorization();
// Needed when an endpoint uses [DynamicAntiforgery] or RequireAntiforgeryByDefault is enabled.
builder.Services.AddAntiforgery();

var app = builder.Build();

// Must be registered before authentication/authorization and before MapDynamicHttp.
app.UseDynamicHttpExceptionHandling();
app.UseAuthentication();
app.UseAuthorization();
app.MapDynamicHttp();
app.Run();
```

```csharp
[HttpService("/api/users", Tags = ["Users"])]
[DynamicAuthorize(Policy = "users.read")]
public sealed class UserService
{
    [HttpGet("/{id}")]
    [ProducesResponseType(200, typeof(UserDto))]
    [ProducesResponseType(404)]
    public async Task<UserDto> Get(
        [FromRoute] int id,
        [FromServices] IUserRepository repository,
        CancellationToken cancellationToken)
    {
        return await repository.GetAsync(id, cancellationToken);
    }

    [HttpPost]
    [DynamicAuthorize(Roles = "Admin")]
    public Task<UserDto> Create(
        [FromBody] CreateUserRequest request,
        CancellationToken cancellationToken)
    {
        return Task.FromResult(new UserDto(1, request.Name));
    }

    [HttpGet("/public")]
    [DynamicAllowAnonymous]
    public string Public() => "hello";
}
```

## Binding

DynamicHttp uses the ASP.NET Core source attributes:

| Attribute | Source |
| --- | --- |
| `[FromRoute]` | Route values |
| `[FromQuery]` | Query string (default for simple types) |
| `[FromHeader]` | Request headers |
| `[FromBody]` | JSON body (default for complex types) |
| `[FromServices]` | Dependency injection |
| `CancellationToken` | `HttpContext.RequestAborted` |
| `HttpContext`, `HttpRequest`, `HttpResponse`, `ClaimsPrincipal` | Current request |

Rules enforced at startup:

- Only one binding attribute is allowed per parameter.
- Framework binding attributes that DynamicHttp does not support (`Microsoft.AspNetCore.Mvc.From*`, `AsParameters`, `FromKeyedServices`) are rejected: use the DynamicHttp attributes instead, so a parameter cannot silently bind from the wrong source.
- An endpoint can have at most one body parameter.
- A `[FromRoute]` parameter must exist in the route template.
- `ref`/`out`/`in`, pointer and `ref struct` (for example `Span<T>`) parameters are rejected, and endpoint methods cannot return by reference, pointer or `ref struct` values.
- Endpoint methods must be instance methods and cannot be generic; services cannot be open generic types and must expose a public instance constructor.
- `[FromQuery]` and `[FromHeader]` array/collection parameters (for example `int[]` and `List<int>`) receive every value (`?ids=1&ids=2`); scalar parameters use the first value when the source repeats. Route parameters are single-valued, so array/collection `[FromRoute]` parameters are rejected at startup; bind collections from query or headers instead. Only single-dimensional arrays of non-pointer elements are supported for query and header binding.
- Two endpoints that normalize to the same route template and can overlap (for example `/x/{id}` and `/x/{name}`, optional/default variants, or overlapping constraints) are rejected. Clearly disjoint constraints such as `{id:bool}` and `{id:int}` remain allowed, while overlapping families are reported as conflicts: `{id:double}`/`{id:float}`/`{id:decimal}` and `{id:alpha}` overlap `{id:guid}`, and integral constraints such as `{id:int}` also overlap `{id:guid}` because a 32-character all-digit value with leading zeros is valid for both. The check fails closed when disjointness cannot be proven, so `{id:int}`/`{id:datetime}` and unknown or custom constraints are reported as conflicts.

Parameters are required unless they are nullable (`string?`, `int?`, `Dto?`) or have a C# default value. C# defaults are honored for route, query and header parameters, including non-primitive value types such as `DateTime since = default` (bound as the value type's zero value); a `[FromBody]` parameter ignores the default and always requires a non-empty JSON body (an explicit JSON `null` is accepted only when the parameter is nullable). When nullable annotations are unavailable (`#nullable disable`), the parameter is treated as required. A missing required route, query or header value, or a non-nullable converter result that is `null` (for example an empty `Uri` query value), returns 400. A collection parameter with no supplied values binds an empty collection unless it is nullable or has a default, in which case it receives `null` or its default. Collection elements use the element type's nullability independently from the collection: for example, an empty value in `?ids=&ids=2` binds a `null` element for `int?[] ids`. `[FromBody]` requires `application/json`: an empty body returns 400, and a JSON `null` is accepted only for nullable parameters.

Enum values are accepted by name or by a declared numeric value. Undefined numeric values (for example `999` for an enum with three members) are rejected with 400. For `[Flags]` enums, combinations of declared non-negative flags are accepted; a negative sentinel such as `All = -1` is accepted only when it is the exact declared value, not as a wildcard for arbitrary bits.

## Validation

DataAnnotations validation is applied after binding:

- Attributes on a parameter, such as `[FromQuery, Range(1, 10)] int page`, are validated for every binding source.
- Body models are validated recursively, including complex properties and arbitrarily nested collection elements (`List<List<T>>`, `T[][]`, custom collection wrappers). A body that is itself a collection is validated element by element, and a custom collection type's own type-level validation metadata (including `IValidatableObject`) runs before its elements. Nested errors carry their object path (for example `Child.Price`, `Lines[0].Price` or `[0].Price`). Object cycles are handled without recursing forever.
- Validation metadata is discovered once at startup; the plan for a body type is built during discovery, and runtime-derived types are planned on first use and cached. Types with validation metadata anywhere in their reachable object graph are validated; types without any are not reflected over per request.
- Type-level validation metadata is enforced: `[CustomValidation]` (or any `ValidationAttribute`) on the model class and `IValidatableObject` implementations run with the rest of the graph.
- Polymorphic inputs are validated against their runtime type. Declared `[JsonDerivedType]` targets are traversed, and abstract, interface or `[JsonPolymorphic]` roots always trigger validation so annotations on a derived type cannot be skipped. All non-sealed reference types do the same, so a custom JSON type resolver cannot bypass runtime validation.
- A validation attribute placed only on a constructor (or record positional) parameter is a startup configuration error: DataAnnotations validates properties, so the attribute would otherwise do nothing. For records use `[property: Range(1, 10)]`.
- At most 10 validation errors are reported and the formatted message is capped at 1024 characters (with an "additional errors omitted" marker), so a large invalid collection cannot amplify the response. Each entry in the `errors` dictionary is capped at 1024 characters as well.
- Invalid input returns 400 ProblemDetails. Error messages never include the raw request value.
- Set `options.ValidateModels = false` to disable DataAnnotations validation for both parameters
  and body models (it defaults to `true`). Binding and type conversion still run.

DynamicHttp binds the whole JSON body, so the MVC-only `[BindNever]` attribute cannot be honored. Discovery rejects body models (including nested models and collection elements) and parameters decorated with `[BindNever]`; use a dedicated request DTO with `[JsonIgnore]` for properties that must not be bound. This is also the recommended protection against over-posting: never bind directly to persistence entities.

## Request body limit

Set `options.MaxRequestBodyBytes` to reject oversized payloads with `413 Payload Too Large`. The limit defaults to 1 MiB (`DynamicHttpOptions.DefaultMaxRequestBodyBytes`); set it to `null` to defer to the server's own limit. The limit is enforced before antiforgery validation, so a large form body is rejected without being parsed. The limit applies to both `Content-Length` and chunked bodies.

- A declared `Content-Length` above the limit is rejected immediately.
- When the server exposes a writable `IHttpMaxRequestBodySizeFeature`, the limit is lowered but never raised above an existing lower server limit.
- When the feature is read-only or absent and the body is chunked, DynamicHttp wraps the request stream and counts bytes as they are read, throwing `PayloadTooLargeHttpException` on overflow.

## Return values

Endpoints may return `T`, `Task`, `Task<T>`, `ValueTask`, `ValueTask<T>`, or `IResult` (including `Task<IResult>` and `ValueTask<IResult>`). Values that are not `IResult` are serialized as JSON with status 200; a `null` result produces an empty 200 response.

## Authorization

`[DynamicAuthorize]` accepts `Policy`, `Roles` and `AuthenticationSchemes`. All non-empty values are applied to the same endpoint, so `Policy` and `Roles` are enforced together. A whitespace-only value is a startup configuration error instead of being silently normalized away (which could turn `Roles = " "` into "no role required").

The framework `[Authorize]` and `[AllowAnonymous]` attributes are honored too and are translated into the same endpoint metadata. A service or method may mix both attribute families; every non-empty challenge is applied, so the result is fail-closed. A framework `[AllowAnonymous]` on a method overrides a class-level authorization requirement.

`[DynamicAllowAnonymous]` on a method overrides a class-level requirement (for example, a public endpoint inside an authorized service). Combining authorization and allow-anonymous on the same class or method is a startup configuration error rather than silently disabling authorization.

Authorization and allow-anonymous metadata declared on interfaces is honored as well, at both type and method level. This keeps a contract such as `interface IUserService { [DynamicAuthorize] Task<User> Get(); }` protected when implemented by a discovered service. The built-in framework `[Authorize]` cannot be placed on an interface type (its own `AttributeUsage` does not allow it), and a framework `[AllowAnonymous]` cannot be placed on an interface member either; use the DynamicHttp attributes there.

Set `options.RequireAuthorizationByDefault = true` to make authentication the default: every endpoint without `[DynamicAuthorize]`, framework `[Authorize]`, or an allow-anonymous marker requires an authenticated user. Mapping fails fast when authorization services (`AddAuthorization()` or `AddAuthorizationBuilder()`) are not registered for endpoints that require authorization, when `RequireAuthorizationByDefault` conflicts across `AddDynamicHttp` calls, when `AddAuthentication()` is missing for authorized endpoints (including a configured fallback policy), when an authentication scheme referenced by an enforced policy is not registered, and when a policy that does not name its schemes has no default challenge/forbid scheme. Startup validation determines each endpoint's effective policy the same way runtime authorization metadata works: bare metadata (or `RequireAuthorizationByDefault`) inherits the default policy's schemes, named policies contribute their own schemes and suppress the default policy, and explicit endpoint schemes are merged in. `AuthenticationSchemes` follows the framework's comma-separated syntax (empty entries removed, each scheme trimmed); space-separated values such as `"Bearer Cookies"` are a single invalid scheme and are rejected at startup. Endpoints whose effective policy names schemes do not need a default scheme. An application whose endpoints are all anonymous does not need authorization services at all, even when `RequireAuthorizationByDefault` is enabled because no endpoint receives the implicit requirement. Authorization is enforced by the mapped request delegate itself, using the endpoint's effective policy (including a configured fallback policy), so it fails closed even when `app.UseAuthorization()` is missing; the effective policy is cached per endpoint when the policy provider allows caching, and a failed resolution is not cached. `app.UseAuthentication()` is still recommended to populate `HttpContext.User` for non-authorization code.

### Antiforgery (CSRF)

Mark cookie-authenticated endpoints with `[DynamicAntiforgery]` (method or class, including an interface method). Register `AddAntiforgery()`; the library validates the token directly, so `app.UseAntiforgery()` is not required for these endpoints. Missing or invalid tokens return 400, and the check fails closed even when antiforgery services or middleware are absent.

- An explicit `[DynamicAntiforgery]` is always enforced, including on `GET` and custom verbs. The developer deliberately opted in, so the attribute is not filtered by HTTP method.
- Set `options.RequireAntiforgeryByDefault = true` to require a token on every endpoint whose method is not safe. `GET`, `HEAD`, `OPTIONS` and `TRACE` are treated as safe; all other methods, including custom verbs, require a token. The option defaults to `false`, can be merged across `AddDynamicHttp` calls, and conflicting values throw at startup.
- When the application's effective **default** authentication scheme is a cookie handler — resolved through `IAuthenticationSchemeProvider` so explicit `DefaultAuthenticateScheme`/`DefaultChallengeScheme` take precedence over `DefaultScheme`, including the implicit default selected when only one scheme is registered on .NET 10/11 — and `RequireAntiforgeryByDefault` was not set explicitly, antiforgery is enabled automatically for unsafe methods and a startup warning explains how to register `AddAntiforgery()` or opt out. This closes the CSRF gap for cookie-authenticated endpoints that predate the option. An explicit value, including `false`, always wins. A `PolicyScheme` that forwards dynamically cannot be resolved statically; set `RequireAntiforgeryByDefault = true` explicitly when such a scheme forwards to cookie authentication. Endpoints whose own authorization policy names a cookie scheme are protected too, even when the default scheme is not a cookie (including for bearer callers of a mixed `Bearer,Cookies` endpoint).

## Exceptions

Register `UseDynamicHttpExceptionHandling()` in the pipeline; it converts exceptions into ProblemDetails responses:

Without the middleware, controlled 4xx exceptions are still returned as ProblemDetails. Validation failures include an `errors` dictionary.

- `IHttpException` / `HttpException` (for example `BadRequestHttpException`, `NotFoundHttpException`, `PayloadTooLargeHttpException`) maps to its `StatusCode` and is logged at Information with a stable message that does not contain exception messages or request values.
- Framework `BadHttpRequestException` responses (for example a server-level body limit) are returned as client errors without echoing their message.
- An unexpected exception returns a 500 ProblemDetails with a `traceId` and does not expose the exception message or stack trace. It is logged once at Error with the service/method context and the exception **type only**; the full exception (whose message may contain request values or secrets) is attached only at Debug.
- A cancellation or an I/O failure caused by the client disconnecting (`RequestAborted`, including `IOException`/`ConnectionResetException`) is not logged as an error.

Exception logs use the endpoint's route template (for example `/api/users/{id}`) instead of the concrete request path, so path segments cannot leak tokens or PII into logs. When no route template is available the logger uses the fixed placeholder `(unmatched request)` instead of the concrete path. The HTTP method and trace identifier are sanitized as well; control characters, Unicode format characters (including bidi controls) and line/paragraph separators are replaced.

All log messages are written through structured logging parameters. DynamicHttp-controlled details returned to the client come from `HttpException.Detail`; that message is client-visible, so never put secrets, credentials or internal implementation data in it.

## Registration

`AddDynamicHttp` is idempotent: calling it more than once merges the scanned assemblies and registers each service once. Service descriptors created by the application (custom lifetime, factory or implementation) are left untouched. When no assembly is configured, `AddDynamicHttp` scans the calling assembly; `ScanCallingAssembly()` does the same explicitly.

## Sample

The `Sample/` app is a demo and is never packed or published. Its launch profile sets
`ASPNETCORE_ENVIRONMENT=Development`; the development authentication handler is still disabled
unless `DevAuth:Enabled=true` is passed. The handler itself also refuses to authenticate when the environment is not Development, even if the option is enabled by mistake. It only authenticates loopback requests: the remote IP must be loopback (a missing remote address fails closed) and the `Host` header must be `localhost`, `127.0.0.1` or `[::1]`. The loopback IP check prevents DNS-rebinding and non-local clients from using the dev identity provider. The `X-Dev-User` value is trimmed, limited to 256 characters and rejected when it contains control characters. Note that a local reverse proxy which connects over loopback and forwards its own `Host` header is not distinguished from a direct local request, so never expose this handler outside development. When disabled, the scheme is still the default one and challenges protected endpoints with 401:

```bash
dotnet run --project Sample -- --DevAuth:Enabled=true
curl -H 'X-Dev-User: mario' http://localhost:5000/api/users/5

# Optional: grant the Admin role (otherwise role-protected endpoints return 403).
dotnet run --project Sample -- --DevAuth:Enabled=true --DevAuth:GrantAdmin=true
```

`DevAuth:AllowRemote=true` disables both the loopback remote-IP check and the loopback `Host` check. It exists only for advanced local testing and must never be enabled outside development.

## Notes

This package intentionally uses native ASP.NET Core endpoint metadata so authorization, rate limiting, tags, response metadata and other framework features can compose with the generated endpoints.

Custom HTTP verbs can be added by deriving from `HttpMethodAttribute` and overriding `Method`.
Route conflicts are detected at startup, including optional/default parameters and overlapping
constraints (for example `{id:int}` vs `{id:min(1)}`, or `{id:int}` vs `{id:datetime}` because
`DateTime.TryParse` also accepts numeric values), while clearly disjoint constraints such as
`{id:bool}` and `{id:int}` remain allowed. An unconstrained parameter conflicts with any
constrained parameter on the same segment (`{id}` vs `{id:int}`) and with a catch-all
(`{*path}`), because route precedence could otherwise let one endpoint shadow the other's
authorization. Detection fails closed: constraints whose overlap
cannot be ruled out (custom, unknown or regex constraints) are reported as conflicts. A
multi-segment catch-all such as `/x/{**path}` is not compared with routes that have more
segments (`/x/{id}/y`); routing precedence resolves those deterministically, and each endpoint
keeps its own authorization.
