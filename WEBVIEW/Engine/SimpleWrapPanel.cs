using System;
using Windows.Foundation;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace BrowserCore.Engine
{
    // A minimal wrap panel for row/column layout. Designed for flex-wrap approximation on WP 8.1.
    internal sealed class SimpleWrapPanel : Panel
    {
        public Orientation Orientation { get; set; } = Orientation.Horizontal;
        // Justify content along the primary axis for each line: start/center/end/space-between/space-around
        public string JustifyContent { get; set; } = "flex-start";
        // Align content across lines on cross axis: start/center/end/stretch (approximate)
        public string AlignContent { get; set; } = "stretch";
        public double RowGap { get; set; } = 0;
        public double ColumnGap { get; set; } = 0;

        protected override Size MeasureOverride(Size availableSize)
        {
            // Guard against cycles by detecting when our available size is effectively zero on the primary axis.
            if ((Orientation == Orientation.Horizontal && availableSize.Width <= 0) ||
                (Orientation == Orientation.Vertical && availableSize.Height <= 0))
            {
                foreach (var child in Children)
                {
                    if (child == null) continue;
                    child.Measure(new Size(0, 0));
                }
                return new Size(0, 0);
            }

            var lineThickness = 0.0; // height for horizontal, width for vertical
            var lineLength = 0.0;     // length consumed on the current line
            var totalThickness = 0.0;
            var totalLength = 0.0;

            foreach (var child in Children)
            {
                if (child == null) continue;
                child.Measure(availableSize);
                var sz = child.DesiredSize;

                if (Orientation == Orientation.Horizontal)
                {
                    if (lineLength + sz.Width > availableSize.Width && lineLength > 0)
                    {
                        // new line
                        totalLength = Math.Max(totalLength, lineLength);
                        totalThickness += lineThickness + RowGap;
                        lineLength = 0; lineThickness = 0;
                    }
                    lineLength += sz.Width + ColumnGap;
                    lineThickness = Math.Max(lineThickness, sz.Height);
                }
                else
                {
                    if (lineLength + sz.Height > availableSize.Height && lineLength > 0)
                    {
                        totalLength = Math.Max(totalLength, lineLength);
                        totalThickness += lineThickness + RowGap;
                        lineLength = 0; lineThickness = 0;
                    }
                    lineLength += sz.Height + RowGap;
                    lineThickness = Math.Max(lineThickness, sz.Width);
                }
            }

            totalLength = Math.Max(totalLength, lineLength);
            totalThickness += lineThickness;

            return Orientation == Orientation.Horizontal
                ? new Size(double.IsInfinity(availableSize.Width) ? totalLength : availableSize.Width, totalThickness)
                : new Size(totalThickness, double.IsInfinity(availableSize.Height) ? totalLength : availableSize.Height);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            if ((Orientation == Orientation.Horizontal && finalSize.Width <= 0) ||
                (Orientation == Orientation.Vertical && finalSize.Height <= 0))
            {
                foreach (var child in Children)
                {
                    if (child == null) continue;
                    child.Arrange(new Rect(new Point(0, 0), new Size(0, 0)));
                }
                return finalSize;
            }

            double x = 0, y = 0;
            double lineThickness = 0;

            // We need two passes to layout per line for justify spacing.
            var line = new System.Collections.Generic.List<UIElement>();
            Action flushLine = () =>
            {
                if (line.Count == 0) return;
                if (Orientation == Orientation.Horizontal)
                {
                    double totalChild = 0; double maxH = 0;
                    foreach (var c in line) { var s = c.DesiredSize; totalChild += s.Width; if (s.Height > maxH) maxH = s.Height; }
                    double space = Math.Max(0, finalSize.Width - totalChild - (line.Count - 1) * ColumnGap);
                    double start = 0; double gap = ColumnGap;
                    var m = (JustifyContent ?? "").ToLowerInvariant();
                    if (m.Contains("center")) { start = space / 2; }
                    else if (m.Contains("end")) { start = space; }
                    else if (m.Contains("space-between") && line.Count > 1) { gap = ColumnGap + (space / (line.Count - 1)); }
                    else if (m.Contains("space-around")) { start = space / (line.Count * 2); gap = ColumnGap + (space / line.Count); }
                    double cx = Math.Max(0, start);
                    foreach (var c in line)
                    {
                        var s = c.DesiredSize;
                        c.Arrange(new Rect(new Point(cx, y), s));
                        cx += s.Width + gap;
                    }
                    // AlignContent for cross axis (per line vertical offset not applied within line; we apply between lines below)
                    y += Math.Max(maxH, lineThickness) + RowGap;
                    x = 0; lineThickness = 0; line.Clear();
                }
                else
                {
                    double totalChild = 0; double maxW = 0;
                    foreach (var c in line) { var s = c.DesiredSize; totalChild += s.Height; if (s.Width > maxW) maxW = s.Width; }
                    double space = Math.Max(0, finalSize.Height - totalChild - (line.Count - 1) * RowGap);
                    double start = 0; double gap = RowGap;
                    var m = (JustifyContent ?? "").ToLowerInvariant();
                    if (m.Contains("center")) { start = space / 2; }
                    else if (m.Contains("end")) { start = space; }
                    else if (m.Contains("space-between") && line.Count > 1) { gap = RowGap + (space / (line.Count - 1)); }
                    else if (m.Contains("space-around")) { start = space / (line.Count * 2); gap = RowGap + (space / line.Count); }
                    double cy = Math.Max(0, start);
                    foreach (var c in line)
                    {
                        var s = c.DesiredSize;
                        c.Arrange(new Rect(new Point(x, cy), s));
                        cy += s.Height + gap;
                    }
                    x += Math.Max(maxW, lineThickness) + ColumnGap;
                    y = 0; lineThickness = 0; line.Clear();
                }
            };

            foreach (var child in Children)
            {
                if (child == null) continue;
                var sz = child.DesiredSize;
                if (Orientation == Orientation.Horizontal)
                {
                    if (x + sz.Width > finalSize.Width && x > 0)
                    {
                        flushLine();
                    }
                    line.Add(child);
                    x += sz.Width + ColumnGap;
                    lineThickness = Math.Max(lineThickness, sz.Height);
                }
                else
                {
                    if (y + sz.Height > finalSize.Height && y > 0)
                    {
                        flushLine();
                    }
                    line.Add(child);
                    y += sz.Height + RowGap;
                    lineThickness = Math.Max(lineThickness, sz.Width);
                }
            }
            flushLine();
            return finalSize;
        }
    }
}
