using System;
using System.Collections.Generic;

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

    public void Dispose() { }
}

public static class FluentWidgetExtensions
{
    public static FluentWidget Configured(this FluentWidget widget, int size)
    {
        return widget;
    }

    public static FluentWidget Fresh(this FluentWidget widget) => new FluentWidget();
}

public class FluentUse
{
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
}
