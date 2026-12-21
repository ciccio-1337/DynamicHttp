# Code review remediation — 2026-12-21

> **Status: completed.**
> Scope: full repository, following the code review completed on 2026-12-21.
> Verification: Release build with zero warnings; 274 tests green on `net10.0` and `net11.0`.

## Context

- Repository: `/home/fg/Repositories/DynamicHttp`.
- Source of findings: full repository review of `main` at `ce242b5` (library, `Sample/`,
  `tests/`, documentation).
- Baseline: 255 tests green on `net10.0` and `net11.0`.
- Goal: fix the confirmed binding, validation, route-conflict, authorization and
  antiforgery defects without changing the architectural model (startup discovery, native
  ASP.NET Core endpoint metadata, compiled invokers, no request-path reflection).
- Fail-closed remains the default when the library cannot prove a configuration is safe.

### Acceptance criteria

```bash
dotnet build --configuration Release   # zero warnings (TreatWarningsAsErrors is on)
dotnet test  --configuration Release
```

Every finding gets regression tests. Existing binding, authorization, antiforgery, validation,
sample and logging behavior must remain green.

---

## Findings and changes

### F1 — Struct-typed optional parameters produced a 500 instead of their default (Medium)

- **Problem:** reflection represents the `default` value of many non-primitive value types
  (`DateTime`, `Guid`, `TimeSpan`, `DateOnly`, `TimeOnly`, custom structs) as
  `ParameterInfo.DefaultValue == null`. `ConvertValue` returned that `null`, and the compiled
  invoker then failed to unbox it into the value type with a `NullReferenceException`.
- **Change:** when a declared default is `null` for a non-nullable value type, bind the boxed
  zero value (`Activator.CreateInstance(type)`) instead of `null`. Nullable value types keep
  binding `null`.
- **Tests:** an integration endpoint with `[FromQuery] DateTime since = default` verifies that
  a missing value binds `default(DateTime)` instead of returning 500.

### F2 — Collection body models skipped their own validation metadata (Medium)

- **Problem:** `ValidationRoots`/`Traverse` stripped collection wrappers before checking
  validation metadata, and `ValidateNode` enumerated collections before inspecting the wrapper.
  A collection type implementing `IValidatableObject` (or carrying a type-level
  `ValidationAttribute`) never ran that validation. Nested collection properties had the same
  problem because the property loop enumerated elements directly.
- **Change:** validation graph traversal now yields collection wrappers as well as their
  elements; `ComputeRequires` recognizes wrapper-level metadata; and `ValidateNode` validates
  the wrapper itself before enumerating its elements. Nested enumerable properties are now
  handed to `ValidateNode` as a whole instead of being flattened early.
- **Tests:** unit tests cover a collection root implementing `IValidatableObject` and a
  collection type carrying a type-level validation attribute; an integration endpoint verifies
  the wrapper validation runs during request binding.

### F3 — Validation graph traversal stopped at nested collections (Medium)

- **Problem:** `Traverse` unwrapped only one collection layer. For `Inner[][]`,
  `List<Inner[]>`, `List<List<Inner>>` or a collection of a sealed custom collection, the next
  iteration inspected framework collection properties (`Length`, `Count`, `SyncRoot`) instead
  of descending into the element type. `FindBindNeverProperty`,
  `FindUnsupportedConstructorValidation`, `RequiresObjectValidation` and `WarmPlans` therefore
  missed nested elements. A sealed custom collection wrapper could make the entire body skip
  validation.
- **Change:** `Traverse` now recursively expands collection element types, ignores framework
  collection infrastructure properties, and keeps custom collection properties that can carry
  validation metadata. `GetValidationProperties` centralizes that filtering for traversal,
  planning and runtime validation.
- **Tests:** discovery tests cover `[BindNever]` and constructor-only validation attributes
  inside nested collections; validation tests cover sealed custom collection elements and
  nested arrays/lists; an integration endpoint verifies runtime validation reaches
  `SealedCollection[]` elements.

### F4 — Route conflict detection treated overlapping constraints as disjoint (Medium)

