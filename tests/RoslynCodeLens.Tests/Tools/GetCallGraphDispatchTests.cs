using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using RoslynCodeLens;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tests.Fixtures;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests.Tools;

/// <summary>
/// <c>expandDispatch</c> (issue 616): a callee that is abstract, virtual, an override or an
/// interface member gets <see cref="CallGraphEdgeKind.Dispatch"/> edges to its source
/// implementations and overrides.
/// </summary>
public class GetCallGraphDispatchTests
{
    private const string Source = """
        using System;

        namespace Dispatch;

        public abstract class Memory
        {
            public abstract int ReadInt32(int address);
            public virtual int Size => 0;
            public virtual void Generic<T>() { }
        }

        public sealed class RamMemory : Memory
        {
            public override int ReadInt32(int address) => Decode(address);
            private static int Decode(int address) => address;
            public override int Size => 1;
            public override void Generic<T>() { }
        }

        public class RomMemory : Memory
        {
            public override int ReadInt32(int address) => 0;
            public int BaseSize() => base.Size;
        }

        public class CachedRom : RomMemory
        {
            public override int ReadInt32(int address) => base.ReadInt32(address);
        }

        public interface IReader
        {
            int Read();
            int Count { get; }
            void Reset() { Helpers.Touch(); }
        }

        public abstract class ReaderBase : IReader
        {
            public abstract int Read();
            public int Count => 0;
        }

        public class FileReader : ReaderBase
        {
            public override int Read() => 1;
        }

        public class NetReader : IReader
        {
            int IReader.Read() => 2;
            public int Count => 1;
            public void Reset() { }
        }

        public interface IFactory
        {
            static abstract IFactory Create();
        }

        public class Factory : IFactory
        {
            public static IFactory Create() => new Factory();
        }

        public interface IAdd<T> where T : IAdd<T>
        {
            static abstract T operator +(T a, T b);
        }

        public readonly struct Num : IAdd<Num>
        {
            public static Num operator +(Num a, Num b) => a;
        }

        public interface IRepo<T>
        {
            T Get();
        }

        // A second interface: FindInterfaceTargetsAsync skips its constructions.
        public class IntRepo : IRepo<int>, IDisposable
        {
            public int Get() => 0;
            public void Dispose() { }
        }

        public class AnyRepo<T> : IRepo<T>
        {
            public T Get() => default!;
        }

        public class StringRepo : IRepo<string>
        {
            public string Get() => "";
        }

        public abstract class RepoBase<T> : IRepo<T>
        {
            public abstract T Get();
        }

        public class IntRepoFromBase : RepoBase<int>
        {
            public override int Get() => 1;
        }

        public class StringRepoFromBase : RepoBase<string>
        {
            public override string Get() => "";
        }

        public class ObjectRepo : IRepo<object>
        {
            public object Get() => new();
        }

        public class PairRepo : IRepo<(int Left, int Right)>
        {
            public (int Left, int Right) Get() => default;
        }

        public class NativeRepo : IRepo<IntPtr>
        {
            public IntPtr Get() => default;
        }

        public class UnsignedNativeRepo : IRepo<UIntPtr>
        {
            public UIntPtr Get() => default;
        }

        public class EntityStore<T>
        {
            public T Get() => default!;
        }

        public class OrderStore : EntityStore<Order>, IRepo<Order> { }

        public interface ISource
        {
            int Next();
        }

        public class SourceBase
        {
            public virtual int Next() => 0;
        }

        public class FileSource : SourceBase, ISource { }

        public class CachedSource : FileSource
        {
            public override int Next() => 2;
        }

        public class MemorySource : SourceBase
        {
            public override int Next() => 1;
        }

        public class Store
        {
            public virtual int this[int i] { get => 0; set { } }
        }

        public class LoggingStore : Store
        {
            public override int this[int i] { get => 0; set { } }
            public void Put(int i, int v) => base[i] = v;
        }

        public class Outer<T>
        {
            public interface IInner
            {
                void Run();
            }
        }

        public class IntInner : Outer<int>.IInner
        {
            public void Run() { }
        }

        public class StringInner : Outer<string>.IInner
        {
            public void Run() { }
        }

        public class Order { }
        public class Invoice { }

        public abstract class Handler<T>
        {
            public abstract void Handle(T message);
        }

        public class OrderHandler : Handler<Order>
        {
            public override void Handle(Order message) { }
        }

        public class InvoiceHandler : Handler<Invoice>
        {
            public override void Handle(Invoice message) { }
        }

        public class AnyHandler<T> : Handler<T>
        {
            public override void Handle(T message) { }
        }

        public class InvoiceFromAny : AnyHandler<Invoice>
        {
            public override void Handle(Invoice message) { }
        }

        public interface IHandle<T>
        {
            void On(T message);
        }

        public class Billing : IHandle<Order>, IHandle<Invoice>
        {
            public void On(Order message) { }
            public void On(Invoice message) { }
        }

        public class Audit : IHandle<Order>, IHandle<Invoice>
        {
            void IHandle<Order>.On(Order message) { }
            void IHandle<Invoice>.On(Invoice message) { }
        }

        public class Shape
        {
            public virtual void Draw() { Helpers.Touch(); }
        }

        public class Circle : Shape
        {
            public override void Draw()
            {
                base.Draw();
                Redraw(this);
            }

            private static void Redraw(Shape shape) => shape.Draw();
        }

        public class Square : Shape
        {
            public override void Draw() => base.Draw();
        }

        public class Outline : Shape
        {
            public void Both()
            {
                base.Draw();
                this.Draw();
            }
        }

        public class Settings
        {
            public virtual int Level { get; set; }
            public void Reset() => Level = 0;
        }

        public class StrictSettings : Settings
        {
            public override int Level { get; set; }
            public void ResetBase() => base.Level = 1;
            public void ResetParenthesized() => (base.Level) = 2;
        }

        public class Ring : Shape
        {
            public override void Draw() => (base.Draw)();
        }

        public class Plain
        {
            public int Work() => 1;
        }

        public sealed class Resource : IDisposable
        {
            public void Dispose() { }
        }

        public static class Helpers
        {
            public static void Touch() { }
        }

        // JobBase implements IJob. ExplicitJob re-implements it explicitly, so an IJob call on an
        // ExplicitJob runs the explicit members, not its overrides. PlainJob's overrides run.
        public interface IJob
        {
            void Execute();
            int Priority { get; }
        }

        public class JobBase : IJob
        {
            public virtual void Execute() { }
            public virtual int Priority => 0;
        }

        public sealed class ExplicitJob : JobBase, IJob
        {
            public override void Execute() { }
            public override int Priority => 1;
            void IJob.Execute() { }
            int IJob.Priority => 2;
        }

        public class PlainJob : JobBase
        {
            public override void Execute() { }
            public override int Priority => 3;
        }

        // `new` members hide JobBase's: an IJob call on a HidingJob still runs JobBase's.
        public class HidingJob : JobBase
        {
            public new virtual void Execute() { }
            public new virtual int Priority => 4;
        }

        // A default member: LoudPinger gets ILoudPing's override of it, QuietPinger the default itself.
        public interface IPing
        {
            void Ping() { }
        }

        public interface ILoudPing : IPing
        {
            void IPing.Ping() { }
        }

        public class LoudPinger : ILoudPing { }
        public class QuietPinger : IPing { }

        public class OwnPinger : IPing
        {
            public void Ping() { }
        }

        // Implemented only in derived interfaces, which no type in the solution implements: a type
        // outside it can.
        public interface IBeep
        {
            void Beep();
        }

        public interface ISilentBeep : IBeep
        {
            void IBeep.Beep() { }
        }

        public interface ITone<T>
        {
            void Play();
        }

        public interface IIntTone : ITone<int>
        {
            void ITone<int>.Play() { }
        }

        public interface IStringTone : ITone<string>
        {
            void ITone<string>.Play() { }
        }

        // Overloads that differ only in how the parameter is passed.
        public interface IStep
        {
            void Step(int count);
            void Step(ref int count);
        }

        public class Stepper : IStep
        {
            public void Step(int count) { }
            void IStep.Step(ref int count) { }
        }

        public class Tally
        {
            public virtual void Add(int n) { }
            public virtual void Add(ref int n) { }
        }

        public class BigTally : Tally
        {
            public override void Add(int n) { }
            public override void Add(ref int n) => Mark();
            private static void Mark() { }
        }

        public class SubTally : Tally
        {
            public void Both(Tally other, int n)
            {
                base.Add(n);
                other.Add(ref n);
            }
        }

        // A generic interface method implemented by a virtual method that a derived type overrides.
        public interface IVisit
        {
            void Visit<T>();
        }

        public class VisitBase : IVisit
        {
            public virtual void Visit<T>() { }
        }

        public class DeepVisit : VisitBase
        {
            public override void Visit<T>() { }
        }

        // ConsumerBase lists only IConsume<string>, but IntConsumer maps IConsume<int>.Take to it.
        // OtherBase.Take serves IConsume<string> only: OtherInt maps IConsume<int>.Take explicitly.
        public interface IConsume<T>
        {
            void Take();
        }

        public class ConsumerBase : IConsume<string>
        {
            public void Take() { }
        }

        public class IntConsumer : ConsumerBase, IConsume<int> { }

        public class OtherBase : IConsume<string>
        {
            public void Take() { }
        }

        public class OtherInt : OtherBase, IConsume<int>
        {
            void IConsume<int>.Take() { }
        }

        public class StringConsumer : IConsume<string>
        {
            public void Take() { }
        }

        // Variance: an AuditHandler is an IHandler<OrderPlaced>, and a TextFeed is an IFeed<object>.
        public class Event { }
        public class OrderPlaced : Event { }

        public interface IHandler<in T>
        {
            void Handle(T message);
        }

        public class AuditHandler : IHandler<Event>
        {
            public void Handle(Event message) { }
        }

        public class PlacedHandler : IHandler<OrderPlaced>
        {
            public void Handle(OrderPlaced message) { }
        }

        // An IHandler<Invoice> is no IHandler<OrderPlaced>.
        public class InvoiceAudit : IHandler<Invoice>
        {
            public void Handle(Invoice message) { }
        }

        // A nested interface takes the variance of its containing interface: see Entry.Widen.
        public interface IOuter<out T>
        {
            public interface IInner
            {
                void Run();
            }
        }

        public class TextInner : IOuter<string>.IInner
        {
            public void Run() { }
        }

        public interface IFeed<out T>
        {
            T Next();
        }

        public class TextFeed : IFeed<string>
        {
            public string Next() => "";
        }

        // Start reaches Stage.Run through `base` at depth 1, and dispatches on it from Via at depth 2.
        public class Stage
        {
            public virtual void Run() { }
        }

        public class LateStage : Stage
        {
            public override void Run() => Chain.Shared();

            public void Start(Stage other)
            {
                base.Run();
                Chain.Middle(other);
            }
        }

        public static class Chain
        {
            public static void Middle(Stage stage)
            {
                Long();
                Via(stage);
            }

            private static void Long() => Shared();
            private static void Via(Stage stage) => stage.Run();
            public static void Shared() => Tail();
            private static void Tail() { }
        }

        // A cycle through a dispatch edge: Loop.Back dispatches to LoopBack.Back, which calls Cycle.Run.
        public class Loop
        {
            public virtual void Back() { }
        }

        public class LoopBack : Loop
        {
            public override void Back() => Cycle.Run(this);
        }

        public static class Cycle
        {
            public static void Run(Loop loop) => loop.Back();
        }

        public static class Entry
        {
            public static int Job(IJob job)
            {
                job.Execute();
                return job.Priority;
            }

            public static void Consume(IConsume<int> consumer) => consumer.Take();
            public static void Ping(IPing ping) => ping.Ping();
            public static void Beep(IBeep beep) => beep.Beep();
            public static void Tone(ITone<int> tone) => tone.Play();
            public static void Step(IStep step) => step.Step(1);
            public static void Visit(IVisit visitor) => visitor.Visit<int>();
            public static void Publish(IHandler<OrderPlaced> handler) => handler.Handle(new OrderPlaced());
            public static object Read(IFeed<object> feed) => feed.Next();
            public static void InnerOfVariant(IOuter<object>.IInner inner) => inner.Run();
            public static IOuter<object>.IInner Widen(IOuter<string>.IInner inner) => inner;
            public static int Abstract(Memory m) => m.ReadInt32(0);
            public static int Interface(IReader r) => r.Read();
            public static int InterfaceProperty(IReader r) => r.Count;
            public static int VirtualProperty(Memory m) => m.Size;
            public static void DefaultMember(IReader r) => r.Reset();
            public static IFactory StaticAbstract<T>() where T : IFactory => T.Create();
            public static T Operator<T>(T a, T b) where T : IAdd<T> => a + b;
            public static int ConstructedGeneric(IRepo<int> repo) => repo.Get();
            public static Order Inherited(IRepo<Order> repo) => repo.Get();
            public static int Source(ISource source) => source.Next();
            public static void Index(Store store) => store[0] = 1;
            public static T OpenGeneric<T>(IRepo<T> repo) => repo.Get();
            public static T[] OpenArray<T>(IRepo<T[]> repo) => repo.Get();
            public static (int, int) Tuple(IRepo<(int, int)> repo) => repo.Get();
            public static nint Native(IRepo<nint> repo) => repo.Get();
            public static nuint UnsignedNative(IRepo<nuint> repo) => repo.Get();
            public static void NestedInGeneric(Outer<int>.IInner inner) => inner.Run();
            public static void ConstructedBaseClass(Handler<Order> handler) => handler.Handle(new Order());
            public static void ConstructedTwice(IHandle<Order> handler) => handler.On(new Order());
            public static void GenericMethod(Memory m) => m.Generic<int>();
            public static int NonVirtual(Plain p, RamMemory ram) => p.Work() + ram.ReadInt32(0);
            public static int DerivedReceiver(RomMemory rom) => rom.ReadInt32(0);
            public static void External(IDisposable d, object o) { d.Dispose(); o.ToString(); }
        }
        """;

