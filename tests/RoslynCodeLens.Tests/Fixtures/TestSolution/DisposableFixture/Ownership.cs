using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace DisposableFixture;

// The repro of issue 614. A local only owns a value the method itself created, and a value handed
// to a wrapper that is returned, stored or disposed is no longer the local's to dispose.
public sealed class Holder : IDisposable
{
    public Holder(Stream s) { S = s; }
    public Stream S { get; }
    public void Dispose() => S.Dispose();
}

public sealed class Registry
{
    private readonly Holder[] items = new Holder[4];
    private Holder? current;

    public void Remove(int i) { Holder removed = items[i]; items[i] = null!; }
    public Holder Peek() { Holder h = current!; return h; }
    public void Swap(Registry other) { Holder x = other.current!; current = x; }
    public Holder Open(string path) { var s = File.OpenRead(path); return new Holder(s); }
}

// Interlocked.Exchange and CompareExchange on a field, element or ref parameter read the old value
// out of that location and store the new one in it. Neither is a creation.
public sealed class ExchangeCache
{
    private static MemoryStream? _shared;
    private static readonly Task<MemoryStream> Ready = Task.FromResult(new MemoryStream());
    private readonly MemoryStream?[] _slots = new MemoryStream?[1];
    private MemoryStream? _cached = new MemoryStream();
    private Stream? _stream;
    private object? _boxed;
    private Holder? _held;
    private Task<MemoryStream> _pending = Ready;

    // ============ THE OLD VALUE IS READ, NOT CREATED: not reported ============

    // The repro: claim the cached instance and give it back after use.
    public void ClaimAndReturn()
    {
        var s = Interlocked.Exchange(ref _cached, null);
        if (s == null) s = new MemoryStream();
        try { s.WriteByte(1); }
        finally { Interlocked.Exchange(ref _cached, s); }
    }

    public void ClaimWithCompareExchange(MemoryStream expected)
    {
        var s = Interlocked.CompareExchange(ref _cached, null, expected);
        s?.WriteByte(1);
    }

    public void ClaimAsInterface() { IDisposable? d = Interlocked.Exchange(ref _cached, null); d?.GetHashCode(); }

    public void ClaimFromObjectOverload() { var d = (IDisposable?)Interlocked.Exchange(ref _boxed, null); d?.GetHashCode(); }

    public async Task ClaimAwaited() { var s = await Interlocked.Exchange(ref _pending, Ready); s.WriteByte(1); }

    // ============ THE LOCAL IS STORED IN THE LOCATION: not reported, but for a CompareExchange that may fail ============

    public void StoresInField() { var s = new MemoryStream(); Interlocked.Exchange(ref _cached, s); }

    public void StoresInStaticField() { var s = new MemoryStream(); Interlocked.Exchange(ref _shared, s); }

    public void StoresInArrayElement() { var s = new MemoryStream(); Interlocked.Exchange(ref _slots[0], s); }

    public static void StoresInRefParameter(ref MemoryStream? target) { var s = new MemoryStream(); Interlocked.Exchange(ref target, s); }

    public static void StoresInOutParameter(out MemoryStream? target)
    {
        target = null;
        var s = new MemoryStream();
        Interlocked.Exchange(ref target, s);
    }

    public void StoresWithCompareExchange() { var s = new MemoryStream(); Interlocked.CompareExchange(ref _cached, s, null); }

    public void StoresAsBaseType() { var s = new MemoryStream(); Interlocked.Exchange(ref _stream, s); }

    public void StoresInObjectOverload() { var s = new MemoryStream(); Interlocked.Exchange(ref _boxed, s); }

    public void StoresByNamedArguments() { var s = new MemoryStream(); Interlocked.Exchange(value: s, location1: ref _cached); }

    // ============ HANDED TO A CREATION THE EXCHANGE STORES: OwnershipTransferred at Info ============

    public void HandedToCreationStoredByExchange() { var s = new MemoryStream(); Interlocked.Exchange(ref _held, new Holder(s)); }

