namespace RoslynCodeLens.Models;

public enum CallGraphEdgeKind
{
    Method,
    PropertyGet,
    PropertySet,
    Constructor,
    Operator,
    Dispatch
}
