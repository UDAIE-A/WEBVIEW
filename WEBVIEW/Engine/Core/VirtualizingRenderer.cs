using System;
using System.Collections.Generic;
using Windows.Foundation;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.Storage.Streams;
using System.Runtime.InteropServices.WindowsRuntime;

namespace BrowserCore.Engine.Core
{
    /// <summary>
    /// Handles efficient rendering of large Render Trees by only creating UI elements for visible nodes.
    /// </summary>
    public class VirtualizingRenderer
    {
        private readonly RenderObject _root;
        private readonly ScrollViewer _scrollViewer;
        private readonly Canvas _canvas;
        private readonly List<UIElement> _recycledElements = new List<UIElement>();
        private readonly Action<Uri> _onNavigate;
        private readonly Uri _baseUri;

        public VirtualizingRenderer(RenderObject root, Uri baseUri, Action<Uri> onNavigate)
        {
            _root = root;
            _baseUri = baseUri;
            _onNavigate = onNavigate;
            
            _canvas = new Canvas();
            if (_root != null)
            {
                _canvas.Width = EnsureValid(_root.Bounds.Width);
                _canvas.Height = EnsureValid(_root.Bounds.Height);
            }

            _scrollViewer = new ScrollViewer
            {
                Content = _canvas,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };

            _scrollViewer.ViewChanged += OnViewChanged;
            _scrollViewer.SizeChanged += OnSizeChanged;
            
            // Initial Paint
            UpdateView();
        }

        public FrameworkElement GetRootElement()
        {
            return _scrollViewer;
        }

        private void OnViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
        {
            UpdateView();
        }

        private void OnSizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateView();
        }

        private void UpdateView()
        {
            if (_root == null) return;

            // Calculate visible rect
            double horizontalOffset = _scrollViewer.HorizontalOffset;
            double verticalOffset = _scrollViewer.VerticalOffset;
            double viewportWidth = _scrollViewer.ViewportWidth;
            double viewportHeight = _scrollViewer.ViewportHeight;

            // Handle initial state where viewport might be 0
            if (viewportWidth == 0) viewportWidth = _scrollViewer.ActualWidth;
            if (viewportHeight == 0) viewportHeight = _scrollViewer.ActualHeight;
            if (viewportWidth == 0) viewportWidth = 800; // Fallback
            if (viewportHeight == 0) viewportHeight = 600; // Fallback

            // Add a buffer to avoid flickering
            double buffer = 200;
            
            // Sanitize values before creating Rect
            horizontalOffset = EnsureValid(horizontalOffset);
            verticalOffset = EnsureValid(verticalOffset);
            viewportWidth = EnsureValid(viewportWidth);
            viewportHeight = EnsureValid(viewportHeight);
            
            var visibleRect = new Rect(
                horizontalOffset - buffer, 
                verticalOffset - buffer, 
                viewportWidth + 2 * buffer, 
                viewportHeight + 2 * buffer);

            // Recycle current children
            // In a real implementation, we would pool them by type.
            // For now, we just clear and rebuild. 
            // Optimization: Smart diffing or pooling.
            _canvas.Children.Clear();

            // Traverse and find visible nodes
            PaintVisible(_root, visibleRect, 0, 0);
        }

