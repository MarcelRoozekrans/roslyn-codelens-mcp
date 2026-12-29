namespace RoslynCodeLens.Symbols;

/// <summary>Reads the type argument list that ends a name, such as "Box&lt;K, List&lt;V&gt;&gt;".</summary>
internal static class TypeArgumentLists
{
    /// <summary>
    /// The name without the type argument list that ends it: "Ns.Box&lt;Ns.Item&gt;" becomes "Ns.Box".
    /// </summary>
    public static string Strip(string name) => name[..Strip(name.AsSpan()).Length];

    /// <inheritdoc cref="Strip(string)"/>
    public static ReadOnlySpan<char> Strip(ReadOnlySpan<char> name)
    {
        if (name.IsEmpty || name[^1] != '>')
            return name;

        var depth = 0;
        for (var i = name.Length - 1; i >= 0; i--)
        {
            if (name[i] == '>')
                depth++;
            else if (name[i] == '<' && --depth == 0)
                return name[..i];
        }

        return name;
    }

    /// <summary>
    /// The number of type arguments in a type argument list such as "&lt;K, List&lt;V&gt;&gt;". Only the commas of the
    /// outer list separate arguments: those of a nested generic, a tuple "(int, int)" or an array rank "[,]" do not.
    /// </summary>
    public static int Count(string typeArgumentList)
    {
        var count = 1;
        var depth = 0;
        foreach (var c in typeArgumentList)
        {
            switch (c)
            {
                case '<' or '(' or '[':
                    depth++;
                    break;
                case '>' or ')' or ']':
                    depth--;
                    break;
                case ',' when depth == 1:
                    count++;
                    break;
            }
        }

        return count;
    }
}
