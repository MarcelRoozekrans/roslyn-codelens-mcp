using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace DisposableFixture;

// Fluent calls return the instance they were called on, so a bare statement that drops their result
// discards nothing. FluentUse calls each member below once; every Fluent* method there must not be
// reported, every Discarded* method must be reported once as DisposableDiscarded.
public sealed partial class FluentWidget : IDisposable
{
    public int Size { get; private set; }

    public FluentWidget WithSize(int size)
    {
        Size = size;
        return this;
    }

    public FluentWidget WithName(string name) => this;

    public FluentWidget Grown(bool larger)
    {
        if (larger)
            return ((FluentWidget)this);
        Size--;
        return (this);
    }

    // The new instances are returned by the lambda and the local function, not by this method.
    public FluentWidget WithFactories(out Func<FluentWidget> factory)
    {
        factory = () => new FluentWidget();
        using var made = Make();
        return this;

        static FluentWidget Make() { return new FluentWidget(); }
    }

    public IDisposable AsDisposable() => this;

    // The call binds to this bodiless definition part; the body is in the implementation part.
    public partial FluentWidget Tuned();

    public partial FluentWidget Tuned() => this;

    // Controls: each returns, or may return, a new instance.
    public FluentWidget Copy() => new FluentWidget { Size = Size };

    public FluentWidget WithSizeOrCopy(bool copy)
    {
        if (copy)
            return new FluentWidget();
        return this;
    }

    public IEnumerator<FluentWidget> Enumerate()
    {
        yield return this;
    }

    public FluentWidget Other(FluentWidget other) => other;

    public static FluentWidget Create() => new FluentWidget();

    public static FluentWidget Pass(FluentWidget widget) => widget;

    // A chain that starts at `this`, written or implicit, discards nothing.
    public void FluentOnThis() { this.WithSize(1); }

    public void FluentOnImplicitThis() { WithSize(1); }

    public void Dispose() { }
}

public static class FluentWidgetExtensions
{
    public static FluentWidget Configured(this FluentWidget widget, int size)
    {
        return widget;
    }

    public static FluentWidget Fresh(this FluentWidget widget) => new FluentWidget();

    public static T Tagged<T>(this T value) where T : IDisposable => value;
}

public class FluentHolder
{
    public FluentWidget Widget = new();

    public FluentWidget Current => Widget;
}

// A range on this row binds to Slice, which returns a new widget.
public sealed class FluentRow
{
    private readonly FluentWidget _first = new();

    public int Count => 1;

    public FluentWidget this[int index] => _first;

    public FluentWidget Slice(int start, int length) => new FluentWidget();
}

public class FluentUse
{
    private readonly FluentRow _row = new();

    private static FluentWidget SharedCurrent => SharedWidget;

    private readonly FluentHolder _holder = new();
    private readonly List<FluentWidget> _list = [new()];
    private readonly FluentWidget _widget = new();
    private static readonly FluentWidget SharedWidget = new();
    private readonly FluentWidget[] _widgets = [new()];

    private FluentWidget Current => _widget;

    public void FluentInstanceCall()
    {
        using var widget = new FluentWidget();
        widget.WithSize(3);
    }

    public void FluentExpressionBodiedCall()
    {
        using var widget = new FluentWidget();
        widget.WithName("a");
    }

    public void FluentThroughParenthesesAndCasts()
    {
        using var widget = new FluentWidget();
        widget.Grown(true);
    }

    public void FluentIgnoringNestedReturns()
    {
        using var widget = new FluentWidget();
        widget.WithFactories(out _);
    }

    public void FluentThroughConversion()
    {
        using var widget = new FluentWidget();
        widget.AsDisposable();
    }

    public void FluentExtensionCall()
    {
        using var widget = new FluentWidget();
        widget.Configured(2);
    }

    public void FluentExtensionStaticForm()
    {
        using var widget = new FluentWidget();
        FluentWidgetExtensions.Configured(size: 2, widget: widget);
    }

    public void FluentPartialMethod()
    {
        using var widget = new FluentWidget();
        widget.Tuned();
    }

    public void FluentChain()
    {
        using var widget = new FluentWidget();
        widget.WithSize(1).WithSize(2);
    }

