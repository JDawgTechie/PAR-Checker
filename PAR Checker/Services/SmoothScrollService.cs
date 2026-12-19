#nullable disable
using System.Collections.Specialized;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ParChecker.Controls;

namespace ParChecker
{
    internal static class SmoothScrollService
    {
        private sealed class ScrollState
        {
            public readonly Stopwatch Clock = new Stopwatch();
            public EventHandler Frame;
            public IScrollInfo ScrollInfo;
            public VirtualizedScrollMotion VirtualizedMotion;
            public ScrollThumbMotion ThumbMotion;
            public double Start;
            public double Target;
            public double DisplayedOffset;
            public bool Horizontal;
        }

        private const double ScrollDurationMilliseconds = 340;
        private const double CubicWeight = 0.72;
        private static readonly ConditionalWeakTable<ScrollViewer, ScrollState> States = new ConditionalWeakTable<ScrollViewer, ScrollState>();
        private static bool initialized;

        public static void Initialize()
        {
            if (initialized) return;
            initialized = true;
            EventManager.RegisterClassHandler(
                typeof(ScrollViewer),
                UIElement.PreviewMouseWheelEvent,
                new MouseWheelEventHandler(ScrollViewerPreviewMouseWheel));
            EventManager.RegisterClassHandler(
                typeof(ScrollBar),
                ScrollBar.ScrollEvent,
                new ScrollEventHandler(ScrollBarScrolled),
                true);
            EventManager.RegisterClassHandler(
                typeof(ScrollBar),
                UIElement.PreviewMouseDownEvent,
                new MouseButtonEventHandler(ScrollBarPressed),
                true);
            EventManager.RegisterClassHandler(
                typeof(ScrollViewer),
                UIElement.PreviewKeyDownEvent,
                new KeyEventHandler(ScrollViewerPreviewKeyDown));
            EventManager.RegisterClassHandler(
                typeof(ScrollViewer),
                FrameworkElement.RequestBringIntoViewEvent,
                new RequestBringIntoViewEventHandler(ScrollViewerBringIntoView),
                true);
        }

        private static void Cancel(ScrollViewer viewer, bool finished = false)
        {
            if (!States.TryGetValue(viewer, out ScrollState state) || state.Frame == null) return;
            CompositionTarget.Rendering -= state.Frame;
            viewer.Unloaded -= ScrollViewerUnloaded;
            state.Frame = null;
            state.Clock.Stop();
            double offset = state.VirtualizedMotion?.Complete(finished) ?? state.DisplayedOffset;
            state.ThumbMotion?.Complete(offset, finished);
            state.ThumbMotion = null;
            state.VirtualizedMotion = null;
            state.ScrollInfo = null;
        }

        private static void ScrollViewerPreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (sender is not ScrollViewer viewer || e.Delta == 0) return;
            bool preferHorizontal = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            ScrollViewer nearest = FindVisualParent<ScrollViewer>(e.OriginalSource as DependencyObject,
                candidate => CanScrollByWheel(candidate, preferHorizontal, e.Delta));
            if (!ReferenceEquals(nearest, viewer)) return;

            int lines = SystemParameters.WheelScrollLines;
            if (lines == 0)
            {
                e.Handled = true;
                return;
            }

            bool horizontal = UseHorizontalWheel(viewer, preferHorizontal);
            double lineDistance = !horizontal && viewer.TemplatedParent is TextBox editor
                ? Math.Ceiling(editor.FontFamily.LineSpacing * editor.FontSize)
                : 16;
            double viewport = horizontal ? viewer.ViewportWidth : viewer.ViewportHeight;
            double distance = lines < 0 ? viewport * 0.85 : lines * lineDistance;
            ScrollBy(viewer, -(e.Delta / 120d) * distance, horizontal);
            e.Handled = true;
        }

        private static bool CanScrollHorizontally(ScrollViewer viewer) => viewer.ScrollableWidth > 0 &&
            viewer.HorizontalScrollBarVisibility is ScrollBarVisibility.Auto or ScrollBarVisibility.Visible;

