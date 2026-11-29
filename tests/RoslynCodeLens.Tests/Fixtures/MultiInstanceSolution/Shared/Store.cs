namespace Shared;

// Separate type so that TestsMulti does not add to Publisher's incoming namespaces.
// TestsMulti/StoreTests.cs calls Put through IStore on one target framework and directly on the other.
public interface IStore
{
    void Put(int value);
}

public class Store : IStore
{
    public void Put(int value) { }
}
