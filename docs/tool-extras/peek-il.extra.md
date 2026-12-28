## Examples

**Disassemble a regular method:**
```
Use peek_il for JsonConvert.DeserializeObject
```

**Disassemble a constructor (use `.ctor`):**
```
Use peek_il for SqlOrderRepository..ctor
```

**Disassemble an explicit interface implementation (name it after the interface member):**
```
Use peek_il for System.Collections.Generic.List`1.System.Collections.IList.Add(System.Object)
```

**Choose the assembly, or one of its versions:**
```
Use peek_il for Contoso.Store.Load(int) with assembly=Contoso.Data
Use peek_il for Contoso.Store.Load(int) with assembly="Contoso.Data, Version=2.0.0.0"
```

The name can be the one a stack trace shows, the symbol `resolve_stack_trace` returns (`System.Collections.Generic.List<T>.System.Collections.IList.Add(object)`) or a documentation comment id (``M:System.Collections.Generic.List`1.System#Collections#IList#Add(System.Object)``). A name that fits several implementations fails with `AmbiguousMatch` and lists them.

For an ordinary method, a name without parameter types and type parameters returns the first overload.

A name with parameter types, or a documentation comment id, that fits a method in more than one referenced assembly fails with `AmbiguousMatch` and lists the assemblies. Pass one of them as `assembly`. It is the assembly that contains the method, so for an inherited method that of the base type. Without a version, `assembly` means the first referenced version that has the method; the response names the version that was read. For a loaded project, `assembly` means a compiled copy that another project references. The `Origin` of a result from another tool has the name and version to pass.

## When to use

Use `peek_il` when you need to understand what a closed-source method actually does — for example, to verify thread-safety, understand exception handling, or check whether a method has side effects not apparent from its signature.

## Notes

- Output is MSIL, not C#. For C# decompilation, use a tool like ILSpy or dnSpy directly.
- The assembly must be referenced by at least one project in the solution the call runs against: the active one, or the one named by `solution`.
- The IL is always from the build the solution was loaded with. When the DLL was replaced since and that build can no longer be read, the call fails and asks for `rebuild_solution`.

## See also

- [`inspect_external_assembly`](/tools/inspect-external-assembly) — browse the public API surface
- [External Assemblies](/external-assemblies) — conceptual overview
