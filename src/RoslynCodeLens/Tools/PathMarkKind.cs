namespace RoslynCodeLens.Tools;

// What a node on a path does with the value. A full release (a disposal, return, store or
// hand-off whose result leaves) through places that hold the value ends the path as released,
// unless one of them holds a wrapper of it, which hands the wrapper on and marks the path as
// transferred. A wrapper hand-off passes the value to a wrapper the method owns, so the path is
// transferred unless a full release follows. A Set makes a place hold the value exactly when
// every place it is filled from does, as `var t = s;` or `var items = new[] { s };`. A Clear makes
// a place stop holding it, as any other write to its local or a change that empties a
// container, `Array.Clear(items)`. A Refer changes which locals and objects refer to which
// objects, see ReferenceChange.
internal enum PathMarkKind { FullRelease, WrapperHandOff, Set, Clear, Refer }
