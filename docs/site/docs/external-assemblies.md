---
title: External Assemblies
---

# External Assemblies

`roslyn-codelens-mcp` can analyse assemblies referenced by your solution — including closed-source NuGet packages.

## How origin tracking works

Every resolved symbol carries a `SymbolOrigin` that classifies where it comes from:

| Kind | Meaning |
|------|---------|
| `source` | Defined in a `.cs` file in the loaded solution |
| `metadata` | From a referenced compiled DLL |

## Tier 1: Cross-assembly navigation

`find_references`, `find_callers`, and `find_implementations` all accept metadata symbol names. Calling `find_callers` for `ILogger.LogInformation` returns all places in your source that call it — even though `ILogger` lives in a NuGet package.

Resolution uses `GetTypeByMetadataName` — the same Roslyn API that Visual Studio uses for "Go to Definition" on external types.

## Tier 2: Assembly inspection

`inspect_external_assembly` lets you browse the public API surface of any referenced assembly:

- **`mode=summary`** — namespace tree with type counts. Use this to discover what's available.
- **`mode=namespace`** — full type listings with members for a given namespace.

To find available assembly names, call `get_nuget_dependencies`.

## Tier 3: IL disassembly

`peek_il` disassembles a specific method to MSIL using [ICSharpCode.Decompiler](https://github.com/icsharpcode/ILSpy) (MIT license). Useful for understanding non-obvious behavior in third-party code.

When a method name with parameter types, or a documentation comment id, fits several referenced assemblies, the call fails and lists them; pass one as `assembly`. For an ordinary method, a name without parameter types and type parameters returns the first overload. The name of an explicit interface implementation that fits several fails and lists them.

The IL is always from the build the solution was loaded with. When a DLL was replaced since and that build can no longer be read, the call fails and asks for `rebuild_solution`.

## Which assembly name to use?

Use the NuGet package name without the version, e.g. `Newtonsoft.Json`. When projects reference several versions of an assembly, `inspect_external_assembly` and the `assembly` argument of `peek_il` also accept `Newtonsoft.Json, Version=13.0.0.0`, with the version of the assembly, not of the package. To see all available names:

```
Use get_nuget_dependencies
```
