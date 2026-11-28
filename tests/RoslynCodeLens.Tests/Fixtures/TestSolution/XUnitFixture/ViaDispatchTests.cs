using System;
using TestLib;
using Xunit;

namespace XUnitFixture;

// Tests that reach TestLib/DispatchSamples.cs through interface and virtual dispatch, for find_tests_for_symbol.
public class ViaDispatchTests
{
    [Fact]
    public void PutThroughInterface()
    {
        IDispatchStore store = new DispatchStore();
        store.Put(1);
    }

    [Fact]
    public void PutDirectly()
    {
        var store = new DispatchStore();
        store.Put(1);
    }

    [Fact]
    public void PutThroughInterfaceAndDirectly()
    {
        var store = new DispatchStore();
        IDispatchStore contract = store;
        contract.Put(1);
        store.Put(2);
    }

    [Fact]
    public void PutOnOtherStoreDirectly()
    {
        var store = new OtherDispatchStore();
        store.Put(1);
    }

    [Fact]
    public void PutInLocalFunction()
    {
        Run();

        static void Run() => new DispatchStore().Put(1);
    }

    [Fact]
    public void PutThroughHelper()
    {
        PutThroughContract(new DispatchStore());
    }

    private static void PutThroughContract(IDispatchStore store)
    {
        store.Put(1);
    }

    [Fact]
    public void FlushThroughInterface()
    {
        IDispatchFlusher flusher = new DispatchBuffer();
        flusher.Flush();
    }

    [Fact]
    public void AreaThroughBase()
    {
        DispatchShape shape = new DispatchSquare();
        shape.Area();
    }

    [Fact]
    public void DescribeThroughTopBase()
    {
        DispatchShape shape = new DispatchUnitSquare();
        shape.Describe();
    }

    [Fact]
    public void SaveThroughGenericInterface()
    {
        IDispatchRepository<string> repository = new DispatchOrderRepository();
        repository.Save("order");
    }

    [Fact]
    public void CompareThroughFrameworkInterface()
    {
        IComparable<int> score = new DispatchScore();
        score.CompareTo(1);
    }
}

// A base call does not dispatch: base.Describe() runs DispatchSquare.Describe and never an override of it.
public class DispatchBaseCallTests : DispatchSquare
{
    [Fact]
    public void DescribeThroughBaseCall()
    {
        base.Describe();
    }
}
