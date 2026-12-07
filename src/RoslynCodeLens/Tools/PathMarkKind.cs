namespace RoslynCodeLens.Tools;

// What a node on a path does to the local's value. A full release (a disposal, return, store or
// hand-off whose result leaves) ends the path as released. A wrapper hand-off passes the value to
// a wrapper the method owns, so the path is transferred unless a full release follows. A write
// replaces the value, so a path that reaches one first has lost it. A self-wrap, `s = new X(s)`,
// keeps the value inside the local, so it releases nothing and loses nothing; it only makes the
// local non-null, which matters on a path that has already lost the value to a null write. A drop
// removes the value from a container, `items.Clear()`, so after it the marks folded in through
// that container no longer count, while the local's own marks still do.
internal enum PathMarkKind { FullRelease, WrapperHandOff, Write, SelfWrap, Drop }
