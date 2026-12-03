# Code review remediation — 2026-12-01

> **Status: implemented on 2026-12-01.**
> Scope: full repository at `6d2c574` (`Add .NET 11 target alongside .NET 10`), including the
> library, `Sample/` and `tests/`.

## Context

- Repository: `/home/fg/Repositories/DynamicHttp`.
- Source of findings: full code review of the repository (no diff).
- Baseline: 230 tests green on `net10.0` and `net11.0`.
- Goal: fix the confirmed defects, close the startup-validation gaps and remove redundant
  request-path work without changing the architectural model (startup discovery, native ASP.NET
  Core endpoint metadata, compiled invokers, no unplanned request-path reflection).
- Fail-closed is preferred when the library cannot prove that a configuration is safe.

### Acceptance criteria

```bash
dotnet build --configuration Release   # zero warnings (TreatWarningsAsErrors is on)
dotnet test  --configuration Release
```

Every finding gets regression tests. The existing binding, authorization, antiforgery,
validation and logging behaviour must remain green.

---

## Findings and changes

### F1 — Anonymous endpoints returned 500 without `AddAuthorization()` (High)

- **Problem:** `AuthorizeAsync` resolved `IAuthorizationPolicyProvider` for every request before
  checking whether the endpoint had any authorization metadata. `MapDynamicHttp` only requires
  authorization services when at least one endpoint actually uses them, so an application whose
  services are all anonymous could map successfully and then return 500 on every request with
  `No service for type 'IAuthorizationPolicyProvider' has been registered`.
- **Change:** `AuthorizeAsync` now collects the endpoint's `IAuthorizeData`/`AuthorizationPolicy`
  metadata first and resolves the policy provider only when authorization metadata exists (or
  when a provider is available for a configured fallback policy). With no metadata, no provider
  and no fallback policy the endpoint is anonymous and allowed.
- **Tests:** an endpoint without authorization metadata is allowed when no authorization services
  are registered; an anonymous-only application (a runtime-emitted assembly with a single
  anonymous service) maps without `AddAuthorization()` and serves a request with 200.

### F2 — `IOException` caused by a client disconnect was logged as an error (Medium)

- **Problem:** the endpoint delegate treats `RequestAborted` + (`OperationCanceledException` or
  `IOException`/`ConnectionResetException`) as a client disconnect and does not log it, but
  `DynamicHttpExceptionHandler` only suppressed `OperationCanceledException`. An `IOException`
  therefore produced an `Error` log and an attempted 500 ProblemDetails write against the dead
  connection, contradicting the documented behaviour.
- **Change:** the handler now uses the same client-disconnect predicate
  (`IsClientDisconnect`) and rethrows without logging or writing a response.
- **Tests:** handler-level `IOException` + aborted request is not logged at `Error`; an
  integration endpoint that aborts the request and throws `IOException` produces no `Error`
  record.

### F3 — Constructor-parameter validation check was case-sensitive (Low)

- **Problem:** `FindUnsupportedConstructorValidation` looked up the matching property with a
  case-sensitive `Type.GetProperty(parameter.Name!)`. C# naming conventions use camelCase
  constructor parameters and PascalCase properties, so a model whose property carries the same
  attribute was rejected at discovery as if the attribute existed only on the constructor.
- **Change:** the property lookup uses `BindingFlags.IgnoreCase`; the error message keeps
  reporting the parameter/attribute pair.
- **Tests:** a model with `[Required]` on a camelCase constructor parameter and on the matching
  PascalCase property is accepted; a bare record positional attribute is still rejected.

### F4 — Effective authorization policy was rebuilt per request (Performance)

- **Problem:** `AuthorizeAsync` called `GetOrderedMetadata` and
  `AuthorizationPolicy.CombineAsync`/`GetFallbackPolicyAsync` on every request, allocating a new
  policy for every authorized request. `WebApplication` adds `AuthorizationMiddleware`
  automatically when authorization services are registered, so the resulting requirements are
  evaluated twice (once in the middleware, once in the delegate); this is the deliberate
  fail-closed design and is retained.