- **Problem:** `ClassifyConstraints` grouped all numeric constraints together and considered
  `guid` disjoint from every numeric/alpha constraint. Built-in constraints overlap on real
  values: `double`/`float`/`decimal` and `guid` both match a 32-character all-decimal string
  (leading zeros make the decimal fit), and `alpha` and `guid` both match a 32-character
  hexadecimal string made only of letters. Such endpoints can shadow each other's
  authorization.
- **Change:** numeric constraints are split into integral and floating/decimal families.
  `guid` is now treated as overlapping floating/decimal and alpha constraints, while the
  documented `int`/`guid` disjointness remains allowed. Unknown and neutral constraints still
  fail closed.
- **Tests:** the route-conflict theory covers `double`, `float`, `decimal` and `alpha` against
  `guid`; the existing `int`/`guid` and `bool`/`int` disjointness tests remain green.

### F5 — Cookie-default detection read authentication options with the wrong precedence (Low/Medium)

- **Problem:** `UsesCookieAuthenticationByDefault` selected
  `DefaultScheme ?? DefaultAuthenticateScheme ?? DefaultChallengeScheme`, but
  `AuthenticationSchemeProvider` resolves explicit authenticate/challenge defaults before
  `DefaultScheme`. The check produced both false positives and false negatives, so unsafe
  cookie-authenticated endpoints could miss automatic antiforgery or unrelated schemes could
  require it unnecessarily.
- **Change:** the method now asks `IAuthenticationSchemeProvider` for the effective default
  authenticate and challenge schemes instead of reimplementing option precedence. Static
  `PolicyScheme` forwarding cannot be resolved without invoking application selectors; that
  case remains documented as a limitation and can be covered by an explicit
  `RequireAntiforgeryByDefault` value.
- **Tests:** direct detection tests cover `DefaultScheme = Cookies` with authenticate/challenge
  set to a non-cookie scheme (must be false) and the inverse configuration (must be true).

### F6 — Startup scheme validation split on spaces while the framework splits on commas (Low/Medium)

- **Problem:** `SplitSchemes` split on both spaces and commas, while
  `AuthorizationPolicy.CombineAsync` splits `AuthenticationSchemes` on commas only. A value such
  as `AuthenticationSchemes = "Bearer Cookies"` passed startup validation as two schemes but
  became one invalid scheme at request time, producing a 500 instead of a startup configuration
  error.
- **Change:** `SplitSchemes` now mirrors the framework: comma-separated, empty entries removed,
  each value trimmed.
- **Tests:** a mapping test with a space-separated scheme list asserts a startup
  `DynamicHttpConfigurationException` naming the invalid scheme.

### F7 — Nullability gaps in query/header conversion (Low)

- **Problem A:** `TryConvertWithTypeConverter` rejected a `null` converter result only for
  non-nullable value types. `Uri`'s converter returns `null` for an empty string, so
  `[FromQuery] Uri uri` with `?uri=` passed `null` to a non-nullable reference parameter and
  could fail later with a 500 instead of returning 400.
- **Problem B:** `BindValues` copied the collection parameter's `IsNullable` onto each element.
  For `[FromQuery] int?[] ids` with `?ids=&ids=2`, the empty first value was rejected as a
  required non-nullable element even though the element type is nullable.
- **Change:** converter results are rejected when the target definition is non-nullable,
  regardless of value/reference type. Discovery records element nullability from the element
  type and C# nullable annotation, and `BindValues` uses that for element conversion.
- **Tests:** integration tests cover `Uri` with an empty non-nullable value (400), nullable
  `Uri` (null), and `int?[]` with an empty element (null element, no 400).

---

## Documentation

`README.md` and `CLAUDE.md` are updated where the documented validation, binding, authorization
and route-conflict behavior changes.

## Implementation notes

- No public API is added, removed or changed. `ParameterDefinition` gains an internal
  element-nullability flag used only by the binder.
- Discovery and startup validation do the additional work; the request path keeps using cached
  plans and compiled invokers.
- `dotnet build --configuration Release` must complete with zero warnings and
  `dotnet test --configuration Release` must pass on both target frameworks.
