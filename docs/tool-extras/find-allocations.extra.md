## Kinds

- `object`: `new` of a class, an anonymous object, `new T()`, a record `with`, an expression tree.
- `array`: `new T[]`, a `params` array with arguments, a collection expression.
- `boxing`: a value type converted to `object` or an interface; calling a method of `object`, `ValueType` or `Enum` on a struct that doesn't override it, `base` calls included; a delegate from a struct's instance method.
- `closure`: a lambda that captures a local, a parameter or `this`; a delegate from an instance method group, a non-static local function, an extension method bound to a receiver such as `Func<int> f = s.Ext;`, or `new D(M)`.
- `string`: concatenation, and string interpolation not bound to a handler.
- `linq`: `System.Linq.Enumerable` calls other than `Empty` and `AsEnumerable`, which may allocate.
- `materialize`: `ToArray`, `ToList`, `ToDictionary`, `ToHashSet`, `ToLookup`.
- `enumeratorBoxing`: `foreach` whose `GetEnumerator` returns an interface.
- `asyncStateMachine`: async methods, lambdas and local functions, whatever they return. The state machine is boxed on the first `await` that doesn't complete synchronously, so they may allocate.
- `iterator`: `yield` methods.
- `rangeCopy`: `a[1..]` on an array or string, or a `Slice` from compiled code other than the core library's `Span`, `Memory` or `ArraySegment`.

## Left out where the compiler emits no allocation

- an empty `params` array, which becomes `Array.Empty`;
- constant `byte`, `sbyte` or `bool` data assigned to a `ReadOnlySpan`, and other primitive or enum constants when `RuntimeHelpers.CreateSpan` exists;
- a `Span` or `ReadOnlySpan` collection expression without spreads when the runtime has inline arrays, a `ReadOnlySpan` one of such constants, and an empty one;
- an empty collection expression for an array or a read-only interface;
- a lambda that captures nothing, outside a static constructor and a generic local function;
- a static method group from C# 11, outside a static constructor;
- `foreach` over an array or a string, or directly over a call to a non-virtual source iterator method or to a LINQ operator returning `IEnumerable<T>` other than `AsEnumerable`, `Cast`, `OfType`, `Concat`, `GroupBy` and `DefaultIfEmpty`, which is its own first enumerator;
- a value-type operand of string concatenation whose type overrides `ToString`.

## Throw paths

A site is on a throw path when it is inside a `throw`, a `catch`, an argument of a `[DoesNotReturn]` call, or a block that ends in a throw and has no `return`, `break`, `continue`, `goto` or loop in it. This is decided within the innermost lambda or local function, which runs where it is invoked.

The whole body is on a throw path for:

- a source method whose every call is at such a site;
- a local function that is never converted to a delegate, is called at least once, and whose every call other than a direct recursive one is at such a site or directly in the cold local function that declares it;
- a `[DoesNotReturn]` method reached as a callee, not as a root. A `[DoesNotReturn]` local function follows its calls like any local function.

Calls are counted within `maxDepth`: a method reached normally only beyond it, and on a throw path within it, is on a throw path.

These sites are left out and counted in `throwPathSitesOmitted` unless `includeThrowPaths` is true, which reports them with `inThrowPath` set.

A closure or expression tree that captures a local or parameter is not put on a throw path by its own position, because its frame is allocated where that variable's scope begins. Neither is an async lambda's state machine or a method group's target, which runs where its delegate is invoked. Inside a source method, not a local function, that runs only on throw paths, they are, as is every lambda and local function in it, although its delegate may run later.

## Limits

- Compiled code (BCL, NuGet) is not entered, so allocations inside `string.Format`, `List.Add` or `ToString` calls are not seen.
- Calls and method groups are followed to their declared target, not through interface, virtual or delegate dispatch. Function pointers are not followed.
- With target frameworks that share an assembly name, a symbol is looked up in one of them and reached in the others through the files of its type that they also compile.
- `Dispose` of a `using`, static constructors and compiler-generated record members are not followed.
- An implicit `base()` call takes the accessible base constructors that need no argument and keeps those with the highest overload resolution priority among them when the derived type's project is C# 13 or later. It follows the parameterless one; without one, a candidate that applies in its normal form wins over a `params` one, and each candidate left is followed.
- Boxing by a type pattern such as `x is IFoo f` is not reported.
- An interpolated string converted to `FormattableString` or `IFormattable`, or built by `string.Format` where `DefaultInterpolatedStringHandler` is missing, as on `netstandard2.0`, also boxes its value-type holes. Only the string is reported.
- `foreach` directly over `Take`, or over `Skip` or `SkipLast` with a count of 0, is not reported, although on an iterator that was already enumerated `GetEnumerator` clones it.

Reported although they may not allocate per call: a constant array the compiler caches in a static field, such as a `ReadOnlySpan` of strings; `foreach` over an iterator property or an `OrderBy`; an empty collection expression through a collection builder such as `ImmutableArray`.

The rules follow the Roslyn compiler's lowering. JIT optimizations such as box elision are not modeled.