- **Change:** the effective policy is resolved once per `Endpoint` and cached in a
  `ConditionalWeakTable` when `IAuthorizationPolicyProvider.AllowsCachingPolicies` is true (the
  default provider and any provider that explicitly allows caching). Providers that do not allow
  caching keep the previous per-request resolution so dynamic policies keep working. The delegate
  still enforces the policy itself, so authorization remains fail-closed without
  `UseAuthorization()`. The framework middleware still builds its own policy per request; the
  cache only removes the delegate's duplicate construction.
- **Tests:** two direct calls to the mapped delegate's `AuthorizeAsync` with the same endpoint
  resolve the named policy only once (the framework middleware is bypassed so the assertion
  isolates the cache).

### F5 — Startup validation gaps (Low)

- **Problem:** `MapDynamicHttp` validated that authorization services existed, but not that
  authentication services existed or that the authentication schemes referenced by
  `[DynamicAuthorize]`/`[Authorize]` were registered. Both produced request-time 500s instead of
  a startup configuration error.
- **Change:** when any non-anonymous endpoint requires authorization (or
  `RequireAuthorizationByDefault` is enabled), mapping now also requires `IAuthenticationService`
  (registered by `AddAuthentication()`) and verifies every explicitly referenced authentication
  scheme through `IAuthenticationSchemeProvider`. Missing schemes produce a
  `DynamicHttpConfigurationException` that names the scheme.
- **Deliberately not validated:** named authorization policies. `IAuthorizationPolicyProvider` can
  legitimately be dynamic (for example permission-based providers), so a policy name cannot be
  proven invalid at startup. Missing policies keep failing at request time, as in the framework.
- **Tests:** an app with authorization services but no authentication services fails mapping with
  a message mentioning `AddAuthentication`; an app with an unregistered scheme fails mapping with
  a message naming the scheme.

### F6 — Per-request logging allocations (Performance)

- **Problem:** every request resolved `ILoggerFactory` and called `CreateLogger("DynamicHttp")`,
  and allocated a `Stopwatch` even when Debug logging was disabled.
- **Change:** the registry exposes the logger it already creates from the factory (falling back to
  the request services only when the registry was built without a factory), and the stopwatch is
  started only when Debug logging is enabled.
- **Tests:** existing logging tests continue to cover the messages; no behavioural change.

### F7 — Route-conflict detection scope (Low, documentation only)

- **Problem:** the README implied that all route overlaps are rejected at startup. Conflict
  detection intentionally compares only routes that normalize to the same template shape; a
  catch-all (`/x/{**path}`) is not compared against routes with more segments such as
  `/x/{id}/y`, even though it can match those paths.
- **Decision:** no behaviour change. ASP.NET Core routing resolves those cases deterministically
  by precedence and each endpoint keeps its own authorization, so this is shadowing, not an
  ambiguous match. The README notes the scope precisely: same-shape routes are compared, and a
  multi-segment catch-all coexists with more specific routes by design.
- **Tests:** existing conflict tests remain the regression coverage.

---

## Documentation

`README.md` and `CLAUDE.md` are updated for:

- authorization without `AddAuthorization()` when no endpoint requires it;
- the additional startup requirement of `AddAuthentication()` and registered schemes for
  authorized endpoints;
- the per-endpoint policy cache (policies are treated as static when the provider allows caching);
- `IOException` client disconnects being excluded from error logs;
- the exact scope of startup route-conflict detection.

## Implementation notes

- No public API is removed or changed.
- `AuthorizeAsync` keeps endpoint metadata as the single source of truth; the cache key is the
  runtime `Endpoint`, so application-added metadata is included.
- The double evaluation of authorization requirements remains intentional (fail-closed without the
  middleware) and is documented rather than suppressed; only the delegate's policy construction is
  cached. Note that `WebApplication` adds `AuthorizationMiddleware` automatically when
  authorization services exist, even if the application never calls `UseAuthorization()`
  explicitly.
- Test applications that scan the shared test assembly now register the `Test` authentication
  scheme because that assembly contains authorized endpoints, mirroring a real application.