        private static bool UseHorizontalWheel(ScrollViewer viewer, bool preferHorizontal) =>
            CanScrollHorizontally(viewer) && (preferHorizontal || viewer.ScrollableHeight <= 0);

        private static bool CanScrollByWheel(ScrollViewer viewer, bool preferHorizontal, int delta)
        {
            bool horizontal = UseHorizontalWheel(viewer, preferHorizontal);
            double maximum = horizontal ? viewer.ScrollableWidth : viewer.ScrollableHeight;
            if (maximum <= 0) return false;

            double offset = horizontal ? viewer.HorizontalOffset : viewer.VerticalOffset;
            if (States.TryGetValue(viewer, out ScrollState state) && state.Frame != null && state.Horizontal == horizontal)
                offset = state.VirtualizedMotion?.VisibleOffset ?? state.DisplayedOffset;
            return delta > 0 ? offset > 0 : offset < maximum;
        }

        private static void ScrollBarScrolled(object sender, ScrollEventArgs e)
            => CancelForScrollBar((ScrollBar)sender);

        private static void ScrollBarPressed(object sender, MouseButtonEventArgs e)
        {
            ScrollViewer viewer = FindVisualParent<ScrollViewer>((ScrollBar)sender);
            if (viewer == null || !States.TryGetValue(viewer, out ScrollState state) || state.Frame == null)
                return;

            Cancel(viewer);
            viewer.UpdateLayout();
        }

        private static void CancelForScrollBar(ScrollBar scrollBar)
        {
            ScrollViewer viewer = FindVisualParent<ScrollViewer>(scrollBar);
            if (viewer != null) Cancel(viewer);
        }

