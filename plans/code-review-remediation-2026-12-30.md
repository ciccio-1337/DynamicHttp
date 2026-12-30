# Code review remediation — 2026-12-30

> **Status: completed on 2026-12-30.** Release build with zero warnings; **294 tests green** on
> `net10.0` and `net11.0`.

## Context

- Repository: `/home/fg/Repositories/DynamicHttp`.
- Scope: uncommitted changes reviewed on 2026-12-30 (`Binding.cs`, `Configuration.cs`,
  `ApiDescriptions.cs`, `Runtime.cs`, `Exceptions.cs`, tests and documentation).
- Goal: fix the confirmed review findings without changing the architectural model
  (startup discovery, native endpoint metadata, compiled invokers, cached validation plans).

### Acceptance criteria

```bash
dotnet build --configuration Release   # zero warnings (TreatWarningsAsErrors is on)
dotnet test  --configuration Release   # all tests pass on net10.0 and net11.0
```

Every fix includes regression tests and keeps existing behavior green.

---

## Findings and changes

### F1 — Disabled/unsupported charset returns 500 instead of 400 (High)

- **Problem:** `DynamicHttpBinding.IsKnownCharset` only catches `ArgumentException`, but
  `Encoding.GetEncoding("utf-7")` throws `NotSupportedException` on .NET 10/11 (UTF-7 is disabled
  by default). A JSON-body request with `Content-Type: application/json; charset=utf-7` escapes the
  controlled error path and returns 500.
- **Change:** treat `NotSupportedException` as an unknown charset and return the existing 400.
- **Tests:** extend the charset regression test to cover `utf-7` (bare and quoted) as well as an
  unknown charset, with and without the exception-handling middleware.

### F2 — `errors` dictionary bypasses the validation response bound (Medium)

- **Problem:** `ToErrors` copies each `ValidationResult.ErrorMessage` in full, while `detail`
  is capped at `MaxReportedErrorLength` (1024 characters). A custom validation attribute or
  `IValidatableObject` with a long message (or one echoing rejected input) makes the new
  `errors` payload arbitrarily large for up to 10 errors.
- **Change:** truncate every `errors` entry with the same `MaxReportedErrorLength` bound and
  ellipsis used by `detail`. Keep the existing 10-error cap and grouping by member name.
- **Tests:** endpoint with a custom validation attribute producing a very long error message
  returns 400 with a bounded response body and a truncated `errors` entry.
- **Documentation:** note the bound on `errors` entries in `README.md`.

### F3 — `IParsable<T>` may return `null` for a non-nullable parameter (Medium)

- **Problem:** the `IParsable<T>` branch returns whatever `TryParse` produces even when it
  reports success with a `null` result. A non-nullable custom reference-type parameter then
  receives `null`, unlike the existing `TypeConverter` path which rejects a `null` conversion
  result for non-nullable targets.
- **Change:** if `TryParse` returns `true` with a `null` result and the parameter is not
  nullable, reject the request with the existing invalid-value 400. Nullable parameters still
  receive `null`.
- **Tests:** custom reference type implementing `IParsable<T>` whose `TryParse` succeeds with
  `null`: non-nullable query parameter returns 400, nullable query parameter returns 200 and
  receives `null`.

### F4 — API Explorer `IsRequired` disagrees with actual binding (Low)

- **Problem:** `DynamicHttpApiDescriptionProvider` computes `IsRequired` only from binding kind,
  nullability and C# defaults, producing incorrect OpenAPI metadata:
  - nullable body parameters are reported optional, but omitting the body is 400 (only an
    explicit JSON `null` is accepted);
  - non-nullable collection query/header parameters are reported required, but omitting them
    binds an empty collection;
  - route parameters with a template default (for example `{page=10}`) are always reported
    required.
- **Change:** compute `IsRequired` per binding kind to mirror runtime binding:
  - Body: always required (a JSON body must be present; nullability only permits JSON `null`);
  - Query/Header collections: not required;
  - Route parameters with a template default, C# default or nullable type: not required;
  - Route/query/header scalars otherwise follow C# default/nullability.
- **Tests:** API Explorer assertions for the three mismatches plus runtime checks that the
  route-default endpoint binds `10` when the segment is omitted and that the collection endpoint
  binds an empty collection.

### F5 — Using directive order

- **Change:** sort `System.*` usings before `Microsoft.*` in `Binding.cs` and `Configuration.cs`
  per `.editorconfig` (`dotnet_sort_system_directives_first = true`).
- **Documentation:** clarify `README.md` body-parameter wording to match the 400-on-missing-body
  behavior.

---

## Implementation notes

- No public API changes.
- No new request-path reflection; parser and validation plans stay on their existing cached paths.
- Verification: `dotnet build --configuration Release` (0 warnings) and
  `dotnet test --configuration Release` (294 passed on both `net10.0` and `net11.0`).