    // `dynamic` needs DynamicAttribute, which corelib alone does not have: CS1980.
    private const string DynamicSource = """
        namespace Dispatch;

        public static class DynamicEntry
        {
            public static object Dynamic(IRepo<dynamic> repo) => repo.Get();
        }
        """;

    private static readonly Lazy<(LoadedSolution Loaded, SymbolResolver Resolver)> Workspace =
        new(() => RenameTestWorkspace.Create(
            RenameTestWorkspaceOptions.FrameworkReferences, ("Dispatch.cs", Source), ("Dynamic.cs", DynamicSource)));

    private static Task<GetCallGraphResult?> Run(
        string symbol, bool expandDispatch = true, string direction = "callees", int maxDepth = 3, int maxNodes = 500)
        => Run(Workspace.Value, symbol, expandDispatch, direction, maxDepth, maxNodes);

    private static Task<GetCallGraphResult?> Run(
        (LoadedSolution Loaded, SymbolResolver Resolver) workspace,
        string symbol, bool expandDispatch = true, string direction = "callees", int maxDepth = 3, int maxNodes = 500)
        => GetCallGraphLogic.ExecuteAsync(
            workspace.Loaded, workspace.Resolver, new MetadataSymbolResolver(workspace.Loaded, workspace.Resolver),
            symbol, direction, maxDepth, maxNodes, expandDispatch);