        private static void ScrollViewerPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key is Key.Up or Key.Down or Key.Left or Key.Right or Key.PageUp or Key.PageDown or Key.Home or Key.End or Key.Tab)
                Cancel((ScrollViewer)sender);
        }

        private static void ScrollViewerBringIntoView(object sender, RequestBringIntoViewEventArgs e) =>
            Cancel((ScrollViewer)sender);

        private static void ScrollViewerUnloaded(object sender, RoutedEventArgs e) => Cancel((ScrollViewer)sender);

        private static void ScrollBy(ScrollViewer viewer, double distance, bool horizontal)
        {
            ScrollState state = States.GetOrCreateValue(viewer);
            if (state.Frame != null && state.Horizontal != horizontal) Cancel(viewer);
            bool continues = state.Frame != null;
            double current = continues
                ? state.VirtualizedMotion?.VisibleOffset ?? state.DisplayedOffset
                : horizontal ? viewer.HorizontalOffset : viewer.VerticalOffset;
            double maximum = horizontal ? viewer.ScrollableWidth : viewer.ScrollableHeight;
            double basis = continues ? state.Target : current;
            double target = Math.Max(0, Math.Min(maximum, basis + distance));
            if (current == target)
            {
                Cancel(viewer);
                return;
            }

            state.Start = current;
            state.DisplayedOffset = current;
            state.Horizontal = horizontal;
            state.Target = target;
            state.Clock.Restart();
            if (continues) return;
            Visual presenter = viewer.Template?.FindName("PART_ScrollContentPresenter", viewer) as Visual;
            state.ScrollInfo = FindScrollInfo(presenter, viewer);
            if (!horizontal && state.ScrollInfo is VirtualizingStackPanel panel && panel.RenderTransform.Value.IsIdentity &&
                ItemsControl.GetItemsOwner(panel) is ItemsControl owner &&
                VirtualizingPanel.GetScrollUnit(owner) == ScrollUnit.Pixel &&
                owner.ItemsSource is not INotifyCollectionChanged)
            {
                state.ThumbMotion = new ScrollThumbMotion(viewer, horizontal, current);
                state.VirtualizedMotion = new VirtualizedScrollMotion(viewer, presenter, panel, state.ThumbMotion);
            }
            else if (state.ScrollInfo is RenderScrollSurface)
            {
                state.ThumbMotion = new ScrollThumbMotion(viewer, horizontal, current);
            }
            state.Frame = (_, _) => AnimateFrame(viewer, state);
            viewer.Unloaded += ScrollViewerUnloaded;
            CompositionTarget.Rendering += state.Frame;
        }

        private static void AnimateFrame(ScrollViewer viewer, ScrollState state)
        {
            double maximum = state.Horizontal ? viewer.ScrollableWidth : viewer.ScrollableHeight;
            state.Target = Math.Min(state.Target, maximum);
            double progress = Math.Min(1, state.Clock.Elapsed.TotalMilliseconds / ScrollDurationMilliseconds);
            double remaining = 1 - progress;
            double quadratic = 1 - remaining * remaining;
            double cubic = 1 - remaining * remaining * remaining;
            double easedProgress = quadratic + (cubic - quadratic) * CubicWeight;
            double offset = state.Start + (state.Target - state.Start) * easedProgress;
            state.DisplayedOffset = offset;
            ScrollToOffset(viewer, state, offset);
            if (progress >= 1) Cancel(viewer, finished: true);
        }

        private static void ScrollToOffset(ScrollViewer viewer, ScrollState state, double offset)
        {
            if (state.VirtualizedMotion != null)
            {
                state.VirtualizedMotion.MoveTo(offset);
            }
            else if (state.ScrollInfo?.ScrollOwner == viewer)
            {
                if (state.Horizontal) state.ScrollInfo.SetHorizontalOffset(offset);
                else state.ScrollInfo.SetVerticalOffset(offset);
                if (state.ThumbMotion != null)
                    state.ThumbMotion.Update(state.Horizontal ? state.ScrollInfo.HorizontalOffset : state.ScrollInfo.VerticalOffset);
            }
            else if (state.Horizontal) viewer.ScrollToHorizontalOffset(offset);
            else viewer.ScrollToVerticalOffset(offset);
        }

        private static IScrollInfo FindScrollInfo(DependencyObject element, ScrollViewer viewer)
        {
            if (element == null || element is ScrollViewer) return null;
            if (element is IScrollInfo scrollInfo && scrollInfo.ScrollOwner == viewer) return scrollInfo;

            for (int index = 0; index < VisualTreeHelper.GetChildrenCount(element); index++)
            {
                IScrollInfo child = FindScrollInfo(VisualTreeHelper.GetChild(element, index), viewer);
                if (child != null) return child;
            }

            return null;
        }

        private sealed class VirtualizedScrollMotion
        {
            private readonly ScrollViewer viewer;
            private readonly Visual presenter;
            private readonly VirtualizingStackPanel panel;
            private readonly Transform originalTransform;
            private readonly TranslateTransform movement = new TranslateTransform();
            private readonly ScrollThumbMotion thumbMotion;
            private double offset;
            private double minimumTranslation;
            private double maximumTranslation;

            public VirtualizedScrollMotion(ScrollViewer viewer, Visual presenter, VirtualizingStackPanel panel, ScrollThumbMotion thumbMotion)
            {
                this.viewer = viewer;
                this.presenter = presenter;
                this.panel = panel;
                this.thumbMotion = thumbMotion;
                originalTransform = panel.RenderTransform;
                offset = viewer.VerticalOffset;
                panel.SetCurrentValue(UIElement.RenderTransformProperty, movement);
                MeasureRealizedRows();
                viewer.ScrollChanged += ScrollChanged;
            }

            public double VisibleOffset => Math.Max(0, Math.Min(viewer.ScrollableHeight, viewer.VerticalOffset - movement.Y));

            public void MoveTo(double value)
            {
                offset = value;
                double translation = viewer.VerticalOffset - offset;
                if (translation < minimumTranslation || translation > maximumTranslation)
                    ((IScrollInfo)panel).SetVerticalOffset(offset);
                ApplyTranslation(translation);
            }

            private void ScrollChanged(object sender, ScrollChangedEventArgs e)
            {
                if (!ReferenceEquals(e.OriginalSource, viewer)) return;
                MeasureRealizedRows();
                ApplyTranslation(viewer.VerticalOffset - offset);
            }

            private void MeasureRealizedRows()
            {
                double origin = panel.TransformToAncestor(presenter).Transform(new Point()).Y - movement.Y;
                double first = 0;
                double last = viewer.ViewportHeight;
                foreach (UIElement row in panel.Children)
                {
                    double top = origin + VisualTreeHelper.GetOffset(row).Y;
                    first = Math.Min(first, top);
                    last = Math.Max(last, top + row.RenderSize.Height);
                }

                minimumTranslation = Math.Max(-viewer.ViewportHeight, viewer.ViewportHeight - last);
                maximumTranslation = Math.Min(viewer.ViewportHeight, -first);
            }

            private void ApplyTranslation(double translation)
            {
                movement.Y = Math.Max(minimumTranslation, Math.Min(maximumTranslation, translation));
                thumbMotion.Update(VisibleOffset);
                if (panel is HoverHighlightRowsPresenter hoverPresenter) hoverPresenter.UpdateHover();
            }

            public double Complete(bool finished)
            {
                viewer.ScrollChanged -= ScrollChanged;
                double finalOffset = finished ? offset : VisibleOffset;
                ((IScrollInfo)panel).SetVerticalOffset(finalOffset);
                panel.SetCurrentValue(UIElement.RenderTransformProperty, originalTransform);
                if (panel is HoverHighlightRowsPresenter hoverPresenter) hoverPresenter.UpdateHover();
                return finalOffset;
            }
        }

        private sealed class ScrollThumbMotion
        {
            private readonly Track track;
            private readonly ScrollPosition position = new ScrollPosition();
            private readonly Binding binding;

            public ScrollThumbMotion(ScrollViewer viewer, bool horizontal, double offset)
            {
                string part = horizontal ? "PART_HorizontalScrollBar" : "PART_VerticalScrollBar";
                if (viewer.Template?.FindName(part, viewer) is not ScrollBar bar ||
                    bar.Template?.FindName("PART_Track", bar) is not Track templateTrack)
                    return;

                track = templateTrack;
                Update(offset);
                binding = new Binding(nameof(ScrollPosition.Value)) { Source = position, Mode = BindingMode.OneWay };
                BindingOperations.SetBinding(track, Track.ValueProperty, binding);
            }

            public void Update(double offset)
            {
                if (track != null)
                    position.Value = Math.Max(track.Minimum, Math.Min(track.Maximum, offset));
            }

            public void Complete(double offset, bool finished)
            {
                if (track == null) return;
                if (!finished)
                {
                    RestoreBinding();
                    return;
                }

                Update(offset);
                track.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(RestoreBinding));
            }

            private void RestoreBinding()
            {
                if (ReferenceEquals(BindingOperations.GetBinding(track, Track.ValueProperty), binding))
                    BindingOperations.ClearBinding(track, Track.ValueProperty);
            }
        }

        private sealed class ScrollPosition : DependencyObject
        {
            public static readonly DependencyProperty ValueProperty =
                DependencyProperty.Register(nameof(Value), typeof(double), typeof(ScrollPosition), new PropertyMetadata(0d));

            public double Value
            {
                get => (double)GetValue(ValueProperty);
                set => SetValue(ValueProperty, value);
            }
        }

        private static T FindVisualParent<T>(DependencyObject element, Func<T, bool> predicate = null) where T : DependencyObject
        {
            while (element != null)
            {
                T match = element as T;
                if (match != null && (predicate == null || predicate(match))) return match;
                ContentElement content = element as ContentElement;
                if (content != null)
                {
                    element = ContentOperations.GetParent(content) ?? (content as FrameworkContentElement)?.Parent;
                }
                else
                {
                    element = VisualTreeHelper.GetParent(element);
                }
            }

            return null;
        }
    }
}