    public void FluentGenericExtension()
    {
        using var widget = new FluentWidget();
        widget.Tagged();
    }

    public void FluentOnParameter(FluentWidget widget)
    {
        widget.WithSize(1);
    }

    public void FluentOnField()
    {
        _widget.WithSize(1);
    }

    public void FluentOnStaticField()
    {
        SharedWidget.WithSize(1);
    }

    public void FluentOnProperty()
    {
        Current.WithSize(1);
    }

    public void FluentOnArrayElement()
    {
        _widgets[0].WithSize(1);
    }

    public void FluentOnCapturedLocal()
    {
        using var widget = new FluentWidget();
        Action resize = () => { widget.WithSize(1); };
        resize();
    }

    public void FluentOnFieldOfField()
    {
        _holder.Widget.WithSize(1);
    }

    public void FluentOnPropertyOfField()
    {
        _holder.Current.WithSize(1);
    }

    public void FluentOnListIndexer()
    {
        _list[0].WithSize(1);
    }

    public void FluentOnIndexFromEnd()
    {
        _list[^1].WithSize(1);
    }

    public void FluentOnStaticProperty()
    {
        SharedCurrent.WithSize(1);
    }

    public void FluentOnRowIndexFromEnd()
    {
        _row[^1].WithSize(1);
    }

    public void DiscardedNewWidget()
    {
        new FluentWidget();
    }

    public void DiscardedWidgetFactory()
    {
        FluentWidget.Create();
    }

    public void DiscardedCopy()
    {
        using var widget = new FluentWidget();
        widget.Copy();
    }

    public void DiscardedMixedReturns()
    {
        using var widget = new FluentWidget();
        widget.WithSizeOrCopy(true);
    }

    public void DiscardedEnumerator()
    {
        using var widget = new FluentWidget();
        widget.Enumerate();
    }

    public void DiscardedFreshFromExtension()
    {
        using var widget = new FluentWidget();
        widget.Fresh();
    }

    public void DiscardedOtherParameter()
    {
        using var widget = new FluentWidget();
        using var other = new FluentWidget();
        widget.Other(other);
    }

    public void DiscardedStaticPassThrough()
    {
        using var widget = new FluentWidget();
        FluentWidget.Pass(widget);
    }

    public void DiscardedFluentOnNewWidget()
    {
        new FluentWidget().WithSize(1);
    }

    public void DiscardedFluentOnFactory()
    {
        FluentWidget.Create().WithSize(1);
    }

    // The chain starts at a value this statement may create, so its discard stays reported.
    public async Task DiscardedFluentOnAwaited()
    {
        (await CreateAsync()).WithSize(1);
    }

    public void DiscardedFluentOnCoalesce(FluentWidget? cached)
    {
        (cached ?? new FluentWidget()).WithSize(1);
    }

    public void DiscardedFluentOnConditional(bool flag)
    {
        (flag ? new FluentWidget() : FluentWidget.Create()).WithSize(1);
    }

    public void DiscardedFluentOnSwitch(int kind)
    {
        (kind switch { 0 => new FluentWidget(), _ => FluentWidget.Create() }).WithSize(1);
    }

    public void DiscardedFluentOnTypeParameterCreation<T>() where T : IDisposable, new()
    {
        new T().Tagged();
    }

    // A location read off an instance the statement creates goes with that instance.
    public void DiscardedFluentOnFieldOfNewHolder()
    {
        new FluentHolder().Widget.WithSize(1);
    }

    public async Task DiscardedFluentOnPropertyOfAwaited()
    {
        (await LoadHolderAsync()).Current.WithSize(1);
    }

    public void DiscardedFluentOnElementOfNewArray()
    {
        new[] { new FluentWidget() }[0].WithSize(1);
    }

    public void DiscardedFluentOnIndexFromEndOfNewList()
    {
        new List<FluentWidget> { new() }[^1].WithSize(1);
    }

    public void DiscardedFluentOnRange()
    {
        _row[1..].WithSize(1);
    }

    private static Task<FluentHolder> LoadHolderAsync() => Task.FromResult(new FluentHolder());

    private static Task<FluentWidget> CreateAsync() => Task.FromResult(FluentWidget.Create());
}
