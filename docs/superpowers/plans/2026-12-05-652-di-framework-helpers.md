# #652 DI framework helpers Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** `get_di_registrations` reports `AddDbContextPool`, `AddDbContextFactory`, `AddPooledDbContextFactory` and `AddTypedClient` registrations, and a short-name query finds generic services.

**Architecture:** All changes are in `DiRegistrationScanner`. The framework helper table grows, a framework call can produce several rows, and the lifetime reader takes a parameter name. `MatchesSymbol` strips generic arguments before the last-dot split.

**Tech Stack:** C#, Roslyn, xUnit.

**Spec:** `docs/superpowers/specs/2026-12-05-652-di-framework-helpers-design.md`

## Global Constraints

- Framework helpers count only when the bound method's containing namespace is `Microsoft.Extensions.DependencyInjection`. A user method of the same name registers nothing.
- A non-constant lifetime argument gives `(unresolved)`, never the default.
- A bare `AddHttpClient("name")` produces no row.
- Single-type forms name the service as their own implementation.
- `IDbContextFactory<T>` is `Microsoft.EntityFrameworkCore.IDbContextFactory<T>`.

## Review Focus

1. `AddDbContextFactory` with a non-constant `lifetime`: both rows read `(unresolved)`, not Singleton/Scoped. Test in Task 2.
2. A fully qualified query, e.g. `Microsoft.EntityFrameworkCore.IDbContextFactory<Demo.AppDbContext>`, still matches exactly. Test in Task 1.
3. A short query must not match a type argument: `AppDbContext` must not match the `IDbContextFactory<Demo.AppDbContext>` row by itself. The context row matches it. Test in Task 2: query `AppDbContext` on `AddPooledDbContextFactory` returns empty.
4. A generic whose argument itself contains dots and nested generics, e.g. `Demo.IRepo<System.Collections.Generic.List<Demo.Item>>`, matches `IRepo`. Test in Task 1.
5. A user-defined `AddTypedClient<T>` outside the DI namespace registers nothing. Test in Task 3.

---

### Task 1: Short-name matching ignores generic arguments

**Files:**
- Modify: `src/RoslynCodeLens/Analysis/DiRegistrationScanner.cs` (`MatchesSymbol`)
- Test: `tests/RoslynCodeLens.Tests/DiFrameworkRegistrationScannerTests.cs`

**Interfaces:**
- Produces: `MatchesSymbol(string fullName, string symbol)` keeps its signature. For a symbol without a dot, it compares against the simple name of `fullName` with everything from the first `<` removed.

- [ ] **Step 1: Write the failing tests.** Add `public interface IRepo<T> {}` and `public class Item {}` to `Types`.
  - `Generic_service_is_found_by_its_simple_name`: `Scan("s.AddSingleton<IRepo<Item>, ApiClient>();", "IRepo")`. The lifetime-method stub needs `AddSingleton<TService, TImpl>` in `FrameworkStub` if it is absent. Asserts a single row with `Service == "Demo.IRepo<Demo.Item>"`.
  - `Generic_service_with_nested_generic_argument_is_found_by_its_simple_name`: service `IRepo<System.Collections.Generic.List<Item>>`, query `IRepo`. Asserts a single row.
  - `Generic_service_is_found_by_its_fully_qualified_name`: query `"Demo.IRepo<Demo.Item>"`. Asserts a single row.
- [ ] **Step 2: Run** `dotnet test tests/RoslynCodeLens.Tests --filter FullyQualifiedName~DiFrameworkRegistrationScannerTests`. Expected: the two simple-name tests FAIL.
- [ ] **Step 3: Implement** the stripped comparison in `MatchesSymbol`.
- [ ] **Step 4: Run** the same filter, plus `--filter FullyQualifiedName~Di`. Expected: all PASS.
- [ ] **Step 5: Commit** `fix(get_di_registrations): find a generic service by its simple name`.

### Task 2: EF Core pool and factory helpers

**Files:**
- Modify: `src/RoslynCodeLens/Analysis/DiRegistrationScanner.cs`
- Test: `tests/RoslynCodeLens.Tests/DiFrameworkRegistrationScannerTests.cs`

**Interfaces:**
- Consumes: Task 1's `MatchesSymbol`.
- Produces: `DescribeFramework` returns `IReadOnlyList<(string Service, string Implementation, string Lifetime)>`, empty when the call registers no type. `Scan` adds every row that matches. `FrameworkLifetime` becomes `ReadLifetimeArgument(InvocationExpressionSyntax, SemanticModel, string parameterName, string fallback, CancellationToken) → string`, which returns the enum member name, `(unresolved)`, or `fallback` when there is no such parameter.

