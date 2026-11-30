using TestLib.ImplicitUsage;

namespace TestLib2;

// The only use of CrossProjectItems.GetEnumerator: a foreach in another project than the one
// that declares it.
public static class ImplicitUsageCrossProject
{
    public static void Run()
    {
        foreach (var item in new CrossProjectItems()) { }
    }
}
