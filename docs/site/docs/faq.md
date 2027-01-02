---
title: FAQ
---

# FAQ

## Why not just grep the source files?

Grep finds text patterns. `roslyn-codelens-mcp` understands semantic structure — types, interfaces, inheritance, call graphs, DI registrations. Grep on `IGreeter` misses implementations that store the service under a different variable name, and can't answer "what calls this method" or "what implements this interface."

## Does it support multiple solutions?

Yes. Use `list_solutions`, `set_active_solution`, `load_solution`, and `unload_solution` to manage multiple solutions. Only one is active at a time. Every tool that works on a solution also takes an optional `solution` argument, so several agents sharing one server can each target their own solution without switching the active one.

## How does hot reload work?

The server runs a `FileChangeTracker` that watches for file system changes. Saving a `.cs` file updates the Roslyn workspace automatically — no `sync_documents` call needed.

On Linux the watcher needs inotify instances, and watches for every folder under the solution, five per folder on .NET 10. When either runs out (`fs.inotify.max_user_instances`, 128 by default, or `fs.inotify.max_user_watches`), the solution stays loaded, but an edit may only be picked up after `rebuild_solution`. A synchronous `load_solution` adds a warning to its result text, while `list_solutions` and a background `load_solution` return it in a `fileWatchWarning` field. To get automatic reloading back, raise the limit that the warning names, for example with `sysctl fs.inotify.max_user_instances=512`, and call `rebuild_solution`, which starts the watchers again.

## Why does `find_references` return nothing for an external type?

The package must be referenced by at least one project in the loaded solution. Call `get_nuget_dependencies` to check, then make sure the assembly name matches exactly.

## How fast is it?

Solution load takes 5–30 seconds (once at startup). After that, most calls run in under 1ms–3ms. Heavier operations:

| Tool | Typical latency |
|------|----------------|
| `find_naming_violations` | ~8ms |
| `find_references` | ~3ms |
| `analyze_change_impact` | ~4ms |
| `search_symbols` | ~1.4ms |

Full benchmark results are in the [repository](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/tree/main/benchmarks).

## What .NET versions are supported?

The server targets .NET 10 and .NET 11. SDK-style projects (`<Project Sdk="...">`) can target any .NET version, including .NET Framework.

## Are legacy (non-SDK-style) .NET Framework projects supported?

Yes, during a full solution load on Windows with Visual Studio MSBuild and the project's .NET Framework targeting pack. Call `load_solution` with just the solution path. If the solution is already loaded with a filter, add `wholeSolution: true`.

Filtered loads, per-project fallback loads, and loads on other platforms skip legacy projects. Check `list_solutions` for the skipped projects and their reasons.

## Why does the server say a project is not restored?

An SDK-style project without a `project.assets.json` loads without its package references, so lookups can miss results. The load is then degraded: `list_solutions` and the lookup summaries name the project, and `rename_symbol` and `change_signature` refuse to write unless you pass `force=true`. This applies to projects without package references too. Run `dotnet restore`, then call `rebuild_solution`.

## Why is `list_solutions` showing `SkippedProjects` for my solution?

Those are projects that couldn't be loaded by MSBuildWorkspace. Each entry tells you the reason — typically `Legacy` (non-SDK-style) or `Missing` (referenced from the `.sln` but the file doesn't exist on disk). All other projects in the solution loaded normally and can be queried by any tool.
