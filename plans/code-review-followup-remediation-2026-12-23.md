# Code review follow-up remediation — 2026-12-23

> **Status: completed.**
> Scope: follow-up to the full repository code review of 2026-12-23.
> Verification: Release build with zero warnings; 278 tests green on `net10.0` and `net11.0`.

## Context

- Repository: `/home/fg/Repositories/DynamicHttp`.
- Baseline: `main` at `4979206` (2.1.3).
- Goal: fix the confirmed route-conflict, endpoint-metadata and validation defects without
  changing the architectural model (startup discovery, native ASP.NET Core endpoint metadata,
  compiled invokers, cached validation plans).

### Acceptance criteria

```bash
dotnet build --configuration Release   # zero warnings (TreatWarningsAsErrors is on)
dotnet test  --configuration Release
```

Every finding gets regression tests. Existing route discovery, metadata, validation,
binding, authorization, antiforgery, sample and logging behavior must remain green.

---

## Findings and changes

### F1 — Integer route constraints overlap `guid` (Medium)

- **Problem:** `IsGuidOverlapping` treated `guid` as disjoint from `Integer`. `Guid.TryParse`
  accepts the 32-character `"N"` format, and integer parsing accepts arbitrary leading zeros.
  A 32-character all-digit value such as `new string('0', 31) + "1"` matches both an `int`
  route constraint and a `guid` route constraint. Endpoints such as `/x/{id:int}` and
  `/x/{id:guid}` therefore pass startup conflict detection even though both can match the same
  request, allowing route precedence to shadow one endpoint's authorization. The same applies
  to `long`, `short`, `byte`, `min`, `max` and `range`.
- **Change:** include `ConstraintKind.Integer` in `IsGuidOverlapping` and update the comment to
  document the leading-zero overlap.
- **Tests:** move `{id:int}`/`{id:guid}` from the disjoint case to the overlapping-conflict
  theory; keep `bool`/`int` as the disjoint regression case.
- **Documentation:** correct `README.md` and `CLAUDE.md` to stop claiming `int`/`guid` is
  disjoint.

### F2 — Multiple endpoint tags overwrite each other in metadata lookup (Low)

- **Problem:** `Runtime.cs` calls `route.WithTags(tag)` once per tag. Each call adds a separate
  `TagsAttribute`, and `Endpoint.Metadata.GetMetadata<ITagsMetadata>()` returns only the last
  matching entry, so an endpoint with multiple tags exposes only the final one to consumers
  using the standard single-metadata lookup.
- **Change:** call `route.WithTags(definition.Tags)` once when the endpoint has tags.
- **Tests:** give the metadata service multiple tags and assert that the single
  `ITagsMetadata` entry exposes all of them and that only one tags metadata entry is added.

### F3 — Validation getter guard did not cover `Validator.TryValidateObject` (Low)

- **Problem:** `ValidateNode` catches property getter exceptions only in the manual traversal
  loop. When `plan.HasDirectValidation` is true, `Validator.TryValidateObject(...,
  validateAllProperties: true)` runs first and invokes property getters through
  `TypeDescriptor` without a guard. A model with, for example, a `[Required]` computed
  property whose getter throws therefore turns input validation into an unexpected 500 before
  the guarded traversal runs. The direct-validation path also stops before validating type-level
  attributes or `IValidatableObject` when a property fails.
- **Change:** cache type-level validation attributes and per-property validation attributes in
  the startup validation plan. At request time validate each annotated property after safely
  reading its value, and use `Validator.TryValidateValue` for property, type-level and
  `IValidatableObject` stages while preserving the framework's stop-after-first-failing-stage
  ordering. A throwing property getter skips only that property's attributes; other properties,
  type-level metadata and `IValidatableObject` still run according to the normal short-circuit
  rules.
- **Tests:** unit validation test with an invalid `[Required]` property alongside a throwing
  `[Required]` getter asserts the invalid property is still reported without an exception; an
  integration endpoint verifies the request returns 400 (not 500) and reports the invalid field.

---

## Documentation

`README.md` and `CLAUDE.md` are updated for the corrected route-conflict semantics.

## Implementation notes

- No public API is added, removed or changed.
- Validation metadata is cached in `ObjectValidationPlan`; no new request-path reflection or
  repeated attribute lookup is introduced.
- `dotnet build --configuration Release` must complete with zero warnings and
  `dotnet test --configuration Release` must pass on both target frameworks.
