using System.Collections.Generic;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Media;

namespace BrowserCore.Engine
{
    /// <summary>
    /// Computed CSS values for a DOM element. Contains a raw property map plus common typed projections
    /// used by DomBasicRenderer and RendererStyles.
    /// </summary>
    public sealed class CssComputed
    {
        public Dictionary<string, string> Map { get; } = new Dictionary<string, string>(System.StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> CustomProperties { get; } = new Dictionary<string, string>(System.StringComparer.Ordinal);

        // Display & positioning
        public string Display { get; set; }
        public string Position { get; set; }
        public int? ZIndex { get; set; }
        public double? Left { get; set; }
        public double? Top { get; set; }
        public double? Right { get; set; }
        public double? Bottom { get; set; }
        public string Overflow { get; set; }

        // Box model
        public Thickness Margin { get; set; }
        public Thickness Padding { get; set; }
        public Thickness BorderThickness { get; set; }
        public Brush BorderBrush { get; set; }
        public CornerRadius BorderRadius { get; set; }

        // Sizing
        public double? Width { get; set; }
        public double? Height { get; set; }
        public double? MinWidth { get; set; }
        public double? MinHeight { get; set; }
        public double? MaxWidth { get; set; }
        public double? MaxHeight { get; set; }

        // Typography/colors
        public double? FontSize { get; set; }
        public FontWeight? FontWeight { get; set; }
        public FontStyle? FontStyle { get; set; }
        public FontFamily FontFamily { get; set; }
        public TextAlignment? TextAlign { get; set; }
        public Brush Foreground { get; set; }
        public Brush Background { get; set; }

        // Layout gaps
        public double? Gap { get; set; }
        public double? RowGap { get; set; }
        public double? ColumnGap { get; set; }
    }
}