        private void PaintVisible(RenderObject node, Rect visibleRect, double parentX, double parentY)
        {
            // TEMPORARILY DISABLED FOR DEBUGGING
            /*
            // Smart Display None (match RenderBox logic)
            if (node.Style != null && 
                string.Equals(node.Style.Display, "none", StringComparison.OrdinalIgnoreCase))
            {
                var displayTag = node.Node?.Tag?.ToUpperInvariant();
                bool forceShow = displayTag == "BODY" || displayTag == "MAIN" || displayTag == "ARTICLE" || displayTag == "SECTION" || displayTag == "HEADER" || displayTag == "FOOTER";
                
                if (!forceShow && displayTag == "DIV" && node.Node?.Parent?.Tag?.ToUpperInvariant() == "BODY")
                {
                    forceShow = true;
                }

                if (!forceShow)
                {
                    return; // Don't render this element or its children
                }
            }
            */

            double absX = parentX + node.Bounds.X;
            double absY = parentY + node.Bounds.Y;
            
            // Check intersection
            var nodeRect = new Rect(
                EnsureValid(absX), 
                EnsureValid(absY), 
                EnsureValid(node.Bounds.Width), 
                EnsureValid(node.Bounds.Height));
            
            // Optimization: If node is completely out of view, skip it and its children?
            // Be careful: children might be positioned relatively or absolutely outside parent bounds?
            // In our simple layout, children are usually inside.
            // Let's do a simple intersection check.
            
            bool isVisible = RectHelper.Intersect(visibleRect, nodeRect) != Rect.Empty;

            if (isVisible)
            {
                // Safety Check: Ensure values are valid
                if (double.IsNaN(absX) || double.IsInfinity(absX)) absX = 0;
                if (double.IsNaN(absY) || double.IsInfinity(absY)) absY = 0;

                // Create Visual
                UIElement visual = CreateVisual(node);
                if (visual != null)
                {
                    Canvas.SetLeft(visual, absX);
                    Canvas.SetTop(visual, absY);
                    _canvas.Children.Add(visual);
                }
            }

            // Recurse
            // Skip recursion for controls that handle their own content (Button, Input, etc)
            var tag = node.Node?.Tag?.ToUpperInvariant();
            bool isLeafControl = tag == "BUTTON" || tag == "INPUT" || tag == "IMG" || tag == "SELECT" || tag == "TEXTAREA";
            
            if (!isLeafControl)
            {
                foreach (var child in node.Children)
                {
                    PaintVisible(child, visibleRect, absX, absY);
                }
            }
        }

