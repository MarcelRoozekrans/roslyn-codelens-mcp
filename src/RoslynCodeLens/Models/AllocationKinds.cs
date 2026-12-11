namespace RoslynCodeLens.Models;

/// <summary>The values of <see cref="AllocationSite.Kind"/>.</summary>
public static class AllocationKinds
{
    public const string Object = "object";
    public const string Array = "array";
    public const string Boxing = "boxing";
    public const string Closure = "closure";
    public const string String = "string";
    public const string Linq = "linq";
    public const string Materialize = "materialize";
    public const string EnumeratorBoxing = "enumeratorBoxing";
    public const string AsyncStateMachine = "asyncStateMachine";
    public const string Iterator = "iterator";
    public const string RangeCopy = "rangeCopy";
}
