using System;
using Windows.Foundation;

namespace BrowserCore.Engine.Core
{
    /// <summary>
    /// The driver for the layout process.
    /// </summary>
    public static class LayoutEngine
    {
        public static void PerformLayout(RenderObject root, Size viewportSize)
        {
            if (root == null) return;

            // 1. Reset
            // (In future: invalidate tree)

            // 2. Layout Pass
            // We pass the viewport size as the initial constraint
            root.Layout(viewportSize);
        }
    }
}
