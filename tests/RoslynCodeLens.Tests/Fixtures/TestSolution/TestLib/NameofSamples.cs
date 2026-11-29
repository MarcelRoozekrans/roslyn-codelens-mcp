namespace TestLib;

// Each member below is used only through nameof. A method named that way is a method group,
// which binds to candidate symbols rather than to one symbol.
public static class NameofSamples
{
    public static void NamedOnlyByNameof() { }

    public static void OverloadNamedOnlyByNameof() { }

    public static void OverloadNamedOnlyByNameof(int value) { }

    public static void GenericNamedOnlyByNameof<T>() { }

    public static int PropertyNamedOnlyByNameof => 0;

    public static void NeverNamed() { }

    public static string Names() =>
        nameof(NamedOnlyByNameof) + nameof(OverloadNamedOnlyByNameof)
        + nameof(GenericNamedOnlyByNameof) + nameof(PropertyNamedOnlyByNameof);
}
