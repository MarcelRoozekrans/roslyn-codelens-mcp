namespace RoslynCodeLens.Tools;

// What a node on a path does to the local's value. A full release (a disposal, return, store or
// hand-off whose result leaves) ends the path as released. A wrapper hand-off passes the value to
// a wrapper the method owns, so the path is transferred unless a full release follows. A write
// replaces the value, so a path that reaches one first has lost it.
internal enum PathMarkKind { FullRelease, WrapperHandOff, Write }
