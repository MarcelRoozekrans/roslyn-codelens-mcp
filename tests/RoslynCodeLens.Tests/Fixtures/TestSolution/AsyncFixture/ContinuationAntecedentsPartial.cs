using System.Threading.Tasks;

namespace AsyncFixture;

// The other part of PartialAntecedents, in ContinuationAntecedents.cs: the helpers' callers.
public partial class PartialAntecedents
{
    public Task AntecedentPartialTrack(Task run) =>
        run.ContinueWith(t => AntecedentPartialHelper(t));

    public Task BlockingPartialTrack(Task run) =>
        run.ContinueWith(t => BlockingPartialHelper(t));

    public void BlockingPartialDirect(Task running) => BlockingPartialHelper(running);

    public Task BlockingPartialMethodTrack(Task run) =>
        run.ContinueWith(t => BlockingPartialMethod(t));

    private partial void BlockingPartialMethod(Task t) => t.Wait();
}