    // ============ CONTROLS: still reported ============

    // Only the value argument is stored; the comparand is not.
    public void PassedAsComparand() { var s = new MemoryStream(); Interlocked.CompareExchange(ref _cached, null, s); }

    // A local location does not leave the method.
    public void StoresInLocal()
    {
        MemoryStream? local = null;
        var s = new MemoryStream();
        Interlocked.Exchange(ref local, s);
        local?.WriteByte(1);
    }

    // The second argument of a creation is not the value of an exchange.
    public void PassedSecondToCreation()
    {
        var s = new MemoryStream();
        var pair = new KeyValuePair<string, Stream>("k", s);
        pair.GetHashCode();
    }

    // A method named Exchange on another type is a call like any other.
    public void LookAlikeExchange() { var s = Swapper.Exchange(ref _cached, null); s.WriteByte(1); }

    public void LookAlikeExchangeDiscarded() { Swapper.Exchange(ref _cached, null); }

    public void DiscardsCreationBesideExchange()
    {
        Interlocked.Exchange(ref _cached, null);
        new MemoryStream();
    }
}

public static class Swapper
{
    public static MemoryStream Exchange(ref MemoryStream? location, MemoryStream? value)
    {
        location = value;
        return new MemoryStream();
    }
}

public class Ownership
{
    private readonly Holder[] _holders;
    private readonly List<Stream> _streams;
    private readonly Stream _streamField;
    private readonly Task<Stream> _pendingStream;
    private Holder? _holderField;

    public Ownership(Stream stream)
    {
        _streamField = stream;
        _holders = new[] { new Holder(stream) };
        _streams = new List<Stream> { stream };
        _pendingStream = Task.FromResult(stream);
        Cache = stream;
    }

    private Stream Cache { get; }

    // ============ NOT CREATED BY THE METHOD: not reported ============

    public void ReadsArrayElement() { var h = _holders[0]; h.S.WriteByte(1); }

    public void ReadsIndexer() { var s = _streams[0]; s.WriteByte(1); }

    public void ReadsProperty() { var s = Cache; s.WriteByte(1); }

    public void ReadsField() { var s = _streamField; s.WriteByte(1); }

    public void CastsExisting() { var s = (MemoryStream)Cache; s.WriteByte(1); }

    public void AsExisting() { var s = Cache as MemoryStream; s?.WriteByte(1); }

    public void CoalescesWithExisting(Stream? maybe) { var s = maybe ?? Cache; s.WriteByte(1); }

    public void CoalescesCreationWithExisting() { var s = Make() ?? Cache; s.WriteByte(1); }

    public void ConditionalExistingFirst(bool flag) { var s = flag ? Cache : new MemoryStream(); s.WriteByte(1); }

    public void ConditionalExistingSecond(bool flag) { var s = flag ? new MemoryStream() : Cache; s.WriteByte(1); }

    public void AliasesParameter(Stream input) { var s = input; s.WriteByte(1); }

    public async Task AwaitsExistingTask() { var s = await _pendingStream; s.WriteByte(1); }

    // ============ CREATED AND KEPT: reported as DisposableNotDisposed ============

    public void TargetTypedNew() { MemoryStream s = new(); s.WriteByte(1); }

    public void FactoryCall(string path) { var s = File.OpenRead(path); s.WriteByte(1); }

    public void ParenthesizedCreation() { var s = (new MemoryStream()); s.WriteByte(1); }

    public void ConvertedCreation() { IDisposable d = new MemoryStream(); d.GetHashCode(); }


    public async Task AwaitedFactory() { var s = await MakeAsync(); s.WriteByte(1); }

    public void CoalescesTwoCreations() { var s = Make() ?? new MemoryStream(); s.WriteByte(1); }

    public void ConditionalTwoCreations(bool flag) { var s = flag ? new MemoryStream() : Make()!; s.WriteByte(1); }

    public void PassedToMethod() { var s = new MemoryStream(); Consume(s); }

    public void PositionAssigned() { var s = new MemoryStream(); s.Position = 0; }

