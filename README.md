# Roslyn CodeLens MCP Server

[![MCP Toplist](https://mcptoplist.com/badge/io.github.MarcelRoozekrans%2Froslyn-codelens.svg)](https://mcptoplist.com/server/io.github.MarcelRoozekrans%2Froslyn-codelens)

[![NuGet](https://img.shields.io/nuget/v/RoslynCodeLens.Mcp?style=flat-square&logo=nuget&color=blue)](https://www.nuget.org/packages/RoslynCodeLens.Mcp)
[![NuGet Downloads](https://img.shields.io/nuget/dt/RoslynCodeLens.Mcp?style=flat-square&color=green)](https://www.nuget.org/packages/RoslynCodeLens.Mcp)
[![npm](https://img.shields.io/npm/v/roslyn-codelens-mcp?style=flat-square&logo=npm&color=cb3837)](https://www.npmjs.com/package/roslyn-codelens-mcp)
[![Build Status](https://img.shields.io/github/actions/workflow/status/MarcelRoozekrans/roslyn-codelens-mcp/ci.yml?branch=main&style=flat-square&logo=github)](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/actions)
[![codecov](https://codecov.io/gh/MarcelRoozekrans/roslyn-codelens-mcp/graph/badge.svg)](https://codecov.io/gh/MarcelRoozekrans/roslyn-codelens-mcp)
[![License](https://img.shields.io/github/license/MarcelRoozekrans/roslyn-codelens-mcp?style=flat-square)](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/blob/main/LICENSE)
[![Docs](https://img.shields.io/badge/docs-GitHub%20Pages-blue?style=flat-square)](https://marcelroozekrans.github.io/roslyn-codelens-mcp/)
[![GitHub Sponsors](https://img.shields.io/github/sponsors/MarcelRoozekrans?style=flat&logo=githubsponsors&color=ea4aaa&label=Sponsor)](https://github.com/sponsors/MarcelRoozekrans)

A Roslyn-based MCP server that gives AI agents deep semantic understanding of .NET codebases — type hierarchies, call graphs, DI registrations, diagnostics, refactoring, and more.

<a href="https://glama.ai/mcp/servers/MarcelRoozekrans/roslyn-codelens-mcp">
  <img width="380" height="200" src="https://glama.ai/mcp/servers/MarcelRoozekrans/roslyn-codelens-mcp/badge" alt="roslyn-codelens-mcp MCP server" />
</a>

<!-- mcp-name: io.github.MarcelRoozekrans/roslyn-codelens -->

---

## Hosted deployment

A hosted deployment is available on [Fronteir AI](https://fronteir.ai/mcp/marcelroozekrans-roslyn-codelens-mcp).

## Features

- **find_implementations** — Find all classes/structs implementing an interface or extending a class, or the members that implement or override a member such as `IWorker.Run`
- **find_callers** — Find every call site for a method, property, or constructor
- **find_event_subscribers** — Every += / -= site for an event symbol, with resolved handler and subscribe/unsubscribe tag
- **find_tests_for_symbol** — List xUnit/NUnit/MSTest methods that exercise a production symbol; opt-in transitive walk through helpers. Follows calls through the interface members a method implements and the base members it overrides, and marks those tests `viaDispatch: true`
- **get_test_summary** — Per-project inventory of test methods with framework, attribute kind, data-row count, location, and production symbols referenced
- **find_uncovered_symbols** — Public methods and properties no test transitively reaches; sorted by cyclomatic complexity for prioritization
- **generate_test_skeleton** — Emit a compilable test-class skeleton (as text) for a method or type. Auto-detects xUnit/NUnit/MSTest; surfaces constructor dependencies as TodoNotes; returns a suggested file path. Closes the loop with `find_uncovered_symbols`
- **get_type_hierarchy** — Walk base classes, interfaces, and derived types
- **get_di_registrations** — Scan for DI service registrations. Reads generic (`AddSingleton<IFoo, Foo>()`), single-generic, `typeof` pair and factory-lambda forms
- **get_instantiation_options** — "How do I construct this type?" in one call: constructors with full parameter detail, static factory methods declared anywhere in the solution (including on a separate factory type), DI registrations, and `required` members. Pass `fromProject` to learn whether *that* project can actually reach each option — it honours `InternalsVisibleTo`, so it answers "can my test project call this internal constructor?"
- **get_project_dependencies** — Get the project reference graph
- **get_symbol_context** — One-shot context dump for any type
- **get_public_api_surface** — Enumerate every public/protected type and member in production projects; flat, deterministically-sorted list suitable for API review or breaking-change baselines.
- **find_breaking_changes** — Diff the current API against a baseline JSON or DLL; report removed members, kind changes, and accessibility changes with Breaking/NonBreaking severity.
- **find_reflection_usage** — Detect dynamic/reflection-based usage
- **get_exception_flow** — What exceptions can escape a method: walks callees depth-bounded, propagates each throw up through every enclosing try/catch, and reports what still escapes with its propagation path; metadata callees contribute their documented exceptions
- **find_throw_sites** — Every place an exception type is thrown, optionally including derived types; rethrows flagged
- **find_catch_blocks** — Every catch for a type, optionally via base clauses; flags filtered, rethrowing, and empty (swallowing) handlers
- **find_references** — Find all references to any symbol (types, methods, properties, fields, events), each tagged with a kind (`read`, `write`, `readwrite`, `invocation`, `method_group`, `object_creation`, `cast`, `type_check`, `typeof`, `base_type`, `type_constraint`, `type_argument`, `declaration`, `attribute`, `nameof`, `xml_doc`) and reported per occurrence with a column; filter server-side with `kinds` (e.g. `["write","readwrite"]` for mutation sites)
- **go_to_definition** — Find the source file and line where a symbol is defined
- **get_method_source** — Full declaration source (XML docs, attributes, signature, body — original formatting) for one or many members by name in a single call: methods (all overloads), constructors, properties, indexers, fields, events; per-item statuses (`ok`/`notFound`/`ambiguous`/`metadata`/`unsupportedKind`) so a batch never fails wholesale
- **resolve_stack_trace** — Map a pasted .NET stack trace to file/line/symbol, undoing compiler name mangling (async/iterator state machines, lambdas, local functions, explicit interface implementations, generic arity); handles inner-exception chains, log-prefixed lines, and Demystifier traces
- **get_diagnostics** — List compiler errors, warnings, and Roslyn analyzer diagnostics
- **get_code_fixes** — Get available code fixes with structured text edits for any diagnostic
- **search_symbols** — Fuzzy workspace symbol search by name
- **get_nuget_dependencies** — List NuGet package references per project
- **find_attribute_usages** — Find types and members decorated with a specific attribute
- **find_obsolete_usage** — Every `[Obsolete]` call site grouped by deprecation message and severity, errors first; for planning migrations
- **find_circular_dependencies** — Detect cycles in project or namespace dependency graphs
- **check_architecture** — Enforce layering rules you supply (`forbid` and `allowOnly`) against the real semantic type graph rather than `using` directives; violations are grouped per boundary with a reference count and example sites
- **get_complexity_metrics** — Cyclomatic complexity, cognitive complexity and max nesting depth per member (methods, constructors, properties, indexers, operators). Cyclomatic counts paths and starts at 1; cognitive measures how hard the code is to follow and starts at 0. `metric` picks which one the threshold and sort use — cognitive is the better refactoring-priority signal, cyclomatic the better test-budget one
- **find_naming_violations** — Check .NET naming convention compliance. A file whose `.editorconfig` or global analyzer config in a project sets `dotnet_naming_rule.*` keys is checked in that project with those rules by Roslyn's own IDE1006 analyzer, and only those rules apply to it there (`source: "editorconfig"`); a rule with severity `silent` or `none` reports nothing. Every other file, and a linked file in a project that doesn't configure it, gets the built-in conventions (`source: "built-in"`): PascalCase types, methods and properties, camelCase parameters, `I`-prefixed interfaces, `_` for private instance fields and `s_`, `t_` or `_` for private static fields; constants, `extern` methods and compiler-named symbols such as the top-level-statements entry point are not checked
- **find_async_violations** — Sync-over-async, except a recognized read of the completed antecedent a `ContinueWith` continuation receives, and, apart from such a read, skipping a `.Result` or `GetResult()` read only when it recognizes a completion check on the same task and can show the task is not replaced before the read (a conservative match that does not track other threads, unsafe code, reflection, `Unsafe` or `MemoryMarshal`; a completion check never skips `.Wait()`); `async void` misuse, missing awaits, fire-and-forget tasks; per-violation report with severity
- **find_disposable_misuse** — `IDisposable`/`IAsyncDisposable` instances the method creates and does not wrap in `using`/`await using`, return, assign to a field by `=`, `Interlocked.Exchange` or a `CompareExchange` of the form `if (Interlocked.CompareExchange(ref _x, s, null) != null) s.Dispose();`, hand to a returned or stored delegate that disposes it or to one that disposes it on every path through it and that `List<T>.ForEach`, `Array.ForEach`, `Parallel.Invoke`, `Parallel.For` or `Parallel.ForEach` runs, or `Task.Run`, `Parallel.ForAsync`, `Parallel.ForEachAsync` or any of these with an `async` callback runs when the local is not written again, with the callback assumed to run even over an empty collection, or dispose on every path, following the value per path as it moves between locals, loop passes, tuples, arrays and collections in the method, and emptying a container only through a local that may still refer to it on that path, or one the search cannot follow, because it is written in a lambda or through a `ref`, or is past 64 such references; severity error, warning or info per violation. An explicit `Dispose()`, `?.Dispose()`, `DisposeAsync()` or `using (x)` counts only as a later statement of the same block or switch section, or of its `finally`, with no return, throw, jump or reassignment before it. When the method also hands the value on, a disposal counts on the paths that pass it, so `if (k) _s = s; else s.Dispose();` releases the value. A release inside a local function still follows the statement rule above. A value handed to a wrapper that is itself returned, stored or disposed is reported as `OwnershipTransferred` at info. A value created and assigned to an existing local, `s = new MemoryStream();` or an element of a tuple deconstruction, is judged on its own and reported at the assignment. For such a value a disposal counts on every path that passes it, in whatever block, so `if (k) s = Open(); s?.Dispose();` releases it; where the search cannot follow the paths, as when a lambda also writes the local, any release that may see the value counts. A lambda made before the assignment that disposes the local counts when every path to the assignment makes it. A call whose source shows that it returns its receiver, as `given.With(1)` on a builder, creates no value; a library method, or a virtual one that an override may replace, is trusted to do so only in `b = b.With(1)`. `s ??= Open()`, a tuple that a call returns, `(s, t) = OpenBoth();`, a write through a `ref` local and a fluent call on the local itself, `b = b.WithSize(1);`, are not judged. A hand-off releases the local only when every normal path from its declaration disposes, returns, stores or hands it on. A path that skips the hand-off, or overwrites the local first and is not ended by a throw that leaves the method, is reported as `DisposableNotDisposed` (warning). A `throw` or `throw;` that a `catch` in the same method may take goes on there, through each `finally` on the way, so `try { s = Open(); throw new IOException(); } catch (IOException) { }` is reported; an exception that leaves the method, one that a call throws, and one that a `catch` with a filter may take are not followed. The every-path rule applies only when the search can place every release on the method's control-flow graph; where it cannot, as for a release inside a local function, the source-order rule decides, so a hand-off on only some paths may still count. A call or conversion result kept in a local counts when that local's value leaves. Conditions are not correlated, so `if (k) _s = s; if (!k) s.Dispose();` is reported. Tasks are not reported, since a task needs no disposing. A value of a generic type parameter counts as disposable when one of its constraints does, such as `where T : IDisposable`, and as a task when one of them is a task. A discarded fluent call that returns its own receiver is not reported when its chain starts at a local, a parameter, `this`, a static field or property, or a field, property, indexer or array element read, at any depth, from one of those, with a getter or indexer trusted to return an existing value; for a compiled method that is assumed when it returns its receiver's type, so one that returns a new instance of that type is missed.
- **find_allocations** — Allocation audit for a hot path: the sites that allocate in a method and, transitively, the source methods it calls, by kind (object, array, boxing, closure, string, linq, materialize, enumeratorBoxing, asyncStateMachine, iterator, rangeCopy), each with the call chain from the root. Roots are a method, a namespace, type or file glob, or the members marked with an attribute such as `[HotPath]`. Sites on a throw path, such as an exception message, are counted but left out unless asked for. Compiled code is not entered and calls go to their declared target, not through virtual or interface dispatch; cached delegates, constant primitive span data, span collection expressions on the stack and `Array.Empty` are left out, following the compiler's lowering
- **find_large_classes** — Find oversized types by member or line count; a property, indexer or event counts once, with its accessors, and extension block members count toward their class
- **find_god_objects** — Types combining high size with high cross-namespace coupling; sharper signal than raw size for SRP violations
- **find_unused_symbols** — Dead code detection via reference analysis. Auto-filters test methods (xUnit/NUnit/MSTest/TUnit) and the TUnit hooks and data-source members they use, MCP tool entry points, source-generator output (a generated-code attribute, or declared only in generator output; output from .razor and .cshtml files is still checked), MEF-composed services, interop-laid-out fields, and BenchmarkDotNet entry points; filter counts surface in `summary.filteredOut`
- **get_project_health** — Composite audit aggregating 7 quality dimensions per project (complexity, large classes, naming, unused symbols, reflection, async violations, disposable misuse) with counts and top-N hotspots inline, one row per project, including a multi-targeted one
- **get_source_generators** — List source generators and their output per project
- **get_generated_code** — Inspect generated source code from source generators
- **inspect_external_assembly** — Browse types, members, and XML docs from closed-source NuGet packages and referenced assemblies, in the version you name when several are referenced
- **peek_il** — Decompile any method to ilasm-style IL bytecode from closed-source or generated assemblies; `assembly` chooses between assemblies that declare the same method
- **get_code_actions** — Discover available refactorings and fixes at any position (extract method, rename, inline variable, and more)
- **apply_code_action** — Execute any Roslyn refactoring by title, with preview mode (returns a diff before writing to disk); refuses to apply when the solution loaded degraded, unless `force` is true
- **rename_symbol** — Solution-wide safe rename of a type or member via Roslyn's Renamer, with preview mode, conflict reporting, and a freshness check against on-disk edits
- **change_signature** — Add, remove, and reorder the parameters of a method or constructor, a positional record's primary constructor included, and rewrite every call site; handles named/optional arguments, `params` and extension methods, reports the overrides and interface implementations it cascaded to, and warns about record properties, deconstructions and positional patterns the rewrite does not reach
- **list_solutions** — List all loaded solutions and which one is currently active
- **set_active_solution** — Switch the active solution by partial name (all subsequent tools operate on it)
- **load_solution** — Load an additional .sln/.slnx at runtime and make it the active solution; pass `activate: false` to load it without switching, or `include`/`rootProjects` to load only some projects. A new filter, or `wholeSolution: true` on a filtered load, replaces the loaded solution once the new one is ready
- **unload_solution** — Unload a loaded solution to free memory
- **rebuild_solution** — Force a full reload of the analyzed solution; a solution loaded with a project filter keeps it
- **start_background_task** — Queue a long-running tool (currently `rebuild_solution`) to run in the background; returns a `taskId` to poll
- **get_task_status** — Get the current status, result, or error of a background task by its `taskId`. Optional `waitSeconds` (default 0, capped at 50) waits on the server until the task finishes instead of polling
- **list_running_tasks** — List background tasks running or completed within the last 5 minutes
- **trust_solution** — Authorize a solution to run Roslyn analyzers (required before `get_diagnostics` with `includeAnalyzers: true`)
- **list_trusted_paths** — Inspect the persistent trust store + session-trusted solutions
- **revoke_trust** — Revoke a previously-granted trust for a solution path
- **analyze_data_flow** — Variable read/write/capture analysis within a statement range (declared, read, written, always assigned, captured, flows in/out)
- **analyze_control_flow** — Branch/loop reachability analysis within a statement range (start/end reachability, return statements, exit points)
- **analyze_change_impact** — Show all files, projects, and call sites affected by changing a symbol — combines find_references and find_callers
- **get_type_overview** — Compound tool: type context + hierarchy + file diagnostics in one call
- **analyze_method** — Compound tool: method signature + callers + outgoing calls in one call
- **get_overloads** — Every overload of a method/constructor (source + metadata) with full parameter and modifier detail in one call
- **get_extension_methods** — Every extension member applicable to a type — including arrays, nullables and tuples — from the solution and referenced assemblies (so LINQ shows up), using Roslyn's own applicability rules; covers C# 14 `extension` blocks including properties and static members
- **get_operators** — Every user-defined operator and conversion operator on a type (source + metadata) with kind, signature, parameters, and source location. Includes synthesized record equality and .NET 7+ checked variants
- **get_call_graph** — Transitive caller/callee graph for a method, depth-bounded with cycle detection. `expandDispatch: true` follows abstract, virtual and interface callees declared in source to their implementations and overrides in source, except those a call to that member can be shown not to run, such as an `IRepo<string>` implementation for a call on `IRepo<int>`; a call through `base` adds no `Dispatch` edges. It runs solution-wide searches, so it is slower on large solutions
- **get_file_overview** — Compound tool: types defined in a file + file-scoped diagnostics in one call

## Read-only tools

Every tool carries the MCP `readOnlyHint` annotation, so a client can approve lookups without asking and still prompt for changes. Six tools are not read-only:

- `rename_symbol`, `change_signature` and `apply_code_action` write source files when `preview` is false.
- `trust_solution` and `revoke_trust` change which solutions may run analyzers.
- `load_solution` opens a path the caller chooses, which runs that solution's MSBuild files and source generators.

Read-only means that the tool itself changes nothing outside the server's memory. It does not mean that no project code runs: any tool that compiles a loaded solution runs its source generators, and `rebuild_solution` also runs its MSBuild files again, see [SECURITY.md](SECURITY.md). Load only solutions you trust.

## Response shape

All list-returning tools wrap their results in a uniform envelope:

```json
{
  "items": [ ... ],
  "totalCount": 142,
  "truncated": false,
  "limit": 500,
  "summary": { ... }
}
```

When `truncated` is `true`, the items are the **top N by the tool's natural sort order** (severity-first, worst-first, by-project, etc.) — usually that's exactly what you want. Raise `limit` only if the missing tail items matter for the task.

Tools that include a `summary` aggregate today:

- `get_diagnostics` — `{ error, warning, info, hidden }` counts
- `find_references` — `{ status, byProject: { name: count }, byKind: { kind: count }, unreliable? }`
- `find_callers` — `{ status, byProject: { name: count }, unreliable? }`
- `find_implementations` — `{ status, unreliable? }`
- `find_attribute_usages` — `{ byProject: { name: count } }`
- `go_to_definition` — `{ unreliable }` when the load is degraded, otherwise `null`
- `search_symbols` — `{ byKind: {...}, unreliable? }`
- `find_reflection_usage` — `{ byKind: {...} }`
- `find_unused_symbols` — `{ byKind, filteredOut: { testMethod, testContainer, mcpTool, generated, composition, interop, benchmark } }`
- `find_naming_violations` — `{ byRule: {...}, bySource: { editorconfig, built-in } }`
- `get_complexity_metrics` — `{ max, avg, overThreshold, maxCognitive }` (the first three describe the selected `metric`)

For `find_references`, `find_callers` and `find_implementations`, `status` is `notFound` when the name resolves to no symbol (for `find_callers` no method, for `find_implementations` no type or member), and `ok` otherwise, so an empty `ok` result means the symbol exists and nothing matched: no usages of the requested `kinds`, no callers, or no implementing or derived types or members. When the solution loaded degraded, for example with a project that is not restored, or its last reload failed, their summaries add `unreliable: { reason, loadDiagnostics }`, as those of `get_diagnostics`, `go_to_definition` and `search_symbols` do: results may be incomplete or out of date, and each load diagnostic names its cause and fix. `get_type_hierarchy`, `get_symbol_context` and `get_type_overview` have no summary and carry `unreliable` as a field of their result, or in the `details` of a `SymbolNotFound` error. The other lookups do not carry it, so check `list_solutions` before you rely on them. `list_solutions` lists the same `loadDiagnostics` per solution. `find_references`, `find_callers` and `find_implementations` also accept a parameter list to select one overload: `Printer.Print(int)`, `Demo.Printer.Print(System.Int32)`, or a documentation id such as `M:Demo.Printer.Print(System.Int32)`. A qualified parameter type such as `A.Item` selects only the overload whose type ends in it, and a simple name such as `Item` selects every overload with a parameter type of that name; a parameter written without `ref`, `out` or `in` means the by-value overload when one exists; when the overloads it matches differ only in ref kinds and none takes it by value, the call fails with `AmbiguousMatch`. For a member such as `IWorker.Run`, `find_implementations` returns the implementing members, explicit implementations and overrides included; a name such as `Derived.Run` also finds a member that `Derived` inherits. Types and members in compiled assemblies come after those of the solution. When projects reference several versions of an assembly, each version that has an implementation gives a row with that version in its `origin`. When a project references an older compiled build of another project in the solution, the types in that build are not searched, only the current source is. A type in the solution that inherits its implementation from such a build does report it, at the current declaration, or as a compiled member when the source no longer declares it with the same signature and type. A type that the source no longer declares at all is still found in such a build.

A call with an argument name the tool does not define fails with `InvalidArgument` naming that argument (and suggesting the defined name when only the case differs), and every input schema sets `"additionalProperties": false`.

Every tool with a `project` filter reads it the same way: the full project name, ignoring case. The name of a multi-targeted project, `Lib`, covers all its target frameworks, and `Lib(net8.0)` selects one of them; `get_project_health` reports the whole project for either. For `Lib`, or without a filter, `find_unused_symbols`, `find_large_classes`, `find_god_objects`, `find_naming_violations` and `get_complexity_metrics` check the code as every framework compiles it, `#if` blocks included, and list a finding that several frameworks share once. When a member or type differs per framework, `get_complexity_metrics`, `find_large_classes` and `find_god_objects` give one row, with the numbers and name of the framework where it is largest. `find_disposable_misuse`, `find_async_violations`, `find_catch_blocks` and `find_throw_sites` have no filter. When a place in a file with `#if` differs per framework, `find_disposable_misuse` and `find_async_violations` report the findings of the framework with the most severe one there, which can be several, and `find_catch_blocks` shows the handler that swallows the exception. `find_attribute_usages` and `find_reflection_usage` have no filter either: they too check every framework's code and list what several frameworks share once, and `find_reflection_usage` lists a call once per version when `#if` gives it another argument or receiver. `find_disposable_misuse`, `find_async_violations`, `find_catch_blocks`, `find_throw_sites`, `find_reflection_usage` and `get_complexity_metrics` read a file without `#if` once, for one framework (`find_reflection_usage` once per project), so a difference that comes from elsewhere, such as a global alias per framework, does not show. Part of a name matches nothing. A filter that names no project fails with `InvalidArgument`, with the project names in `details.availableProjects`. A tool that skips test projects returns no items for one, and `get_test_summary` returns none for a production project. `get_project_dependencies` also accepts a `.csproj` file name or full path.

Single-object tools (`get_type_overview`, `get_symbol_context`, `apply_code_action`, etc.) return their bespoke shape directly — the envelope only wraps list-returning tools.

## Error responses

When a tool can't proceed (symbol not resolved, solution not trusted, file not found, ambiguous match, etc.), the response is an `isError: true` content block carrying a structured JSON body:

```json
{
  "code": "SolutionNotTrusted",
  "message": "Solution 'Foo.sln' is not trusted for analyzer execution. ...",
  "details": { "solutionPath": "C:\\Foo.sln" }
}
```

Error codes (switch on `code` to handle each):

- `SymbolNotFound` — type / method / property could not be resolved.
- `SolutionNotTrusted` — `get_diagnostics` or `get_code_fixes` requested analyzers but the solution hasn't been authorized via `trust_solution`.
- `AmbiguousMatch` — `set_active_solution`, `unload_solution` or a tool's `solution` argument matched multiple solutions, or the `project` of `get_project_dependencies` matched multiple project files; `details.matches` lists them.
- `FileNotFound` — file path or baseline doesn't exist (or isn't in any loaded project).
- `ProjectNotFound` — the name given to `set_active_solution`, `unload_solution` or a tool's `solution` argument didn't match any loaded solution.
- `InvalidArgument` — caller-supplied input was malformed, unsupported, or out of range.
- `Internal` — unexpected error not modeled above; `message` carries the underlying exception text.

**Cancellation:** the MCP framework's native cancellation is honored. Cancelling a `tools/call` request mid-flight terminates the operation; long-running tools (`get_diagnostics` with analyzers, `get_code_actions`, `apply_code_action`, `get_code_fixes`) check the token at hot-loop boundaries.

## External Assemblies

Metadata-origin symbols (from NuGet packages and referenced assemblies) are first-class citizens:

- **Tier 1 — Navigation** (`find_references`, `find_callers`, `find_implementations`): Accepts closed-source type and member names. Resolves them from assembly metadata and reports all source-level usage sites.
- **Tier 2 — Inspection** (`inspect_external_assembly`): Browse namespaces, types, members, and XML doc comments from any referenced assembly without decompiling.
- **Tier 3 — IL** (`peek_il`): Decompile a specific method to annotated ilasm-style IL using ICSharpCode.Decompiler — useful for understanding the internals of NuGet libraries.

Location-returning results include an `Origin` field (`source` or `metadata`) and an `IsGenerated` flag to distinguish hand-written code from closed-source or generated output.

## Runtime configuration

- `ROSLYN_CODELENS_OPEN_PROJECT_TIMEOUT_SECONDS` — per-project MSBuild load timeout (default `300`). When a project exceeds this duration during workspace open, it's recorded as a `SkippedProjects` entry with `kind: "Timeout"` and the rest of the solution still loads. Useful when a legacy or malformed project wedges the `BuildHost-net472` subprocess.

## Security: Trust Model

`get_diagnostics` and `get_code_fixes` can load Roslyn analyzers — DLLs that execute in-process. To prevent untrusted analyzers from running automatically, this server uses a VS/Rider-style trust model:

- **Solutions passed on the CLI at startup** are auto-trusted for the current session.
- **Other solutions** must be explicitly trusted via the `trust_solution` MCP tool.
- **Analyzer DLLs** must come from the user's NuGet global packages folder, the dotnet SDK install dir, or the solution's own `bin`/`obj`. Other paths are skipped.

Use the `list_trusted_paths` and `revoke_trust` tools to inspect and manage trust state. Persistent trust is stored at `%APPDATA%\roslyn-codelens\trust.json`.

See [SECURITY.md](SECURITY.md) for the full threat model.

## Quick Start

### npx (any MCP client)

```json
{
  "mcpServers": {
    "roslyn-codelens": {
      "type": "stdio",
      "command": "npx",
      "args": ["-y", "roslyn-codelens-mcp"]
    }
  }
}
```

The npm package ships no server code — it is a launcher that installs the `RoslynCodeLens.Mcp`
.NET global tool at a matching version and execs it, so the **.NET 10 or 11 SDK must be on `PATH`**.
Subsequent starts skip the install entirely and work offline.

### VS Code / Visual Studio (via dnx)

Add to your MCP settings (`.vscode/mcp.json` or VS settings):

```json
{
  "servers": {
    "roslyn-codelens": {
      "type": "stdio",
      "command": "dnx",
      "args": ["RoslynCodeLens.Mcp", "--yes"]
    }
  }
}
```

### Claude Code Plugin

```bash
claude install gh:MarcelRoozekrans/roslyn-codelens-mcp
```

The plugin needs only the .NET 10 or 11 SDK: it runs the server through `dnx`, pinned to the
plugin's version, so there is no global tool to install or keep up to date.

### .NET Global Tool

```bash
dotnet tool install -g RoslynCodeLens.Mcp
```

Then add to your MCP client config:

```json
{
  "mcpServers": {
    "roslyn-codelens": {
      "command": "roslyn-codelens-mcp",
      "args": [],
      "transport": "stdio"
    }
  }
}
```

### Docker

Runs without a .NET SDK on the host; the solution is bind-mounted at `/workspace`.

```bash
docker build -t roslyn-codelens-mcp .
docker run -i --rm -v "$PWD:/workspace" roslyn-codelens-mcp
```

The mounted solution must be restored for `MSBuildWorkspace` to resolve its
references, and tool output reports container paths rather than host paths — see
[docs/site/docs/getting-started/docker.md](docs/site/docs/getting-started/docker.md).

## Usage

The server automatically discovers `.sln` files by walking up from the current directory. You can also pass one or more solution paths directly:

```bash
# Single solution
roslyn-codelens-mcp /path/to/MySolution.sln

# Multiple solutions — switch between them with set_active_solution
roslyn-codelens-mcp /path/to/A.sln /path/to/B.sln
```

When multiple solutions are loaded, use `list_solutions` to see what's available and `set_active_solution("B")` to switch context. The first path is active by default.

### Parallel agents on one server

The active solution is shared by every caller. When several agents use one server, each on its own
solution, pass `solution` on each call instead of switching. Every tool that works on a solution
accepts it. It is matched by absolute path first, then by exact file name, then by a case-insensitive
substring, the same way `set_active_solution` matches. An absolute path to a `.sln` or `.slnx` file only
matches that file; on Linux its case counts. A name that matches nothing fails with
`ProjectNotFound`, and a name that matches several fails with `AmbiguousMatch`. Neither falls back
to the active solution.

```
load_solution(path: "/repos/orders/Orders.sln", activate: false)
find_callers(symbol: "OrderService.Submit", solution: "Orders.sln")
```

`load_solution` with `activate: false` loads a solution without changing the active one. If no
solution is active yet, it becomes active anyway.

### HTTP transport

By default the server speaks stdio. Pass `--http` to expose the same tools over
[streamable HTTP](https://modelcontextprotocol.io/docs/concepts/transports) instead — useful for
one long-lived server (warm Roslyn workspace, no per-client startup cost) shared by several
local MCP clients:

```bash
roslyn-codelens-mcp /path/to/MySolution.sln --http            # http://127.0.0.1:3001
roslyn-codelens-mcp /path/to/MySolution.sln --http --port 8080
```

```json
{
  "mcpServers": {
    "roslyn-codelens": {
      "type": "http",
      "url": "http://127.0.0.1:3001"
    }
  }
}
```

The HTTP endpoint binds to `127.0.0.1` only and is intended for **single-user, local use**: all
connected clients share the same solution state (`set_active_solution` affects everyone; pass
`solution` per call to avoid that, see [Parallel agents on one server](#parallel-agents-on-one-server)), and
there is no authentication. `--host` can widen the binding, but the server will warn — its tools
can read and modify source files, so only do this on networks you fully trust.

### Restricting the tool set

Pass `--tools` with a comma-separated list of tool names to register only those tools. The others
are not listed by `tools/list` and cannot be called. This keeps the tool descriptions an agent has
to load small, and it keeps tools such as the refactoring tools away from agents that should only
navigate. Unlike the tool picker of an MCP client, the restriction travels with the server
configuration. The option may be repeated; an unknown name stops the server with an error.

```json
{
  "mcpServers": {
    "roslyn-codelens": {
      "command": "roslyn-codelens-mcp",
      "args": ["/path/to/MySolution.sln", "--tools", "find_references,find_callers,go_to_definition"]
    }
  }
}
```

## Performance

Type lookups use pre-built reverse inheritance maps for O(1) access. The member and attribute indexes are built the first time a tool needs them after a load or an edit. After a full reload, for example when a file was added, the memory of the previous solution goes back to the operating system once nothing has run for 10 seconds: no tool call, background task or compilation after a load. That collection pauses the server, on a large solution for a few seconds. Benchmarked on an i9-12900HK with .NET 10.0.7:

| Tool | Latency | Memory |
|------|--------:|-------:|
| `go_to_definition` | 2.1 µs | 576 B |
| `find_implementations` | 2.5 µs | 720 B |
| `get_project_dependencies` | 2.8 µs | 1.5 KB |
| `get_type_hierarchy` | 3.5 µs | 1.3 KB |
| `find_circular_dependencies` | 3.7 µs | 2.7 KB |
| `get_symbol_context` | 4.1 µs | 1.0 KB |
| `get_source_generators` | 16 µs | 23 KB |
| `analyze_data_flow` | 19 µs | 1.6 KB |
| `find_attribute_usages` | 72 µs | 904 B |
| `get_generated_code` | 78 µs | 24 KB |
| `analyze_control_flow` | 115 µs | 14 KB |
| `inspect_external_assembly` (summary) | 159 µs | 35 KB |
| `find_large_classes` | 265 µs | 3.5 KB |
| `get_di_registrations` | 478 µs | 16 KB |
| `inspect_external_assembly` (namespace) | 564 µs | 259 KB |
| `find_reflection_usage` | 705 µs | 19 KB |
| `get_complexity_metrics` | 781 µs | 25 KB |
| `get_code_actions` | 792 µs | 54 KB |
| `get_file_overview` | 797 µs | 101 KB |
| `get_diagnostics` | 822 µs | 99 KB |
| `get_nuget_dependencies` | 849 µs | 48 KB |
| `get_public_api_surface` | 885 µs | 247 KB |
| `get_type_overview` | 1.1 ms | 104 KB |
| `peek_il` | 1.1 ms | 34 KB |
| `find_disposable_misuse` | 3.5 ms | 286 KB |
| `find_uncovered_symbols` | 3.8 ms | 224 KB |
| `search_symbols` | 3.9 ms | 557 KB |
| `analyze_method` | 5.8 ms | 333 KB |
| `find_async_violations` | 7.0 ms | 335 KB |
| `find_tests_for_symbol` (direct) | 8.4 ms | 396 KB |
| `find_callers` | 10 ms | 337 KB |
| `find_tests_for_symbol` (transitive) | 12 ms | 399 KB |
| `find_naming_violations` | 15 ms | 788 KB |
| `find_unused_symbols` | 23 ms | 1.0 MB |
| `find_references` | 28 ms | 1013 KB |
| `analyze_change_impact` | 33 ms | 1.3 MB |
| Solution loading (one-time) | ~4.1 s | 16 MB |

## Hot Reload

The server watches `.cs`, `.csproj`, `.props`, and `.targets` files for changes. When a change is detected, affected projects are lazily re-compiled on the next tool query — only stale projects and their downstream dependents are re-compiled, not the full solution. A query sent right after a save includes that save, once the operating system has reported it to the server; that report can take a moment. A save made while the solution loads counts too: the first query after the load includes it. A query that arrives while another one is re-compiling answers from the state before the save.

Other files that analyzers read are not watched: `.editorconfig` and an analyzer's AdditionalFiles, such as `BannedSymbols.txt` and `PublicAPI.*.txt`. After editing one, call `rebuild_solution` before `get_diagnostics` or `get_code_fixes`.

If the host has no file-watch handle left, for example when the Linux inotify limit on instances (`fs.inotify.max_user_instances`) or on watches (`fs.inotify.max_user_watches`) is reached, the solution stays loaded, but not all of its files are watched. `load_solution` and `list_solutions` then report a `fileWatchWarning`, and an edit on disk may be picked up only after `rebuild_solution`. To get automatic reloading back, raise the limit and call `rebuild_solution`, which starts the watchers again.

When so many files change at once that the operating system drops some of the events, the next query reloads the whole solution.

Location-returning tools include an `IsGenerated` flag to distinguish source-generator output from hand-written code.

## Requirements

- .NET 10 or 11 SDK
- A .NET solution with compilable projects

## Project compatibility

The server analyses every project that MSBuildWorkspace can load under the .NET SDK runtime.

**SDK-style projects** (`<Project Sdk="...">`) can target any .NET version, including `net48`, `net8.0`, and `net10.0`.

**Legacy non-SDK-style .NET Framework projects** are attempted during a full solution load on Windows. Install Visual Studio or Visual Studio Build Tools with MSBuild and the project's .NET Framework targeting pack.

Legacy projects are skipped on other platforms, during filtered loads, and when the full solution load falls back to per-project loading. Projects MSBuild cannot load are reported in `list_solutions` under `SkippedProjects` and summarised by `load_solution`.

## Development

```bash
dotnet build
dotnet test
dotnet run --project benchmarks/RoslynCodeLens.Benchmarks -c Release
```

## Third-party licenses

- [ICSharpCode.Decompiler](https://github.com/icsharpcode/ILSpy) — MIT license (v8+). Used for IL disassembly in the `peek_il` tool.

## Family

Roslyn CodeLens MCP is part of a small family of .NET projects for AI work:

- [AI.Sentinel](https://marcelroozekrans.github.io/AI.Sentinel/): Security monitoring middleware for `IChatClient`: prompt injection, hallucination and PII detection with an audit trail.
- [Minos.NET](https://marcelroozekrans.github.io/Minos.NET): Typed, source-generated decision questions with calibrated answers.
- [Rag.NET](https://marcelroozekrans.github.io/Rag.NET/): A modular retrieval-augmented generation pipeline on Microsoft.Extensions.AI.
- [MemoryLens MCP](https://github.com/MarcelRoozekrans/memorylens-mcp): On-demand .NET memory profiling with AI-actionable fixes over MCP.

## Built on ZeroAlloc

Roslyn CodeLens MCP uses these [ZeroAlloc](https://zeroalloc.net) libraries, which are source generators and analyzers with no reflection at runtime:

- [ZeroAlloc.Analyzers](https://analyzers.zeroalloc.net)

## License

MIT