        private double EnsureValid(double v)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return 0;
            return Math.Max(0, v);
        }

        private UIElement CreateVisual(RenderObject node)
        {
            UIElement element = null;

            // Re-use logic from Painter.cs, but instance-based
            if (node is RenderBox box)
            {
                // Check Tag for Form Controls
                var tag = node.Node?.Tag?.ToUpperInvariant();
                
                if (tag == "IMG")
                {
                    // Container for Image + Alt Text
                    var grid = new Grid
                    {
                        Width = EnsureValid(node.Bounds.Width),
                        Height = EnsureValid(node.Bounds.Height)
                    };

                    // 1. Alt Text (Background)
                    var altText = node.Node.Attr != null && node.Node.Attr.ContainsKey("alt") ? node.Node.Attr["alt"] : "Image";
                    var tbAlt = new TextBlock
                    {
                        Text = altText,
                        TextWrapping = TextWrapping.Wrap,
                        VerticalAlignment = VerticalAlignment.Center,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Foreground = new SolidColorBrush(Windows.UI.Colors.Gray),
                        FontSize = 12
                    };
                    grid.Children.Add(tbAlt);

                    // 2. Image (Foreground)
                    var img = new Image
                    {
                        Width = EnsureValid(node.Bounds.Width),
                        Height = EnsureValid(node.Bounds.Height),
                        Stretch = Stretch.Uniform
                    };

                    // Load Image Source
                    var src = node.Node.Attr != null && node.Node.Attr.ContainsKey("src") ? node.Node.Attr["src"] : null;
                    if (!string.IsNullOrEmpty(src))
                    {
                        // Check for Data URI
                        if (src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                        {
                            LoadDataUriAsync(img, src);
                        }
                        else
                        {
                            var uri = ResolveUri(_baseUri, src);
                            if (uri != null)
                            {
                                try
                                {
                                    var bmp = new Windows.UI.Xaml.Media.Imaging.BitmapImage(uri);
                                    img.Source = bmp;
                                }
                                catch (Exception ex)
                                {
                                    System.Diagnostics.Debug.WriteLine($"[IMG FAIL] {uri}: {ex.Message}");
                                }
                            }
                        }
                    }

                    grid.Children.Add(img);
                    element = grid;
                }
                else if (tag == "SELECT")
                {
                    var cb = new ComboBox
                    {
                        Width = EnsureValid(node.Bounds.Width),
                        Height = Math.Max(EnsureValid(node.Bounds.Height), 32), // Ensure minimum height
                        FontSize = node.Style?.FontSize ?? 14,
                        FontWeight = node.Style?.FontWeight ?? Windows.UI.Text.FontWeights.Normal,
                        FontStyle = node.Style?.FontStyle ?? Windows.UI.Text.FontStyle.Normal,
                        Background = node.Style?.Background ?? new SolidColorBrush(Windows.UI.Colors.White),
                        Foreground = node.Style?.Foreground ?? new SolidColorBrush(Windows.UI.Colors.Black),
                        BorderBrush = node.Style?.BorderBrush ?? new SolidColorBrush(Windows.UI.Color.FromArgb(255, 200, 200, 200)),
                        BorderThickness = node.Style?.BorderThickness ?? new Thickness(1),
                        Padding = node.Style?.Padding ?? new Thickness(8, 6, 8, 6)
                    };

                    // Populate options
                    if (node.Children != null)
                    {
                        foreach (var child in node.Children)
                        {
                            if (child.Node != null && string.Equals(child.Node.Tag, "OPTION", StringComparison.OrdinalIgnoreCase))
                            {
                                var text = child.Node.Text ?? "";
                                // If text is empty, check first child text node (common in HTML parser)
                                if (string.IsNullOrEmpty(text) && child.Children.Count > 0 && child.Children[0] is RenderText rt)
                                {
                                    text = rt.Text;
                                }
                                cb.Items.Add(text);
                                if (child.Node.Attr != null && child.Node.Attr.ContainsKey("selected"))
                                {
                                    cb.SelectedItem = text;
                                }
                            }
                        }
                    }
                    if (cb.SelectedIndex < 0 && cb.Items.Count > 0) cb.SelectedIndex = 0;

                    element = cb;
                }
                else if (tag == "INPUT")
                {
                    var type = node.Node.Attr != null && node.Node.Attr.ContainsKey("type") ? node.Node.Attr["type"].ToLowerInvariant() : "text";
                    if (type == "submit" || type == "button" || type == "reset")
                    {
                        var btn = new Button
                        {
                            Content = node.Node.Attr != null && node.Node.Attr.ContainsKey("value") ? node.Node.Attr["value"] : "Submit",
                            Width = EnsureValid(node.Bounds.Width),
                            Height = EnsureValid(node.Bounds.Height),
                            Background = node.Style?.Background ?? new SolidColorBrush(Windows.UI.Colors.LightGray),
                            Foreground = node.Style?.Foreground ?? new SolidColorBrush(Windows.UI.Colors.Black),
                            BorderBrush = node.Style?.BorderBrush ?? new SolidColorBrush(Windows.UI.Colors.Gray),
                            BorderThickness = node.Style?.BorderThickness ?? new Thickness(1),
                            Padding = node.Style?.Padding ?? new Thickness(4),
                            FontSize = node.Style?.FontSize ?? 14,
                            FontWeight = node.Style?.FontWeight ?? Windows.UI.Text.FontWeights.Normal,
                            FontStyle = node.Style?.FontStyle ?? Windows.UI.Text.FontStyle.Normal,
                        };
                        element = btn;
                    }
                    else if (type == "checkbox")
                    {
                        var chk = new CheckBox
                        {
                            IsChecked = node.Node.Attr != null && node.Node.Attr.ContainsKey("checked"),
                            Width = EnsureValid(node.Bounds.Width),
                            Height = EnsureValid(node.Bounds.Height),
                            Background = node.Style?.Background ?? new SolidColorBrush(Windows.UI.Colors.White),
                            BorderBrush = node.Style?.BorderBrush ?? new SolidColorBrush(Windows.UI.Colors.Gray),
                            BorderThickness = node.Style?.BorderThickness ?? new Thickness(1)
                        };
                        element = chk;
                    }
                    else
                    {
                        var tb = new TextBox
                        {
                            Text = node.Node.Attr != null && node.Node.Attr.ContainsKey("value") ? node.Node.Attr["value"] : "",
                            PlaceholderText = node.Node.Attr != null && node.Node.Attr.ContainsKey("placeholder") ? node.Node.Attr["placeholder"] : "",
                            Width = EnsureValid(node.Bounds.Width),
                            Height = (EnsureValid(node.Bounds.Height) > 32) ? EnsureValid(node.Bounds.Height) : 32, // Ensure minimum height
                            FontSize = node.Style?.FontSize ?? 14,
                            FontWeight = node.Style?.FontWeight ?? Windows.UI.Text.FontWeights.Normal,
                            FontStyle = node.Style?.FontStyle ?? Windows.UI.Text.FontStyle.Normal,
                            Background = node.Style?.Background ?? new SolidColorBrush(Windows.UI.Colors.White),
                            Foreground = node.Style?.Foreground ?? new SolidColorBrush(Windows.UI.Colors.Black),
                            BorderBrush = node.Style?.BorderBrush ?? new SolidColorBrush(Windows.UI.Color.FromArgb(255, 200, 200, 200)),
                            BorderThickness = node.Style?.BorderThickness ?? new Thickness(1),
                            Padding = node.Style?.Padding ?? new Thickness(8, 6, 8, 6)
                        };
                        element = tb;
                    }
                }
                else if (tag == "BUTTON")
                {
                    var btn = new Button
                    {
                        Content = node.Node.CollectText() ?? "Button",
                        Width = EnsureValid(node.Bounds.Width),
                        Height = EnsureValid(node.Bounds.Height),
                        Background = node.Style?.Background ?? new SolidColorBrush(Windows.UI.Colors.LightGray),
                        Foreground = node.Style?.Foreground ?? new SolidColorBrush(Windows.UI.Colors.Black),
                        BorderBrush = node.Style?.BorderBrush ?? new SolidColorBrush(Windows.UI.Colors.Gray),
                        BorderThickness = node.Style?.BorderThickness ?? new Thickness(1),
                        Padding = node.Style?.Padding ?? new Thickness(4),
                        FontSize = node.Style?.FontSize ?? 14,
                        FontWeight = node.Style?.FontWeight ?? Windows.UI.Text.FontWeights.Normal,
                        FontStyle = node.Style?.FontStyle ?? Windows.UI.Text.FontStyle.Normal,
                    };
                    element = btn;
                }
                else
                {
                    // Optimization: Only draw box if it has background or border, OR if it's a link (handled below)
                    // But we can't easily check if it's a link here without checking the tag.
                    // Let's create a Border for everything that isn't a specific control, 
                    // but we need to ensure it has a background if we want it to be hit-testable for links.
                    
                    var bg = node.Style?.Background;
                    var borderBrush = node.Style?.BorderBrush;
                    var borderThick = node.Style?.BorderThickness ?? new Thickness(0);

                    if (bg != null || (borderBrush != null && borderThick != default(Thickness)) || tag == "A")
                    {
                        element = new Border
                        {
                            Width = EnsureValid(node.Bounds.Width),
                            Height = EnsureValid(node.Bounds.Height),
                            Background = bg,
                            BorderBrush = borderBrush,
                            BorderThickness = borderThick,
                            CornerRadius = node.Style?.BorderRadius ?? new CornerRadius(0)
                        };
                    }
                }
            }
            else if (node is RenderText textNode)
            {
                var style = node.Style ?? node.Parent?.Style;
                var tb = new TextBlock
                {
                    Text = textNode.Text,
                    FontSize = style?.FontSize ?? 16,
                    Foreground = style?.Foreground ?? new SolidColorBrush(Windows.UI.Colors.Black),
                    FontFamily = style?.FontFamily ?? new FontFamily("Segoe UI"),
                    FontWeight = style?.FontWeight ?? Windows.UI.Text.FontWeights.Normal,
                    TextWrapping = TextWrapping.Wrap
                };

                // Handle Text Decorations
                if (style?.TextDecoration != null)
                {
                    if (style.TextDecoration.Contains("underline"))
                    {
                        tb.Text = ""; // Clear text property
                        var u = new Windows.UI.Xaml.Documents.Underline();
                        u.Inlines.Add(new Windows.UI.Xaml.Documents.Run { Text = textNode.Text });
                        tb.Inlines.Add(u);
                    }
                    else
                    {
                        if (node.Bounds.Width > 0) tb.Width = node.Bounds.Width;
                        element = tb;
                    }
                }
                else
                {
                    if (node.Bounds.Width > 0) tb.Width = node.Bounds.Width;
                    element = tb;
                }
            }

            // Handle Links
            // Check if this node is an anchor or has an anchor ancestor
            RenderObject current = node;
            string href = null;

            while (current != null)
            {
                if (current.Node != null && 
                    current.Node.Tag != null && 
                    current.Node.Tag.Equals("A", StringComparison.OrdinalIgnoreCase))
                {
                    if (current.Node.Attr != null && current.Node.Attr.ContainsKey("href"))
                    {
                        href = current.Node.Attr["href"];
                        break; // Found the nearest anchor
                    }
                }
                current = current.Parent;
            }

            if (href != null && element != null)
            {
                var uri = ResolveUri(_baseUri, href);
                if (uri != null)
                {
                    // Make sure it's hit-testable
                    if (element is Border b && b.Background == null)
                    {
                        b.Background = new SolidColorBrush(Windows.UI.Colors.Transparent);
                    }
                    else if (element is TextBlock tb)
                    {
                        // TextBlock is hit-testable by default if it has text
                    }

                    // Attach handler
                    element.Tapped += (s, e) =>
                    {
                        e.Handled = true;
                        _onNavigate?.Invoke(uri);
                    };
                }
            }

            return element;
        }

        private static Uri ResolveUri(Uri baseUri, string href)
        {
            if (string.IsNullOrWhiteSpace(href)) return null;
            href = href.Trim();

            // Handle ms-appx explicitly if passed as relative or absolute
            if (href.StartsWith("ms-appx:", StringComparison.OrdinalIgnoreCase))
            {
                try { return new Uri(href); } catch { return null; }
            }

            // protocol-relative //host/path
            if (href.StartsWith("//"))
            {
                try { return new Uri((baseUri?.Scheme ?? "https") + ":" + href); } catch { return null; }
            }

            Uri abs;
            if (Uri.TryCreate(href, UriKind.Absolute, out abs)) return abs;
            
            // Relative path
            if (baseUri != null)
            {
                try { return new Uri(baseUri, href); } catch { return null; }
            }
            
            // Fallback for relative paths without base (assume local ms-appx root?)
            // This is risky, but useful for local test files
            try { return new Uri("ms-appx:///" + href.TrimStart('/')); } catch { return null; }
        }
        private async void LoadDataUriAsync(Image img, string dataUri)
        {
            try
            {
                var commaIndex = dataUri.IndexOf(',');
                if (commaIndex > 5)
                {
                    var base64 = dataUri.Substring(commaIndex + 1);
                    var bytes = Convert.FromBase64String(base64);
                    var stream = new InMemoryRandomAccessStream();
                    await stream.WriteAsync(bytes.AsBuffer());
                    stream.Seek(0);
                    
                    var bmp = new Windows.UI.Xaml.Media.Imaging.BitmapImage();
                    bmp.SetSource(stream);
                    img.Source = bmp;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[IMG DATA FAIL] {ex.Message}");
                img.Visibility = Visibility.Collapsed;
            }
        }
    }
}
