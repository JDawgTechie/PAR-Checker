#nullable disable
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace ParChecker.Controls;

public sealed class HoverHighlightRowsPresenter : DataGridRowsPresenter
{
    public static readonly DependencyProperty HoverBrushProperty = DependencyProperty.Register(
        nameof(HoverBrush), typeof(Brush), typeof(HoverHighlightRowsPresenter),
        new PropertyMetadata(null, (element, change) =>
            ((HoverHighlightRowsPresenter)element).hoverDrawing.Brush = (Brush)change.NewValue));

    private readonly RectangleGeometry hoverBounds = new(Rect.Empty);
    private readonly GeometryDrawing hoverDrawing;
    private ScrollViewer viewer;
    private ScrollContentPresenter viewport;

    public HoverHighlightRowsPresenter()
    {
        hoverDrawing = new GeometryDrawing(null, null, hoverBounds);
        Loaded += (_, _) => ConnectViewer();
        Unloaded += (_, _) => DisconnectViewer();
    }

    public Brush HoverBrush
    {
        get => (Brush)GetValue(HoverBrushProperty);
        set => SetValue(HoverBrushProperty, value);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        drawingContext.DrawDrawing(hoverDrawing);
    }

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        UpdateHover();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        UpdateHover();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        SetHoverBounds(Rect.Empty);
    }

    internal void UpdateHover()
    {
        if (viewport == null) ConnectViewer();
        if (viewport == null || !viewport.IsMouseOver || !new Rect(viewport.RenderSize).Contains(Mouse.GetPosition(viewport)))
        {
            SetHoverBounds(Rect.Empty);
            return;
        }

        Point pointer = Mouse.GetPosition(this);
        foreach (UIElement child in InternalChildren)
        {
            if (child is not DataGridRow { IsVisible: true } row) continue;
            Vector origin = VisualTreeHelper.GetOffset(row);
            Rect bounds = new(new Point(origin.X, origin.Y), row.RenderSize);
            if (!bounds.Contains(pointer)) continue;

            SetHoverBounds(bounds);
            return;
        }

        SetHoverBounds(Rect.Empty);
    }

    private void SetHoverBounds(Rect bounds)
    {
        if (hoverBounds.Rect != bounds) hoverBounds.Rect = bounds;
    }

    private void ConnectViewer()
    {
        if (viewer != null || ((IScrollInfo)this).ScrollOwner is not ScrollViewer owner) return;
        viewport = owner.Template?.FindName("PART_ScrollContentPresenter", owner) as ScrollContentPresenter;
        if (viewport == null) return;
        viewer = owner;
        viewer.ScrollChanged += ViewerScrollChanged;
    }

    private void ViewerScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, viewer)) UpdateHover();
    }

    private void DisconnectViewer()
    {
        if (viewer != null) viewer.ScrollChanged -= ViewerScrollChanged;
        viewport = null;
        viewer = null;
        SetHoverBounds(Rect.Empty);
    }
}