    private static CallGraphNode Node(IReadOnlyDictionary<string, CallGraphNode> map, string fqn)
    {
        Assert.True(map.ContainsKey(fqn), $"No node '{fqn}'. Nodes: {string.Join(", ", map.Keys)}");
        return map[fqn];
    }

    private static List<string> DispatchTargets(IReadOnlyDictionary<string, CallGraphNode> map, string fqn)
        => Node(map, fqn).Edges
            .Where(e => e.EdgeKind == CallGraphEdgeKind.Dispatch)
            .Select(e => e.Target)
            .Order(StringComparer.Ordinal)
            .ToList();

    private static List<string> Errors(LoadedSolution loaded)
        => loaded.Compilations.Values
            .SelectMany(c => c.GetDiagnostics())
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.ToString())
            .ToList();

    [Fact]
    public void SourceCompiles()
    {
        Assert.Empty(Errors(Workspace.Value.Loaded));
        Assert.Empty(Errors(MultiTarget.Value.Loaded));
    }

    [Fact]
    public async Task Abstract_DispatchesToEveryOverride()
    {
        var result = (await Run("Dispatch.Entry.Abstract"))!;

        Assert.Equal(
            ["Dispatch.CachedRom.ReadInt32(int)", "Dispatch.RamMemory.ReadInt32(int)", "Dispatch.RomMemory.ReadInt32(int)"],
            DispatchTargets(result.Callees, "Dispatch.Memory.ReadInt32(int)"));

        // The walk goes on from a dispatch target.
        Assert.Contains(Node(result.Callees, "Dispatch.RamMemory.ReadInt32(int)").Edges,
            e => string.Equals(e.Target, "Dispatch.RamMemory.Decode(int)", StringComparison.Ordinal) && e.EdgeKind == CallGraphEdgeKind.Method);
    }

    [Fact]
    public async Task Default_NoDispatchEdges()
    {
        var result = (await Run("Dispatch.Entry.Abstract", expandDispatch: false))!;

        Assert.Contains(Node(result.Callees, "Dispatch.Entry.Abstract(Dispatch.Memory)").Edges,
            e => string.Equals(e.Target, "Dispatch.Memory.ReadInt32(int)", StringComparison.Ordinal));
        Assert.Empty(Node(result.Callees, "Dispatch.Memory.ReadInt32(int)").Edges);
        Assert.DoesNotContain(result.Callees.Values.SelectMany(n => n.Edges), e => e.EdgeKind == CallGraphEdgeKind.Dispatch);
        Assert.DoesNotContain("Dispatch.RamMemory.ReadInt32(int)", result.Callees.Keys, StringComparer.Ordinal);
    }

    [Fact]
    public async Task Interface_DispatchesToConcreteImplementations()
    {
        // ReaderBase.Read implements IReader.Read but is abstract: FileReader.Read, its override, is the target.
        var result = (await Run("Dispatch.Entry.Interface"))!;

        Assert.Equal(
            ["Dispatch.FileReader.Read()", "Dispatch.NetReader.Dispatch.IReader.Read()"],
            DispatchTargets(result.Callees, "Dispatch.IReader.Read()"));
        Assert.DoesNotContain("Dispatch.ReaderBase.Read()", result.Callees.Keys, StringComparer.Ordinal);
    }

    [Fact]
    public async Task InterfaceProperty_DispatchesToAccessorImplementations()
    {
        var result = (await Run("Dispatch.Entry.InterfaceProperty"))!;

        Assert.Equal(
            ["Dispatch.NetReader.Count.get", "Dispatch.ReaderBase.Count.get"],
            DispatchTargets(result.Callees, "Dispatch.IReader.Count.get"));
        Assert.Equal(CallGraphNodeKind.Property, Node(result.Callees, "Dispatch.NetReader.Count.get").Kind);
    }

    [Fact]
    public async Task VirtualProperty_DispatchesToOverrideGetter()
    {
        var result = (await Run("Dispatch.Entry.VirtualProperty"))!;

        Assert.Equal(["Dispatch.RamMemory.Size.get"], DispatchTargets(result.Callees, "Dispatch.Memory.Size.get"));
    }

    [Fact]
    public async Task DefaultInterfaceMember_KeepsBodyAndDispatches()
    {
        var result = (await Run("Dispatch.Entry.DefaultMember"))!;

        var reset = Node(result.Callees, "Dispatch.IReader.Reset()");
        Assert.Contains(reset.Edges, e => string.Equals(e.Target, "Dispatch.Helpers.Touch()", StringComparison.Ordinal) && e.EdgeKind == CallGraphEdgeKind.Method);
        Assert.Equal(["Dispatch.NetReader.Reset()"], DispatchTargets(result.Callees, "Dispatch.IReader.Reset()"));
    }

    [Fact]
    public async Task StaticAbstract_DispatchesToImplementations()
    {
        var result = (await Run("Dispatch.Entry.StaticAbstract"))!;

        Assert.Equal(["Dispatch.Factory.Create()"], DispatchTargets(result.Callees, "Dispatch.IFactory.Create()"));
    }

    [Fact]
    public async Task StaticAbstractOperator_DispatchesToImplementation()
    {
        var result = (await Run("Dispatch.Entry.Operator"))!;

        var root = Node(result.Callees, result.Root);
        var op = Assert.Single(root.Edges, e => e.EdgeKind == CallGraphEdgeKind.Operator);
        Assert.Equal(["Dispatch.Num.operator +(Dispatch.Num, Dispatch.Num)"], DispatchTargets(result.Callees, op.Target));
    }

    [Fact]
    public async Task ConstructedGenericInterface_SkipsOtherConstructions_KeepsTupleAndNativeIntOnes()
    {
        // IRepo<int>: AnyRepo<T> can be an IRepo<int>, and IntRepoFromBase reaches it through
        // RepoBase<int>. StringRepo and StringRepoFromBase implement IRepo<string> only, and
        // EntityStore<T>.Get serves only OrderStore's IRepo<Order>. PairRepo's tuple and the
        // native-integer constructions are not compared by their display string, so they are kept.
        var result = (await Run("Dispatch.Entry.ConstructedGeneric"))!;

        Assert.Equal(
            ["Dispatch.AnyRepo<T>.Get()", "Dispatch.IntRepo.Get()",
             "Dispatch.IntRepoFromBase.Get()", "Dispatch.NativeRepo.Get()", "Dispatch.PairRepo.Get()",
             "Dispatch.UnsignedNativeRepo.Get()"],
            DispatchTargets(result.Callees, "Dispatch.IRepo<int>.Get()"));
    }

    [Fact]
    public async Task OpenGenericInterface_DispatchesToEveryConstruction()
    {
        // Inside generic code the call binds IRepo<T>: any construction can arrive.
        var result = (await Run("Dispatch.Entry.OpenGeneric"))!;

        Assert.Equal(
            ["Dispatch.AnyRepo<T>.Get()", "Dispatch.EntityStore<T>.Get()", "Dispatch.IntRepo.Get()",
             "Dispatch.IntRepoFromBase.Get()", "Dispatch.NativeRepo.Get()", "Dispatch.ObjectRepo.Get()", "Dispatch.PairRepo.Get()",
             "Dispatch.StringRepo.Get()", "Dispatch.StringRepoFromBase.Get()", "Dispatch.UnsignedNativeRepo.Get()"],
            DispatchTargets(result.Callees, "Dispatch.IRepo<T>.Get()"));
    }

    [Fact]
    public async Task OpenArrayGenericInterface_DispatchesToEveryConstruction()
    {
        var result = (await Run("Dispatch.Entry.OpenArray"))!;

        Assert.Equal(10, DispatchTargets(result.Callees, "Dispatch.IRepo<T[]>.Get()").Count);
    }

    [Theory]
    // The same type spelled another way: dynamic is object, tuple element names don't make
    // another type, and nint is IntPtr. Its implementation must not be dropped.
    [InlineData("Dispatch.DynamicEntry.Dynamic", "Dispatch.IRepo<dynamic>.Get()", "Dispatch.ObjectRepo.Get()")]
    [InlineData("Dispatch.Entry.Tuple", "Dispatch.IRepo<(int, int)>.Get()", "Dispatch.PairRepo.Get()")]
    [InlineData("Dispatch.Entry.Native", "Dispatch.IRepo<nint>.Get()", "Dispatch.NativeRepo.Get()")]
    [InlineData("Dispatch.Entry.UnsignedNative", "Dispatch.IRepo<nuint>.Get()", "Dispatch.UnsignedNativeRepo.Get()")]
    public async Task IdentityConvertibleTypeArguments_KeepTheImplementation(string root, string member, string sameType)
    {
        var result = (await Run(root))!;

        Assert.Contains(sameType, DispatchTargets(result.Callees, member), StringComparer.Ordinal);
    }

    [Fact]
    public async Task InheritedImplementation_FromBaseNotListingInterface_Dispatches()
    {
        // OrderStore implements IRepo<Order> with EntityStore<Order>.Get, from a base that lists no IRepo.
        var result = (await Run("Dispatch.Entry.Inherited"))!;

        Assert.Contains("Dispatch.EntityStore<T>.Get()",
            DispatchTargets(result.Callees, "Dispatch.IRepo<Dispatch.Order>.Get()"), StringComparer.Ordinal);
    }

    [Fact]
    public async Task OverrideOfInheritedImplementation_OnlyInImplementingTypes()
    {
        // SourceBase.Next implements ISource for FileSource. CachedSource, a FileSource, overrides
        // it; MemorySource overrides it too, but is no ISource.
        var result = (await Run("Dispatch.Entry.Source"))!;

        Assert.Equal(
            ["Dispatch.CachedSource.Next()", "Dispatch.SourceBase.Next()"],
            DispatchTargets(result.Callees, "Dispatch.ISource.Next()"));
    }

    [Fact]
    public async Task IndexerSetter_Dispatches_ButNotThroughBase()
    {
        var virtualCall = (await Run("Dispatch.Entry.Index"))!;
        Assert.Equal(["Dispatch.LoggingStore.this[int].set"], DispatchTargets(virtualCall.Callees, "Dispatch.Store.this[int].set"));

        var baseCall = (await Run("Dispatch.LoggingStore.Put"))!;
        Assert.Contains(Node(baseCall.Callees, baseCall.Root).Edges,
            e => string.Equals(e.Target, "Dispatch.Store.this[int].set", StringComparison.Ordinal)
                 && e.EdgeKind == CallGraphEdgeKind.PropertySet);
        Assert.Empty(DispatchTargets(baseCall.Callees, "Dispatch.Store.this[int].set"));
    }

    [Fact]
    public async Task InterfaceNestedInConstructedType_SkipsOtherConstructions()
    {
        var result = (await Run("Dispatch.Entry.NestedInGeneric"))!;

        Assert.Equal(["Dispatch.IntInner.Run()"], DispatchTargets(result.Callees, "Dispatch.Outer<int>.IInner.Run()"));
    }

    [Fact]
    public async Task ConstructedGenericBaseClass_SkipsOtherConstructions()
    {
        // AnyHandler<T> can be a Handler<Order>; InvoiceFromAny is an AnyHandler<Invoice>.
        var result = (await Run("Dispatch.Entry.ConstructedBaseClass"))!;

        Assert.Equal(
            ["Dispatch.AnyHandler<T>.Handle(T)", "Dispatch.OrderHandler.Handle(Dispatch.Order)"],
            DispatchTargets(result.Callees, "Dispatch.Handler<Dispatch.Order>.Handle(Dispatch.Order)"));
    }

    [Fact]
    public async Task TwoConstructionsInOneType_DispatchesToTheBoundOne()
    {
        // Billing and Audit implement IHandle<Order> and IHandle<Invoice>, implicitly and explicitly.
        var result = (await Run("Dispatch.Entry.ConstructedTwice"))!;

        Assert.Equal(
            ["Dispatch.Audit.Dispatch.IHandle<Dispatch.Order>.On(Dispatch.Order)", "Dispatch.Billing.On(Dispatch.Order)"],
            DispatchTargets(result.Callees, "Dispatch.IHandle<Dispatch.Order>.On(Dispatch.Order)"));
    }

    [Fact]
    public async Task GenericVirtualMethod_DispatchesToOverride()
    {
        var result = (await Run("Dispatch.Entry.GenericMethod"))!;

        var root = Node(result.Callees, result.Root);
        var call = Assert.Single(root.Edges);
        Assert.Equal(["Dispatch.RamMemory.Generic<T>()"], DispatchTargets(result.Callees, call.Target));
    }

    [Fact]
    public async Task NonVirtual_NoDispatchEdges()
    {
        // Plain.Work is not virtual; RamMemory.ReadInt32 is an override in a sealed class.
        var result = (await Run("Dispatch.Entry.NonVirtual"))!;

        var root = Node(result.Callees, result.Root);
        Assert.Contains(root.Edges, e => string.Equals(e.Target, "Dispatch.Plain.Work()", StringComparison.Ordinal));
        Assert.Contains(root.Edges, e => string.Equals(e.Target, "Dispatch.RamMemory.ReadInt32(int)", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Callees.Values.SelectMany(n => n.Edges), e => e.EdgeKind == CallGraphEdgeKind.Dispatch);
    }

    [Fact]
    public async Task DerivedReceiver_DispatchesOnlyBelowBoundOverride()
    {
        // `rom.ReadInt32(0)` binds RomMemory.ReadInt32: only CachedRom can override it.
        var result = (await Run("Dispatch.Entry.DerivedReceiver"))!;

        Assert.Equal(["Dispatch.CachedRom.ReadInt32(int)"], DispatchTargets(result.Callees, "Dispatch.RomMemory.ReadInt32(int)"));
        Assert.DoesNotContain("Dispatch.RamMemory.ReadInt32(int)", result.Callees.Keys, StringComparer.Ordinal);
    }

    [Fact]
    public async Task BaseCall_DoesNotDispatch()
    {
        // `base.Draw()` calls Shape.Draw itself.
        var result = (await Run("Dispatch.Square.Draw"))!;

        Assert.Contains(Node(result.Callees, result.Root).Edges,
            e => string.Equals(e.Target, "Dispatch.Shape.Draw()", StringComparison.Ordinal) && e.EdgeKind == CallGraphEdgeKind.Method);
        Assert.Empty(DispatchTargets(result.Callees, "Dispatch.Shape.Draw()"));
    }

    [Fact]
    public async Task BaseProperty_DoesNotDispatch()
    {
        var result = (await Run("Dispatch.RomMemory.BaseSize"))!;

        Assert.Contains(Node(result.Callees, result.Root).Edges,
            e => string.Equals(e.Target, "Dispatch.Memory.Size.get", StringComparison.Ordinal) && e.EdgeKind == CallGraphEdgeKind.PropertyGet);
        Assert.Empty(DispatchTargets(result.Callees, "Dispatch.Memory.Size.get"));
    }

    [Theory]
    [InlineData("Dispatch.Ring.Draw", "Dispatch.Shape.Draw()")]
    [InlineData("Dispatch.StrictSettings.ResetParenthesized", "Dispatch.Settings.Level.set")]
    public async Task ParenthesizedBaseAccess_DoesNotDispatch(string root, string member)
    {
        var result = (await Run(root))!;

        Assert.Contains(Node(result.Callees, result.Root).Edges,
            e => string.Equals(e.Target, member, StringComparison.Ordinal));
        Assert.Empty(DispatchTargets(result.Callees, member));
    }

    [Fact]
    public async Task BaseCall_ThenVirtualCallFoundLater_Dispatches()
    {
        // Shape.Draw is walked first, reached by `base.Draw()`; Redraw's `shape.Draw()` is found after it.
        var result = (await Run("Dispatch.Circle.Draw"))!;

        Assert.Equal(
            ["Dispatch.Circle.Draw()", "Dispatch.Ring.Draw()", "Dispatch.Square.Draw()"],
            DispatchTargets(result.Callees, "Dispatch.Shape.Draw()"));
        Assert.Contains("Dispatch.Square.Draw()", result.Callees.Keys, StringComparer.Ordinal);

        // The edges from Shape.Draw's own body, added when it was walked, are kept.
        Assert.Contains(Node(result.Callees, "Dispatch.Shape.Draw()").Edges,
            e => string.Equals(e.Target, "Dispatch.Helpers.Touch()", StringComparison.Ordinal)
                 && e.EdgeKind == CallGraphEdgeKind.Method);
    }

    [Fact]
    public async Task PropertySetter_DispatchesToOverrideSetter()
    {
        // `Level = 0`: the setter through `this`, without a member access.
        var result = (await Run("Dispatch.Settings.Reset"))!;

        Assert.Contains(Node(result.Callees, result.Root).Edges,
            e => string.Equals(e.Target, "Dispatch.Settings.Level.set", StringComparison.Ordinal)
                 && e.EdgeKind == CallGraphEdgeKind.PropertySet);
        Assert.Equal(["Dispatch.StrictSettings.Level.set"], DispatchTargets(result.Callees, "Dispatch.Settings.Level.set"));
    }

    [Fact]
    public async Task BasePropertySetter_DoesNotDispatch()
    {
        var result = (await Run("Dispatch.StrictSettings.ResetBase"))!;

        Assert.Contains(Node(result.Callees, result.Root).Edges,
            e => string.Equals(e.Target, "Dispatch.Settings.Level.set", StringComparison.Ordinal)
                 && e.EdgeKind == CallGraphEdgeKind.PropertySet);
        Assert.Empty(DispatchTargets(result.Callees, "Dispatch.Settings.Level.set"));
    }

    [Fact]
    public async Task BaseAndVirtualCallInOneMethod_DispatchesWithOneEdge()
    {
        // `base.Draw()` comes first; `this.Draw()` also binds Shape.Draw and dispatches.
        var result = (await Run("Dispatch.Outline.Both"))!;

        Assert.Single(Node(result.Callees, result.Root).Edges, e => string.Equals(e.Target, "Dispatch.Shape.Draw()", StringComparison.Ordinal));
        Assert.Equal(
            ["Dispatch.Circle.Draw()", "Dispatch.Ring.Draw()", "Dispatch.Square.Draw()"],
            DispatchTargets(result.Callees, "Dispatch.Shape.Draw()"));
    }

    [Fact]
    public async Task Root_Abstract_Dispatches()
    {
        var result = (await Run("Dispatch.Memory.ReadInt32"))!;

        Assert.Equal("Dispatch.Memory.ReadInt32(int)", result.Root);
        Assert.Equal(3, DispatchTargets(result.Callees, result.Root).Count);
    }

    [Fact]
    public async Task Dispatch_DoesNotConsumeDepth()
    {
        // maxDepth 1: Memory.ReadInt32 is at depth 1 and so are its targets, which are not walked.
        var shallow = (await Run("Dispatch.Entry.Abstract", maxDepth: 1))!;
        Assert.Equal(3, DispatchTargets(shallow.Callees, "Dispatch.Memory.ReadInt32(int)").Count);
        Assert.Empty(Node(shallow.Callees, "Dispatch.RamMemory.ReadInt32(int)").Edges);

        var deeper = (await Run("Dispatch.Entry.Abstract", maxDepth: 2))!;
        Assert.Contains("Dispatch.RamMemory.Decode(int)", deeper.Callees.Keys, StringComparer.Ordinal);
    }

    [Fact]
    public async Task Dispatch_RespectsMaxNodes()
    {
        // Root and Memory.ReadInt32 fill the budget: the dispatch edges are kept, their targets are not added.
        var result = (await Run("Dispatch.Entry.Abstract", maxNodes: 2))!;

        Assert.True(result.Truncated);
        Assert.Equal(2, result.Callees.Count);
        Assert.Equal(3, DispatchTargets(result.Callees, "Dispatch.Memory.ReadInt32(int)").Count);
    }

    [Fact]
    public async Task Callers_IgnoreFlag()
    {
        var with = (await Run("Dispatch.RamMemory.ReadInt32", direction: "callers"))!;
        var without = (await Run("Dispatch.RamMemory.ReadInt32", expandDispatch: false, direction: "callers"))!;

        Assert.Empty(with.Callees);
        Assert.Equal(Describe(without.Callers), Describe(with.Callers), StringComparer.Ordinal);
    }

    [Fact]
    public async Task Both_CalleesSideDispatches()
    {
        var result = (await Run("Dispatch.Entry.Abstract", direction: "both"))!;

        Assert.Equal(3, DispatchTargets(result.Callees, "Dispatch.Memory.ReadInt32(int)").Count);
        Assert.DoesNotContain(result.Callers.Values.SelectMany(n => n.Edges), e => e.EdgeKind == CallGraphEdgeKind.Dispatch);
    }

    [Fact]
    public async Task ExternalMember_NotExpanded()
    {
        // IDisposable.Dispose has a source implementation, Resource.Dispose; members declared
        // outside the solution stay leaves.
        var result = (await Run("Dispatch.Entry.External"))!;

        var root = Node(result.Callees, result.Root);
        Assert.Equal(2, root.Edges.Count);
        Assert.All(root.Edges, e => Assert.True(Node(result.Callees, e.Target).IsExternal));
        Assert.All(root.Edges, e => Assert.Empty(Node(result.Callees, e.Target).Edges));
        Assert.DoesNotContain("Dispatch.Resource.Dispose()", result.Callees.Keys, StringComparer.Ordinal);
    }

    [Fact]
    public async Task ExplicitReimplementation_HidesTheOverridesFromTheInterfaceCall()
    {
        // An IJob call on an ExplicitJob runs its explicit members, not its overrides.
        var result = (await Run("Dispatch.Entry.Job"))!;

        Assert.Equal(
            ["Dispatch.ExplicitJob.Dispatch.IJob.Execute()", "Dispatch.JobBase.Execute()", "Dispatch.PlainJob.Execute()"],
            DispatchTargets(result.Callees, "Dispatch.IJob.Execute()"));
        Assert.Equal(
            ["Dispatch.ExplicitJob.Dispatch.IJob.Priority.get", "Dispatch.JobBase.Priority.get", "Dispatch.PlainJob.Priority.get"],
            DispatchTargets(result.Callees, "Dispatch.IJob.Priority.get"));
    }

    [Fact]
    public async Task DefaultInterfaceMember_OverriddenInDerivedInterface_Dispatches()
    {
        // QuietPinger runs IPing.Ping itself, which is the member, not a target.
        var result = (await Run("Dispatch.Entry.Ping"))!;

        Assert.Equal(
            ["Dispatch.ILoudPing.Dispatch.IPing.Ping()", "Dispatch.OwnPinger.Ping()"],
            DispatchTargets(result.Callees, "Dispatch.IPing.Ping()"));
    }

    [Fact]
    public async Task DerivedInterfaceImplementation_DispatchesWithoutAnImplementingType()
    {
        var result = (await Run("Dispatch.Entry.Beep"))!;

        Assert.Equal(["Dispatch.ISilentBeep.Dispatch.IBeep.Beep()"], DispatchTargets(result.Callees, "Dispatch.IBeep.Beep()"));
    }

    [Fact]
    public async Task DerivedInterfaceImplementation_OfAnotherConstruction_DoesNotDispatch()
    {
        var result = (await Run("Dispatch.Entry.Tone"))!;

        var call = Assert.Single(Node(result.Callees, result.Root).Edges);
        Assert.Equal(["Dispatch.IIntTone.Dispatch.ITone<int>.Play()"], DispatchTargets(result.Callees, call.Target));
    }

    [Fact]
    public async Task OverloadsDifferingByRefKind_AreSeparateNodes()
    {
        var result = (await Run("Dispatch.SubTally.Both", expandDispatch: false))!;

        Assert.Equal(
            ["Dispatch.Tally.Add(int)", "Dispatch.Tally.Add(ref int)"],
            Node(result.Callees, result.Root).Edges.Select(e => e.Target).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task OverloadsDifferingByRefKind_OnlyTheOneCalledVirtuallyDispatches()
    {
        // Add(int) is called through base, Add(ref int) on another instance.
        var result = (await Run("Dispatch.SubTally.Both"))!;

        Assert.Empty(DispatchTargets(result.Callees, "Dispatch.Tally.Add(int)"));
        Assert.Equal(["Dispatch.BigTally.Add(ref int)"], DispatchTargets(result.Callees, "Dispatch.Tally.Add(ref int)"));
        Assert.Contains("Dispatch.BigTally.Mark()", result.Callees.Keys);
    }

    [Fact]
    public async Task InterfaceOverloadsDifferingByRefKind_DispatchOnlyForTheOneCalled()
    {
        var result = (await Run("Dispatch.Entry.Step"))!;

        Assert.Equal(["Dispatch.Stepper.Step(int)"], DispatchTargets(result.Callees, "Dispatch.IStep.Step(int)"));
    }

    [Fact]
    public async Task GenericInterfaceMethod_DispatchesToTheOverrideOfItsImplementation()
    {
        var result = (await Run("Dispatch.Entry.Visit"))!;

        var call = Assert.Single(Node(result.Callees, result.Root).Edges);
        Assert.Equal(["Dispatch.DeepVisit.Visit<T>()", "Dispatch.VisitBase.Visit<T>()"], DispatchTargets(result.Callees, call.Target));
    }

    [Fact]
    public async Task MultiTarget_InterfaceTargetsDeduplicated()
    {
        var result = (await Run(MultiTarget.Value, "Dispatch.Entry.Job"))!;

        Assert.Equal(
            ["Dispatch.ExplicitJob.Dispatch.IJob.Execute()", "Dispatch.JobBase.Execute()", "Dispatch.PlainJob.Execute()"],
            DispatchTargets(result.Callees, "Dispatch.IJob.Execute()"));
    }

    [Theory]
    // `in T`: an IHandler<Event> converts to IHandler<OrderPlaced>. InvoiceAudit's IHandler<Invoice>
    // doesn't, but the constructions of a variant interface are not compared, so it is kept too.
    [InlineData("Dispatch.Entry.Publish", "Dispatch.IHandler<Dispatch.OrderPlaced>.Handle(Dispatch.OrderPlaced)",
        new[] { "Dispatch.AuditHandler.Handle(Dispatch.Event)", "Dispatch.InvoiceAudit.Handle(Dispatch.Invoice)", "Dispatch.PlacedHandler.Handle(Dispatch.OrderPlaced)" })]
    // `out T`: an IFeed<string> converts to IFeed<object>.
    [InlineData("Dispatch.Entry.Read", "Dispatch.IFeed<object>.Next()", new[] { "Dispatch.TextFeed.Next()" })]
    // An interface nested in a variant interface: an IOuter<string>.IInner converts to IOuter<object>.IInner.
    [InlineData("Dispatch.Entry.InnerOfVariant", "Dispatch.IOuter<object>.IInner.Run()", new[] { "Dispatch.TextInner.Run()" })]
    public async Task VariantInterface_ConstructionsAreNotCompared(string root, string member, string[] expected)
    {
        var result = (await Run(root))!;

        Assert.Equal(expected, DispatchTargets(result.Callees, member), StringComparer.Ordinal);
    }

    [Fact]
    public async Task ExplicitReimplementation_OverridesStillRunForTheClassCall()
    {
        var result = (await Run("Dispatch.JobBase.Execute"))!;

        Assert.Equal(
            ["Dispatch.ExplicitJob.Execute()", "Dispatch.PlainJob.Execute()"],
            DispatchTargets(result.Callees, result.Root));
    }

    [Fact]
    public async Task GenericImplementation_InheritedForAnotherConstruction_Dispatches()
    {
        // IntConsumer maps IConsume<int>.Take to ConsumerBase.Take, which lists IConsume<string>
        // only. OtherBase.Take and StringConsumer.Take serve IConsume<string> only.
        var result = (await Run("Dispatch.Entry.Consume"))!;

        Assert.Equal(
            ["Dispatch.ConsumerBase.Take()", "Dispatch.OtherInt.Dispatch.IConsume<int>.Take()"],
            DispatchTargets(result.Callees, "Dispatch.IConsume<int>.Take()"));
    }

    [Fact]
    public async Task DispatchTarget_SitsAtTheDepthOfTheCallThatDispatches()
    {
        // `base.Run()` reaches Stage.Run at depth 1 without dispatching. Via dispatches on it, at
        // depth 3, so LateStage.Run sits at depth 3. Tail is at depth 4: Start, Middle, Long, Shared.
        var atThree = (await Run("Dispatch.LateStage.Start", maxDepth: 3))!;
        Assert.Equal(["Dispatch.LateStage.Run()"], DispatchTargets(atThree.Callees, "Dispatch.Stage.Run()"));
        Assert.Empty(Node(atThree.Callees, "Dispatch.LateStage.Run()").Edges);
        Assert.DoesNotContain("Dispatch.Chain.Tail()", atThree.Callees.Keys, StringComparer.Ordinal);

        var atFour = (await Run("Dispatch.LateStage.Start", maxDepth: 4))!;
        Assert.Contains(Node(atFour.Callees, "Dispatch.LateStage.Run()").Edges,
            e => string.Equals(e.Target, "Dispatch.Chain.Shared()", StringComparison.Ordinal));
        Assert.Contains("Dispatch.Chain.Tail()", atFour.Callees.Keys, StringComparer.Ordinal);
    }

    [Fact]
    public async Task CycleThroughDispatchEdge_EndsAndExpandsTheMemberOnce()
    {
        // The root Loop.Back is expanded first; Cycle.Run, reached through LoopBack.Back, calls it virtually again.
        var result = (await Run("Dispatch.Loop.Back", maxDepth: 10))!;

        Assert.False(result.Truncated);
        Assert.Equal(
            ["Dispatch.Cycle.Run(Dispatch.Loop)", "Dispatch.Loop.Back()", "Dispatch.LoopBack.Back()"],
            result.Callees.Keys.Order(StringComparer.Ordinal),
            StringComparer.Ordinal);
        Assert.Equal(["Dispatch.LoopBack.Back()"], DispatchTargets(result.Callees, result.Root));
        Assert.Single(Node(result.Callees, result.Root).Edges);
        Assert.Contains(Node(result.Callees, "Dispatch.Cycle.Run(Dispatch.Loop)").Edges,
            e => string.Equals(e.Target, result.Root, StringComparison.Ordinal) && e.EdgeKind == CallGraphEdgeKind.Method);
    }

    [Fact]
    public async Task Both_AbstractRoot_CallersRootCountsTowardMaxNodes()
    {
        // The callers root needs one of the two slots, so no dispatch target is added; the edges stay.
        var result = (await Run("Dispatch.Memory.ReadInt32", direction: "both", maxNodes: 2))!;

        Assert.True(result.Truncated);
        Assert.Equal([result.Root], result.Callees.Keys, StringComparer.Ordinal);
        Assert.Equal([result.Root], result.Callers.Keys, StringComparer.Ordinal);
        Assert.Equal(3, DispatchTargets(result.Callees, result.Root).Count);
    }

    [Fact]
    public async Task Tool_LeavesDispatchOffByDefault()
    {
        const string key = "/repo/Dispatch.slnx";
        using var manager = MultiSolutionManager.CreateForTesting(
            new Dictionary<string, SolutionManager>(StringComparer.Ordinal)
            {
                [key] = SolutionManager.CreateFromLoaded(Workspace.Value.Loaded)
            },
            key);

        var byDefault = (await GetCallGraphTool.ExecuteAsync(manager, "Dispatch.Entry.Abstract"))!;
        var expanded = (await GetCallGraphTool.ExecuteAsync(manager, "Dispatch.Entry.Abstract", expandDispatch: true))!;

        Assert.DoesNotContain(byDefault.Callees.Values.SelectMany(n => n.Edges), e => e.EdgeKind == CallGraphEdgeKind.Dispatch);
        Assert.Equal(
            ["Dispatch.CachedRom.ReadInt32(int)", "Dispatch.RamMemory.ReadInt32(int)", "Dispatch.RomMemory.ReadInt32(int)"],
            DispatchTargets(expanded.Callees, "Dispatch.Memory.ReadInt32(int)"));
    }

    private static readonly Lazy<(LoadedSolution Loaded, SymbolResolver Resolver)> UnsafeWorkspace = new(() =>
        Build(["Unsafe"], """
            namespace Dispatch;

            public interface IRepo<T> { T Get(); }
            public class AnyRepo<T> : IRepo<T> { public T Get() => default!; }
            public unsafe class PointerRepo : IRepo<int*[]> { public int*[] Get() => []; }
            public class IntRepo : IRepo<int> { public int Get() => 0; }

            public static unsafe class Entry
            {
                public static int*[] Pointers(IRepo<int*[]> repo) => repo.Get();
                public static T*[] OpenPointers<T>(IRepo<T*[]> repo) where T : unmanaged => repo.Get();
                public static delegate*<void>[] FunctionPointers(IRepo<delegate*<void>[]> repo) => repo.Get();
            }
            """, allowUnsafe: true));

    [Fact]
    public void UnsafeSourceCompiles() => Assert.Empty(Errors(UnsafeWorkspace.Value.Loaded));

    [Theory]
    // `int*[]` is compared like any other type.
    [InlineData("Dispatch.Entry.Pointers", "Dispatch.IRepo<int*[]>.Get()", new[] { "Dispatch.AnyRepo<T>.Get()", "Dispatch.PointerRepo.Get()" })]
    // `T*[]` still has a type parameter: every construction.
    [InlineData("Dispatch.Entry.OpenPointers", "Dispatch.IRepo<T*[]>.Get()",
        new[] { "Dispatch.AnyRepo<T>.Get()", "Dispatch.IntRepo.Get()", "Dispatch.PointerRepo.Get()" })]
    // A function pointer type is not compared: every construction.
    [InlineData("Dispatch.Entry.FunctionPointers", "Dispatch.IRepo<delegate*<void>[]>.Get()",
        new[] { "Dispatch.AnyRepo<T>.Get()", "Dispatch.IntRepo.Get()", "Dispatch.PointerRepo.Get()" })]
    public async Task PointerTypeArguments(string root, string member, string[] expected)
    {
        var result = (await Run(UnsafeWorkspace.Value, root))!;

        Assert.Equal(expected, DispatchTargets(result.Callees, member), StringComparer.Ordinal);
    }

    [Fact]
    public async Task MultiTarget_DispatchTargetsDeduplicated()
    {
        // The same source compiled for two target frameworks: each target is listed once.
        var result = (await Run(MultiTarget.Value, "Dispatch.Entry.Abstract"))!;

        Assert.Equal(
            ["Dispatch.CachedRom.ReadInt32(int)", "Dispatch.RamMemory.ReadInt32(int)", "Dispatch.RomMemory.ReadInt32(int)"],
            DispatchTargets(result.Callees, "Dispatch.Memory.ReadInt32(int)"));
    }

    private static string Describe(IReadOnlyDictionary<string, CallGraphNode> map)
        => string.Join("\n", map
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => kv.Key + " -> " + string.Join(", ", kv.Value.Edges.Select(e => $"{e.Target}:{e.EdgeKind}"))));

    /// <summary>One project per target framework, the way MSBuildWorkspace loads a multi-targeted project.</summary>
    private static readonly Lazy<(LoadedSolution Loaded, SymbolResolver Resolver)> MultiTarget =
        new(() => Build(["Lib(net8.0)", "Lib(net10.0)"], Source));

    /// <summary>One project per name, each with the same assembly name, project file and source.</summary>
    private static (LoadedSolution Loaded, SymbolResolver Resolver) Build(
        string[] projectNames, string source, bool allowUnsafe = false)
    {
        var solution = new AdhocWorkspace().CurrentSolution;
        foreach (var name in projectNames)
        {
            var id = ProjectId.CreateNewId();
            solution = solution.AddProject(ProjectInfo.Create(
                    id, VersionStamp.Create(), name, assemblyName: "Lib", LanguageNames.CSharp,
                    filePath: "/repo/Lib/Lib.csproj",
                    compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: allowUnsafe))
                .WithMetadataReferences([MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]));
            solution = solution.AddDocument(DocumentId.CreateNewId(id), "Dispatch.cs", source, filePath: "/repo/Lib/Dispatch.cs");
        }

        var compilations = new ConcurrentDictionary<ProjectId, Compilation>();
        foreach (var project in solution.Projects)
            compilations[project.Id] = project.GetCompilationAsync().GetAwaiter().GetResult()!;

        var loaded = new LoadedSolution { Solution = solution, Compilations = compilations };
        return (loaded, new SymbolResolver(loaded));
    }
}