- [ ] **Step 1: Write the failing tests.** Extend `FrameworkStub`:
  - Add `namespace Microsoft.EntityFrameworkCore { public interface IDbContextFactory<T> {} }`.
  - In the DI namespace add `AddDbContextPool<T>(this IServiceCollection, Action<DbContextOptionsBuilder>? o = null, int poolSize = 1024)`, `AddDbContextPool<TService, TImpl>(…)`, `AddDbContextFactory<T>(this IServiceCollection, Action<DbContextOptionsBuilder>? o = null, ServiceLifetime lifetime = ServiceLifetime.Singleton)`, `AddDbContextFactory<T, TFactory>(… same …) where TFactory : Microsoft.EntityFrameworkCore.IDbContextFactory<T>` and `AddPooledDbContextFactory<T>(this IServiceCollection, Action<DbContextOptionsBuilder>? o = null, int poolSize = 1024)`.
  - Add `public class AppDbFactory : Microsoft.EntityFrameworkCore.IDbContextFactory<AppDbContext> {}` to `Types`.

  Tests (`F` = `Microsoft.EntityFrameworkCore.IDbContextFactory<Demo.AppDbContext>`):
  - `AddDbContextPool_registers_the_context_as_scoped`: query `AppDbContext`. One row `AppDbContext → AppDbContext`, Scoped.
  - `AddDbContextPool_two_types_registers_service_and_implementation`: `AddDbContextPool<IAppDb, AppDb>`, query `IAppDb`. One row with Service `Demo.IAppDb`, Implementation `Demo.AppDb`, Scoped.
  - `AddDbContextFactory_registers_the_factory_as_singleton_by_default`: query `IDbContextFactory`. One row `F → F`, Singleton.
  - `AddDbContextFactory_also_registers_the_context_as_scoped_by_default`: query `AppDbContext`. One row `AppDbContext`, Scoped.
  - `AddDbContextFactory_transient_lifetime_applies_to_factory_and_context`: `lifetime: ServiceLifetime.Transient`. Query `IDbContextFactory` gives Transient; query `AppDbContext` gives Transient.
  - `AddDbContextFactory_scoped_lifetime_applies_to_factory_and_context`: positional `(null, ServiceLifetime.Scoped)`. Both rows are Scoped.
  - `AddDbContextFactory_with_a_non_constant_lifetime_is_unresolved_on_both_rows`.
  - `AddDbContextFactory_two_types_names_the_factory_implementation`: `<AppDbContext, AppDbFactory>`, query `IDbContextFactory`. Implementation is `Demo.AppDbFactory`.
  - `AddPooledDbContextFactory_registers_only_the_factory_as_singleton`: query `IDbContextFactory` gives one row `F → F`, Singleton. Query `AppDbContext` gives empty.
- [ ] **Step 2: Run** the test-class filter. Expected: the new tests FAIL with empty results.
- [ ] **Step 3: Implement.** Add the three names to `FrameworkMethodNames`. Pool rows use fallback Scoped and no lifetime parameter. The factory row reads `lifetime` with fallback Singleton. The context row maps that value: Singleton→Scoped; Scoped, Transient and `(unresolved)` stay as they are. Existing `AddDbContext` keeps reading `contextLifetime`, fallback Scoped. `AddHttpClient` and `AddHostedService` keep their rows.
- [ ] **Step 4: Run** `dotnet test tests/RoslynCodeLens.Tests --filter "FullyQualifiedName~Di"`. Expected: all PASS, including the #646 tests.
- [ ] **Step 5: Commit** `fix(get_di_registrations): report AddDbContextPool and the DbContext factory helpers`.

### Task 3: AddTypedClient

**Files:**
- Modify: `src/RoslynCodeLens/Analysis/DiRegistrationScanner.cs`
- Test: `tests/RoslynCodeLens.Tests/DiFrameworkRegistrationScannerTests.cs`

**Interfaces:**
- Consumes: Task 2's `DescribeFramework` row list.

- [ ] **Step 1: Write the failing tests.** In the DI namespace stub add `AddTypedClient<TClient>(this IHttpClientBuilder b) where TClient : class` and `AddTypedClient<TClient, TImpl>(this IHttpClientBuilder b)`.
  - `Named_AddHttpClient_with_AddTypedClient_registers_the_client_as_transient`: `s.AddHttpClient("api").AddTypedClient<ApiClient>();`, query `ApiClient`. One row `ApiClient → ApiClient`, Transient.
  - `AddTypedClient_two_types_registers_service_and_implementation`: `<IApiClient, ApiClient>`. Service `Demo.IApiClient`, Implementation `Demo.ApiClient`, Transient.
  - `User_defined_AddTypedClient_registers_nothing`: an `OwnExtensions.AddTypedClient<T>(this IHttpClientBuilder b)` declared in `Demo` and called as `OwnExtensions.AddTypedClient<ApiClient>(s.AddHttpClient("api"))`. Asserts empty.
  - The existing `Non_generic_AddHttpClient_by_name_is_not_a_typed_registration` stays green.
- [ ] **Step 2: Run** the test-class filter. Expected: the first two FAIL.
- [ ] **Step 3: Implement.** Add `AddTypedClient` to `FrameworkMethodNames` with Transient rows, shaped like the typed `AddHttpClient` rows.
- [ ] **Step 4: Run** the `~Di` filter. Expected: all PASS.
- [ ] **Step 5: Commit** `fix(get_di_registrations): report AddTypedClient on a named HttpClient`.

### Task 4: Docs and full check

**Files:**
- Modify: the scanner's `FrameworkMethodNames` doc comment, and the test class summary, to list the new helpers.
- Modify: any user-facing tool docs that list the recognised helpers. Check with `grep -rn "AddHostedService" docs plugins README.md`.

- [ ] **Step 1:** Update the comments and docs found above.
- [ ] **Step 2: Run** `dotnet build -p:UseSharedCompilation=false` (0 warnings, 0 errors) and `dotnet test tests/RoslynCodeLens.Tests` (all pass; the test-guard hook may make you wait).
- [ ] **Step 3: Commit** `docs: list the DbContext pool/factory and typed client helpers`.
