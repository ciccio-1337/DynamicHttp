# Code review remediation — 2026-12-10

> **Status: implemented on 2026-12-11.**
> Scope: full repository at `0d3a109` (`Fix anonymous authorization and harden startup checks`),
> including the library, `Sample/` and `tests/`.

## Context

- Repository: `/home/fg/Repositories/DynamicHttp`.
- Source of findings: full code review of the repository (no diff), with every finding reproduced
  against the library before being recorded here.
- Baseline: 238 tests green on `net10.0` and `net11.0`.
- Goal: close the remaining startup-validation gaps, remove the request-time 500s reachable from
  supported parameter shapes, and keep the documented binding/nullability contract consistent
  without changing the architectural model (startup discovery, native ASP.NET Core endpoint
  metadata, compiled invokers, no request-path reflection).
- No critical or high-severity defect was confirmed. Findings are low-severity configuration and
  edge-case issues.
- Fail-closed is preferred when the library cannot prove that a configuration is safe, but startup
  checks must not reject configurations that demonstrably work.

### Acceptance criteria

```bash
dotnet build --configuration Release   # zero warnings (TreatWarningsAsErrors is on)
dotnet test  --configuration Release
```

Every finding gets regression tests. The existing binding, authorization, antiforgery, validation
and logging behaviour must remain green.

---

## Findings and changes

### F1 — Startup authentication validation missed the missing-default-scheme case (Low)

- **Problem:** `MapDynamicHttp` only checked that `IAuthenticationService` was registered. An
  application that called `AddAuthentication()` without a default scheme (or registered only named
  schemes) passed startup validation, then returned 500 on the first authorized request with
  `No authenticationScheme was specified, and there was no DefaultChallengeScheme found`.
  Verified with a `[DynamicAuthorize]` endpoint and `AddAuthentication()` only.
- **Change:** when at least one authorized policy has no explicit `AuthenticationSchemes` (after
  taking the configured default policy into account), mapping now requires a resolvable default
  challenge **and** forbid scheme through `IAuthenticationSchemeProvider`, and throws
  `DynamicHttpConfigurationException` otherwise. Endpoints that name their schemes explicitly do
  not need a default scheme, so applications with scheme-per-endpoint configuration keep working.
- **Tests:** an emitted service with `[DynamicAuthorize]` and no schemes fails mapping with a
  message mentioning the default authentication scheme; the shared test assembly (whose authorized
  endpoints all name the `Test` scheme) still maps successfully when both schemes are registered
  but no default scheme is configured.

### F2 — Fallback-policy-only applications skipped the startup checks (Low)

- **Problem:** `hasAuthorizationMetadata` only considered explicit endpoint metadata and
  `RequireAuthorizationByDefault`. The mapped delegate also enforces a configured fallback policy,
  so an application with `FallbackPolicy = RequireAuthenticatedUser` and no authentication
  services mapped successfully and returned 500 on every request. Verified.
- **Change:** the fallback policy is resolved once at mapping time (when authorization services are
  registered and at least one non-anonymous dynamic endpoint exists). A non-null fallback policy
  now triggers the same `AddAuthorization()`/`AddAuthentication()` and default-scheme checks as
  explicit metadata. Schemes referenced by the fallback policy are validated too.
- **Tests:** an anonymous emitted service plus a fallback policy and no `AddAuthentication()` fails
  mapping with a message mentioning `AddAuthentication`.

### F3 — Multi-dimensional array parameters returned 500 (Low)

- **Problem:** `Binding.TryGetCollectionElementType` accepted any array and returned its element
  type, while `BindValues` always created a rank-1 array. A `[FromQuery] int[,]` parameter therefore
  reached the invoker with an `int[]` and produced an `InvalidCastException`/500. Verified with
  `?ids=1&ids=2`.
- **Change:** discovery rejects multi-dimensional arrays (and arrays of pointers) bound from route,
  query or header values with a configuration error. Body parameters are unaffected (they go through
  `System.Text.Json`).
- **Tests:** a direct `ValidateParameters` test asserts the configuration error; no service in the
  shared test assembly is affected.

### F4 — Nullable and defaulted collection parameters ignored null/default (Low)

- **Problem:** when a query/header source had no values, `BindValues` returned an empty
  array/`List<T>` without consulting `IsNullable` or `HasDefaultValue`. `int[]? ids` and
  `List<int>? ids = null` therefore received empty collections instead of `null`, contradicting the
  documented rule that nullability and C# defaults are honored for parameters. Verified.
- **Change:** with zero supplied values, a collection parameter with a default or a nullable
  annotation now goes through `ConvertValue(null, …)` and receives its default/`null`. Non-nullable
  collections keep binding to an empty collection (existing, tested behaviour).
- **Tests:** integration endpoints with `int[]?`, `List<int>?` and `List<int>? = null` return
  `null`; the existing `int[]` endpoint still returns an empty collection.

### F5 — `RequireAuthorizationByDefault` forced authorization services for all-anonymous apps (Low)

- **Problem:** `hasAuthorizationMetadata` included `RequireAuthorizationByDefault` unconditionally,
  so an application whose endpoints were all `[DynamicAllowAnonymous]` still needed
  `AddAuthorization()` and `AddAuthentication()`, contradicting the documented rule that
  all-anonymous applications need no authorization services. No endpoint would actually call
  `RequireAuthorization()`.
- **Change:** the option only contributes to the startup requirement when at least one non-anonymous
  endpoint would actually receive the implicit `RequireAuthorization()`.
- **Tests:** an all-anonymous emitted service with `RequireAuthorizationByDefault = true` and no
  authorization/authentication services maps and serves requests with 200.

### F6 — A faulted policy-resolution task poisoned the endpoint cache (Low)

- **Problem:** `GetPolicyAsync` cached `Lazy<Task<AuthorizationPolicy?>>` per `Endpoint`. When a
  caching policy provider failed transiently on the first request (database/cache outage), the
  faulted task stayed cached, so every later request observed the same exception until the process
  restarted.
- **Change:** a failed cached resolution is evicted from the `ConditionalWeakTable` before the
  exception is rethrown, so the next request retries. The removal is identity-checked so a
  concurrent request that already installed a fresh entry is not disturbed.
- **Tests:** a caching provider that throws on the first call and succeeds afterwards; the first
  `AuthorizeAsync` throws, the second succeeds, and the provider is called twice.

---

## Documentation

`README.md` and `CLAUDE.md` are updated for:

- the default-scheme requirement (including that explicit per-endpoint schemes do not need one);
- fallback policies participating in the same startup requirements;
- collection binding: nullable/defaulted collections receive `null`/their default, non-nullable
  collections receive an empty collection;
- multi-dimensional and pointer-element arrays being rejected for route/query/header binding;
- `RequireAuthorizationByDefault` only requiring authorization services when a non-anonymous
  endpoint actually receives the implicit requirement.

## Implementation notes

- No public API is removed or changed.
- The fallback policy and default policy are resolved once at mapping time; request-path work is
  unchanged.
- Discovery rejects unsupported array shapes at startup instead of turning them into 500s.
- The policy cache keeps its fail-closed semantics: authorization still runs in the delegate, and a
  provider error still rejects the request; only the cached failure is discarded.
