using Shared;
using Xunit;

namespace TestsMulti;

// Put_DirectlyOnNet10 and Put_DirectlyOnNet9 call Store.Put directly on one target framework and through IStore on
// the other. Whichever instance a tool sees first, one of them reaches Put directly only in the instance it sees
// second. Put_ThroughInterface goes through IStore on both.
public class StoreTests
{
	[Fact]
	public void Put_ThroughInterface()
	{
		IStore store = new Store();
		store.Put(1);
	}

	[Fact]
	public void Put_DirectlyOnNet10()
	{
#if NET10_0
		new Store().Put(1);
#else
		IStore store = new Store();
		store.Put(1);
#endif
	}

	[Fact]
	public void Put_DirectlyOnNet9()
	{
#if !NET10_0
		new Store().Put(1);
#else
		IStore store = new Store();
		store.Put(1);
#endif
	}
}
