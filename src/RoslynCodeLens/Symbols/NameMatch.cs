namespace RoslynCodeLens.Symbols;

/// <summary>How the names a lookup is given relate to the full names of the symbols.</summary>
internal enum NameMatch
{
    /// <summary>Every type is named in full, as in a stack frame, and a type without a stated arity is not generic.</summary>
    Full,

    /// <summary>
    /// A name may leave out the namespace or containing types it starts with, as in <c>List&lt;T&gt;.IList.Add</c>, and
    /// the arity of a generic type.
    /// </summary>
    Partial,
}
