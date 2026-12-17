# Code review remediation — 2026-12-17

> **Status: implemented on 2026-12-17.**
> Scope: full repository at `9e37e1a` (`Close startup authorization gaps and fix binding edge
> cases`), including the library, `Sample/` and `tests/`.

## Context

- Repository: `/home/fg/Repositories/DynamicHttp`.
- Source of findings: full code review of the repository (no diff), with each finding reproduced
  against the library before being recorded here.
- Baseline: 247 tests green on `net10.0` and `net11.0`.
- Goal: fix the confirmed startup-validation and binding gaps without changing the architectural
  model (startup discovery, native ASP.NET Core endpoint metadata, compiled invokers, no
  request-path reflection).
- Fail-closed is preferred when the library cannot prove that a configuration is safe, while
  startup checks must match the effective behavior of the runtime delegate.

### Acceptance criteria

```bash
dotnet build --configuration Release   # zero warnings (TreatWarningsAsErrors is on)
dotnet test  --configuration Release
```

Every finding gets regression tests. Existing binding, authorization, antiforgery, validation,
sample and logging behavior must remain green.

---

## Findings and changes

### F1 — Automatic antiforgery was skipped for cookie auth using the implicit sole scheme (High)

- **Problem:** `UsesCookieAuthenticationByDefault` read only
  `AuthenticationOptions.DefaultScheme`/`DefaultAuthenticateScheme`/`DefaultChallengeScheme`.
  On .NET 10/11, `AuthenticationSchemeProvider` auto-selects the only registered scheme as the
  default even when those properties are `null`. A common configuration such as
  `AddAuthentication().AddCookie()` therefore passed mapping without enabling antiforgery or
  logging the startup warning, leaving unsafe cookie-authenticated endpoints without CSRF
  validation unless the option was explicitly configured.
- **Change:** when no explicit default is configured in `AuthenticationOptions`, the method now
  resolves the effective default challenge/authenticate scheme through
  `IAuthenticationSchemeProvider` and checks whether its handler derives from
  `CookieAuthenticationHandler`. Explicit option values keep their previous precedence, and an
  explicit `RequireAntiforgeryByDefault` value (including `false`) still wins.
- **Tests:** `AntiforgeryCookieTests.Implicit_sole_cookie_scheme_enables_antiforgery_for_unsafe_methods`
  maps an emitted service with `AddAuthentication().AddCookie()` and no explicit default, asserts
  detection, allows GET, and rejects a tokenless POST with 400.
  `Implicit_sole_cookie_scheme_honors_explicit_antiforgery_opt_out` verifies that explicitly
  setting `RequireAntiforgeryByDefault = false` still disables enforcement.

### F2 — Default authorization policy schemes were not validated at startup (Low)

- **Problem:** `ValidateAuthenticationSchemes` collected schemes only from endpoint attributes
  and the fallback policy. A scheme configured on the default authorization policy was never
  checked, so an unregistered scheme passed `MapDynamicHttp()` and failed with an
  `InvalidOperationException`/500 on the first protected request that inherited the default
  policy.
- **Change:** startup validation now derives the schemes of each non-anonymous endpoint's
  effective policy. Bare metadata (and `RequireAuthorizationByDefault`) inherits the default
  policy's schemes, which are validated like every other explicit scheme before the endpoint is
  mapped.
- **Tests:** `AuthorizationTests.Mapping_rejects_unregistered_scheme_in_default_policy` asserts
  the startup `DynamicHttpConfigurationException` names the missing scheme;
  `Mapping_succeeds_when_default_policy_names_its_authentication_scheme` verifies a registered
  default-policy scheme works without a separate default scheme.

### F3 — Default-policy schemes were wrongly treated as covering named-policy endpoints (Low)

- **Problem:** `ValidateDefaultAuthenticationScheme` checked whether the attribute itself named
  schemes and then let a default policy with schemes satisfy the check for every endpoint. That
  was wrong in both directions:
  - **False negative:** an endpoint using a named policy that did not name a scheme was allowed
    without a default scheme when the default policy named one, even though
    `AuthorizationPolicy.CombineAsync` does not merge the default policy into named policies.
    The first rejected request failed with a 500 instead of a startup configuration error.
  - **False positive:** an endpoint using a named policy that itself declared
    `AuthenticationSchemes` was rejected without a default scheme because the named policy's
    schemes were never inspected, even though the configuration works.
- **Change:** startup validation now mirrors `AuthorizationPolicy.CombineAsync` scheme handling
  for each authorization attribute: a named policy contributes its own schemes and suppresses
  the default policy; `Roles` also suppresses the default policy; explicit
  `AuthenticationSchemes` are merged in; bare or scheme-only metadata inherits the default
  policy's schemes. The default challenge/forbid requirement applies only when the effective
  scheme set is empty. Named policies are resolved through `IAuthorizationPolicyProvider` (and
  cached per mapping call). An unresolved named policy contributes no schemes without turning
  mapping into a new missing-policy failure, preserving the previous startup contract.
- **Tests:**
  - `AuthorizationTests.Mapping_requires_a_default_scheme_when_named_policy_does_not_name_one`
    reproduces the false negative and asserts a startup configuration error.
  - `AuthorizationTests.Mapping_succeeds_when_named_policy_names_its_authentication_scheme`
    reproduces the false positive: mapping succeeds with no default scheme, requests challenge
    through the policy's scheme (401 without credentials, 403 without the required claim), and
    succeed (200) with the required user and claim.

### F4 — `[FromRoute]` array/collection parameters passed discovery but always returned 400 (Low)

- **Problem:** discovery's shape check allowed rank-1 arrays for route, query and header
  binding, and documentation implied route arrays were supported, but `BindAsync` used the
  scalar `ConvertValue` path for `BindingKind.Route`. Every `[FromRoute] int[]`/`List<int>`
  parameter therefore mapped at startup and returned 400 on every request.
- **Change:** route values are documented and validated as single-valued. Discovery now rejects
  array and collection route parameters (using the same collection detection as the binder)
  with a `DynamicHttpConfigurationException` pointing developers to `[FromQuery]`/`[FromHeader]`.
  The existing multi-dimensional/pointer-element array check is retained for route, query and
  header values.
- **Tests:** `DiscoveryTests.Collection_route_parameter_throws_configuration_error` covers both
  `[FromRoute] int[]` and `[FromRoute] List<int>` as a theory and asserts the configuration
  error; the existing query array/collection integration tests remain green.

---

## Documentation

`README.md` and `CLAUDE.md` are updated for:

- implicit sole-scheme cookie detection enabling antiforgery automatically;
- startup validation of effective authorization policies, including default-policy and named-policy
  schemes and the default-policy suppression rules;
- rejection of array/collection `[FromRoute]` parameters because route values are single-valued.

## Implementation notes

- No public API is added, removed or changed; `DynamicHttpBinding.TryGetCollectionElementType`
  becomes internal so discovery and binding share the same collection classification.
- All new work is mapping/startup validation plus discovery; the request path is unchanged.
- An unresolved named policy does not fail mapping by itself, avoiding new startup failures for
  existing applications while still validating every scheme that can be resolved.
- `dotnet build --configuration Release` completes with zero warnings and
  `dotnet test --configuration Release` passes all 255 tests on both `net10.0` and `net11.0`.
