namespace Shared;

// Each target framework declares a constructor the other lacks, so whichever instance the resolver keeps as the
// representative, one constructor exists only on a counterpart.
public class Gauge
{
#if NET10_0_OR_GREATER
    public Gauge(string label) { }
#else
    public Gauge(long value) { }
#endif
}
