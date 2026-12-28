## Examples

**Survey an assembly's namespaces:**
```
Use inspect_external_assembly for Microsoft.Extensions.DependencyInjection.Abstractions
```

**Browse types in a namespace:**
```
Use inspect_external_assembly for Microsoft.Extensions.DependencyInjection.Abstractions with mode=namespace and namespaceFilter=Microsoft.Extensions.DependencyInjection
```

**Choose a version, when projects reference several:**
```
Use inspect_external_assembly for "Newtonsoft.Json, Version=13.0.0.0"
```

Without a version, the first referenced one is inspected; the response names it. The version is the assembly's, which can differ from the package's. A version that is not referenced fails and lists those that are.

## See also

- [External Assemblies](/external-assemblies) — conceptual overview of origin tracking
- [`get_nuget_dependencies`](/tools/get-nuget-dependencies) — list available assembly names
