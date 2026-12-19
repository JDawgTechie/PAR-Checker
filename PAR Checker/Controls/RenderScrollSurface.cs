#nullable disable
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace ParChecker.Controls;

public sealed class RenderScrollSurface : Decorator, IScrollInfo
{
    private readonly TranslateTransform movement = new();

    public RenderScrollSurface() => ClipToBounds = true;

    public ScrollViewer ScrollOwner { get; set; }
    public bool CanVerticallyScroll { get; set; }
    public bool CanHorizontallyScroll { get; set; }
    public double ExtentWidth { get; private set; }
    public double ExtentHeight { get; private set; }
    public double ViewportWidth { get; private set; }
    public double ViewportHeight { get; private set; }
    public double HorizontalOffset => -movement.X;
    public double VerticalOffset => -movement.Y;

    protected override Size MeasureOverride(Size available)
    {
        if (Child == null) return new Size();
        Child.RenderTransform = movement;
        Child.Measure(new Size(CanHorizontallyScroll ? double.PositiveInfinity : available.Width,
            CanVerticallyScroll ? double.PositiveInfinity : available.Height));
        Size desired = Child.DesiredSize;
        return new Size(Math.Min(available.Width, desired.Width), Math.Min(available.Height, desired.Height));
    }

    protected override Size ArrangeOverride(Size size)
    {
        Size desired = Child?.DesiredSize ?? new Size();
        double width = CanHorizontallyScroll ? Math.Max(size.Width, desired.Width) : size.Width;
        double height = CanVerticallyScroll ? Math.Max(size.Height, desired.Height) : size.Height;
        bool changed = size.Width != ViewportWidth || size.Height != ViewportHeight || width != ExtentWidth || height != ExtentHeight;
        ViewportWidth = size.Width;
        ViewportHeight = size.Height;
        ExtentWidth = width;
        ExtentHeight = height;
        Child?.Arrange(new Rect(0, 0, width, height));
        if (changed)
        {
            movement.X = -ClampOffset(HorizontalOffset, ExtentWidth, ViewportWidth);
            movement.Y = -ClampOffset(VerticalOffset, ExtentHeight, ViewportHeight);
            ScrollOwner?.InvalidateScrollInfo();
        }

        return size;
    }

    public void SetHorizontalOffset(double offset)
    {
        double clamped = ClampOffset(offset, ExtentWidth, ViewportWidth);
        if (clamped == HorizontalOffset) return;
        movement.X = -clamped;
        ScrollOwner?.InvalidateScrollInfo();
    }

    public void SetVerticalOffset(double offset)
    {
        double clamped = ClampOffset(offset, ExtentHeight, ViewportHeight);
        if (clamped == VerticalOffset) return;
        movement.Y = -clamped;
        ScrollOwner?.InvalidateScrollInfo();
    }

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        if (rectangle.IsEmpty || visual == null || visual == this || !IsAncestorOf(visual)) return Rect.Empty;
        Rect bounds = visual.TransformToAncestor(this).TransformBounds(rectangle);
        double oldX = HorizontalOffset;
        double oldY = VerticalOffset;
        SetHorizontalOffset(oldX + GetVisibilityAdjustment(bounds.Left, bounds.Right, ViewportWidth));
        SetVerticalOffset(oldY + GetVisibilityAdjustment(bounds.Top, bounds.Bottom, ViewportHeight));
        bounds.Offset(oldX - HorizontalOffset, oldY - VerticalOffset);
        bounds.Intersect(new Rect(0, 0, ViewportWidth, ViewportHeight));
        return bounds;
    }

    private static double ClampOffset(double offset, double extent, double viewport) =>
        Math.Max(0, Math.Min(offset, extent - viewport));

    private static double GetVisibilityAdjustment(double start, double end, double view)
    {
        if (start < 0 && end <= view) return Math.Max(start, end - view);
        if (end > view && start >= 0) return Math.Min(start, end - view);
        return 0;
    }

    public void LineUp() => SetVerticalOffset(VerticalOffset - 16);
    public void LineDown() => SetVerticalOffset(VerticalOffset + 16);
    public void PageUp() => SetVerticalOffset(VerticalOffset - ViewportHeight);
    public void PageDown() => SetVerticalOffset(VerticalOffset + ViewportHeight);
    public void MouseWheelUp() => SetVerticalOffset(VerticalOffset - 48);
    public void MouseWheelDown() => SetVerticalOffset(VerticalOffset + 48);
    public void LineLeft() => SetHorizontalOffset(HorizontalOffset - 16);
    public void LineRight() => SetHorizontalOffset(HorizontalOffset + 16);
    public void PageLeft() => SetHorizontalOffset(HorizontalOffset - ViewportWidth);
    public void PageRight() => SetHorizontalOffset(HorizontalOffset + ViewportWidth);
    public void MouseWheelLeft() => SetHorizontalOffset(HorizontalOffset - 48);
    public void MouseWheelRight() => SetHorizontalOffset(HorizontalOffset + 48);
}