    public void PassedToDroppedCreation()
    {
        var s = new MemoryStream();
        var h = new Holder(s);
        h.S.WriteByte(1);
        h.GetHashCode();
    }

    public void PassedToCreationPassedToMethod()
    {
        var s = new MemoryStream();
        Consume(new Holder(s).S);
        ConsumeHolder(new Holder(s));
    }

    // The creation is the receiver of a call that is not a disposal.
    public void PassedToCreationReceivingOtherCall()
    {
        var s = new MemoryStream();
        new Holder(s).GetHashCode();
    }

    // The creation is an argument of a method named Dispose, which is not the creation's own.
    public void PassedToCreationPassedToDisposeNamedMethod()
    {
        var s = new MemoryStream();
        Dispose(new Holder(s));
    }

    // ============ HANDED TO AN OWNER: reported as OwnershipTransferred at Info ============

    public Holder HandedToReturnedCreation() { var s = new MemoryStream(); return new Holder(s); }

    public void HandedToStoredCreation() { var s = new MemoryStream(); _holderField = new Holder(s); }

    public void HandedToUsingDeclaration() { var s = new MemoryStream(); using var h = new Holder(s); h.S.WriteByte(1); }

    public void HandedToUsingStatement()
    {
        var s = new MemoryStream();
        using (var h = new Holder(s)) { h.S.WriteByte(1); }
    }

    public void HandedToUsingResource()
    {
        var s = new MemoryStream();
        using (new Holder(s)) { }
    }

    public void HandedToWrapperUsedAsResource()
    {
        var s = new MemoryStream();
        var h = new Holder(s);
        using (h) { }
    }

    public void HandedToExplicitlyDisposedWrapper()
    {
        var s = new MemoryStream();
        var h = new Holder(s);
        h.Dispose();
    }

    public async Task HandedToAsyncDisposedWrapper()
    {
        var s = new MemoryStream();
        var w = new StreamWriter(s);
        await w.DisposeAsync();
    }

    public void HandedToInlineDisposedCreation()
    {
        var s = new MemoryStream();
        new Holder(s).Dispose();
    }

    public async Task HandedToInlineAsyncDisposedCreation()
    {
        var s = new MemoryStream();
        await new StreamWriter(s).DisposeAsync();
    }

    public Holder HandedToReturnedLocal()
    {
        var s = new MemoryStream();
        var h = new Holder(s);
        return h;
    }

    public void HandedToStoredLocal()
    {
        var s = new MemoryStream();
        var h = new Holder(s);
        _holderField = h;
    }

    public TextReader HandedThroughNestedCreation()
    {
        var s = new MemoryStream();
        var reader = new StreamReader(new BufferedStream(s));
        return reader;
    }

    public TextReader HandedThroughLocalChain()
    {
        var s = new MemoryStream();
        var buffered = new BufferedStream(s);
        var reader = new StreamReader(buffered);
        return reader;
    }

    // ============ SYMBOLS, NOT TEXT ============

    // The lambda's own `stream` is returned; the outer one is never disposed.
    public void OuterLeaksInnerReturned()
    {
        var stream = new MemoryStream();
        stream.WriteByte(1);
        Func<Stream> open = () =>
        {
            var stream = new MemoryStream();
            return stream;
        };
        open.GetHashCode();
    }

    // The outer `stream` is returned; the lambda's own one is never disposed.
    public Stream InnerLeaksOuterReturned()
    {
        Action write = () =>
        {
            var stream = new MemoryStream();
            stream.WriteByte(1);
        };
        write();
        var stream = new MemoryStream();
        return stream;
    }

    private static MemoryStream? Make() => new MemoryStream();

    private static Task<MemoryStream> MakeAsync() => Task.FromResult(new MemoryStream());

    private static void Consume(Stream stream) => stream.GetHashCode();

    private static void ConsumeHolder(Holder holder) => holder.GetHashCode();

    private static void Dispose(Holder holder) => holder.GetHashCode();
}
