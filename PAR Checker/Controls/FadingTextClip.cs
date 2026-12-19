using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ParChecker.Controls;

public sealed class FadingTextClip : Decorator
{
    private const double FadeWidth = 16;
    private readonly LinearGradientBrush fade = new(Colors.Black, Colors.Transparent, 0)
    {
        MappingMode = BrushMappingMode.Absolute
    };

    public FadingTextClip() => ClipToBounds = true;

    protected override Size MeasureOverride(Size constraint)
    {
        if (Child == null) return new Size();
        Child.Measure(new Size(double.PositiveInfinity, constraint.Height));
        return new Size(Math.Min(Child.DesiredSize.Width, constraint.Width), Math.Min(Child.DesiredSize.Height, constraint.Height));
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        if (Child == null) return arrangeSize;
        double width = arrangeSize.Width;
        Child.Arrange(new Rect(0, 0, Math.Max(width, Child.DesiredSize.Width), arrangeSize.Height));
        if (width > 0 && Child.DesiredSize.Width > width + 0.1)
        {
            fade.StartPoint = new Point(Math.Max(0, width - FadeWidth), 0);
            fade.EndPoint = new Point(width, 0);
            if (OpacityMask != fade) OpacityMask = fade;
        }
        else if (OpacityMask != null) OpacityMask = null;
        return arrangeSize;
    }
}
