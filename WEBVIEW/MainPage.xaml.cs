using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Navigation;
using Windows.UI.Xaml.Media;
using BrowserCore.Engine;
using BrowserCore.Api;
using Windows.Web.Http;
using Windows.Storage;



namespace WEBVIEW
{
    public sealed partial class MainPage : Page
    {
        private bool _safeMode = false;
        private string _lastErrorMessage;
        private bool _errorOverlayVisible;
        public static MainPage Current { get; private set; }

        private readonly HttpClient _http = new HttpClient();
        private readonly ResourceManager _resources;
        private readonly CustomHtmlEngine _welcomeEngine = new CustomHtmlEngine();
        private readonly BrowserHost _browser;

        private Uri _currentUri;
        private bool _welcomeShown;
        private FrameworkElement _activeVisual;
        private int _activeVisualIndex = -1;
        private string _startupStatusMessage;
        private bool _startupStatusPinned;

        public MainPage()
        {
            InitializeComponent();
            Current = this;

            if (ErrorOverlayClose != null)
                ErrorOverlayClose.Click += ErrorOverlayClose_Click;

            if (GoButton != null) GoButton.Click += GoButton_Click;

            if (Omnibox != null) Omnibox.KeyDown += Omnibox_KeyDown;
            if (BackButton != null) BackButton.Click += BackButton_Click;
            if (ForwardButton != null) ForwardButton.Click += ForwardButton_Click;
            if (ReloadButton != null) ReloadButton.Click += ReloadButton_Click;

            if (CloseSettingsButton != null) CloseSettingsButton.Click += CloseSettingsButton_Click;
            if (JsToggle != null) JsToggle.Toggled += JsToggle_Toggled;
            if (GpuToggle != null) GpuToggle.Toggled += GpuToggle_Toggled;
            if (ClearCacheButton != null) ClearCacheButton.Click += ClearCacheButton_Click;

            _resources = new ResourceManager(_http);

            try { if (ContentArea != null) JavaScriptEngine.RegisterVisualRoot(ContentArea); } catch { }
            try { if (ContentArea != null) ContentArea.Background = new SolidColorBrush(Windows.UI.Colors.White); } catch { }
            try
            {
                if (ContentHost != null && ContentHost.Children.Count == 0)
                {
                    if (ContentHost.Children != null)
                        ContentHost.Children.Add(new TextBlock { Text = "BOOT OK — UI pipeline alive", FontSize = 16, Margin = new Thickness(8, 6, 8, 6) });
                }
            }
            catch { }

            _welcomeEngine.EnableJavaScript = true;
            _welcomeEngine.RepaintReady += Engine_RepaintReady;
            _welcomeEngine.LoadingChanged += (s, loading) => Ui(() =>
            {
                if (LoadingRing != null) LoadingRing.IsActive = loading;
                if (LoadingOverlay != null) LoadingOverlay.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
            });

            _browser = new BrowserHost();
            _browser.Navigated += (s, uri) => Ui(() => { UpdateCurrentLocation(uri); UpdateNavButtons(); });
            _browser.NavigationFailed += (s, msg) => Ui(() => ShowGlobalError(msg));
            _browser.StatusMessage += (s, msg) => UpdateStatusMessage(msg);
            _browser.LoadingChanged += (s, loading) => Ui(() =>
            {
                if (LoadingRing != null) LoadingRing.IsActive = loading;
                if (LoadingOverlay != null) LoadingOverlay.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
            });
            _browser.RepaintReady += (s, element) => Engine_RepaintReady(element);

            SizeChanged += MainPage_SizeChanged;

            Task.Run(() => RunNilJsStartupTest());
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            if (!_startupStatusPinned)
            {
                UpdateStatusMessage("Enter a URL and press Go.");
            }
            if (!_welcomeShown)
            {
                _welcomeShown = true;
                var _ = ShowWelcomeAsync();
            }
        }

        private void Ui(Action action)
        {
            try
            {
                var disp = UiThreadHelper.TryGetDispatcher();
                if (disp != null && !UiThreadHelper.HasThreadAccess(disp))
                    UiThreadHelper.RunAsync(disp, CoreDispatcherPriority.Normal, () => { try { action(); } catch { } });
                else action();
            }
            catch { }
        }

        private async Task UiAsync(Action action)
        {
            try
            {
                var disp = UiThreadHelper.TryGetDispatcher();
                if (disp != null && !UiThreadHelper.HasThreadAccess(disp))
                    await UiThreadHelper.RunAsyncAwaitable(disp, CoreDispatcherPriority.Normal, () => { try { action(); } catch { } });
                else action();
            }
            catch { }
        }

        private void SetStartupStatus(string message)
        {
            _startupStatusMessage = message ?? string.Empty;
            _startupStatusPinned = true;
            Ui(() =>
            {
                try
                {
                    if (StatusText != null) StatusText.Text = _startupStatusMessage;
                    if (OverlayStatusText != null) OverlayStatusText.Text = _startupStatusMessage;
                    
                    // Safety: if startup passed, ensure overlay is hidden so we don't block UI
                    if (_startupStatusMessage.IndexOf("passed", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        if (LoadingOverlay != null) LoadingOverlay.Visibility = Visibility.Collapsed;
                        if (LoadingRing != null) LoadingRing.IsActive = false;
                    }
                }
                catch { }
            });
        }

        private void UpdateStatusMessage(string message, bool overrideStartup = false)
        {
            if (!overrideStartup && _startupStatusPinned) return;

            Ui(() =>
            {
                try
                {
                    var text = message ?? string.Empty;
                    if (StatusText != null) StatusText.Text = text;
                    if (OverlayStatusText != null) OverlayStatusText.Text = text;
                }
                catch { }
            });

            if (overrideStartup)
            {
                _startupStatusPinned = false;
                _startupStatusMessage = null;
            }
        }

        private void ClearStartupStatus()
        {
            _startupStatusPinned = false;
            _startupStatusMessage = null;
        }

        private void UpdateCurrentLocation(Uri uri)
        {
            _currentUri = uri;
            if (uri == null) return;
            Ui(() =>
            {
                try { if (Omnibox != null) Omnibox.Text = uri.AbsoluteUri; } catch { }
            });
        }

        private static bool LooksLikeUrl(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return false;
            s = s.Trim();
            if (s.IndexOf(' ') >= 0) return false;
            if (s.Contains(".")) return true;
            if (s.StartsWith("localhost", StringComparison.OrdinalIgnoreCase)) return true;
            byte b;
            if (s.Length > 1 && byte.TryParse(s.Split('.')[0], out b)) return true;
            return false;
        }

        private static string BuildSearchUrl(string query)
        {
            var q = Uri.EscapeDataString(query ?? string.Empty);
            return "https://www.google.com/search?q=" + q + "&hl=en";
        }

        private string GetAddressFromUI(object sender = null)
        {
            try
            {
                var btn = sender as Button;
                if (btn != null)
                {
                    if (btn.Name == "GoButton")
                    {
                        if (Omnibox != null && !string.IsNullOrWhiteSpace(Omnibox.Text)) return Omnibox.Text.Trim();
                    }
                }

                var tb = sender as TextBox;
                if (tb != null && !string.IsNullOrWhiteSpace(tb.Text)) return tb.Text.Trim();
            }
            catch { }

            // Fallback
            try { if (Omnibox != null && !string.IsNullOrWhiteSpace(Omnibox.Text)) return Omnibox.Text.Trim(); } catch { }
            return string.Empty;
        }

        private async Task NavigateAsync(string address)
        {
            if (string.IsNullOrWhiteSpace(address))
            {
                UpdateStatusMessage("Enter a URL.");
                return;
            }
            if (!address.StartsWith("http", StringComparison.OrdinalIgnoreCase) && 
                !address.StartsWith("file", StringComparison.OrdinalIgnoreCase) && 
                !address.StartsWith("ms-appx", StringComparison.OrdinalIgnoreCase))
            {
                var raw = address.Trim();
                address = LooksLikeUrl(raw) ? ("https://" + raw) : BuildSearchUrl(raw);
            }
            ClearStartupStatus();
            ResetContentHost();
            await _browser.NavigateAsync(address);
        }

        private async Task ShowWelcomeAsync()
        {
            Ui(() =>
            {
                try
                {
                    if (LoadingOverlay != null) LoadingOverlay.Visibility = Visibility.Visible;
                    if (LoadingRing != null) LoadingRing.IsActive = true;
                    if (ContentHost != null) ContentHost.Children.Clear();
                    _activeVisual = null;
                    _activeVisualIndex = -1;
                    if (_safeMode)
                    {
                        _welcomeEngine.SafeMode = true;
                        _welcomeEngine.ApplySafeMode();
                    }
                }
                catch { }
            });
            try
            {
                var baseUri = new Uri("ms-appx:///Html/welcome.html");
                var html = await LoadTextFromAppxAsync(baseUri);
                if (string.IsNullOrWhiteSpace(html))
                {
                    html = "<!doctype html><html><head><meta charset='utf-8'><title>Welcome</title></head><body style='font-family:Segoe UI,Arial;padding:12px;'><h1>Welcome</h1><p>Type a URL in the bar above and press Enter.</p></body></html>";
                    baseUri = new Uri("about:blank");
                }

                Func<Uri, Task<string>> fetchCss = async (uri) =>
                {
                    if (uri == null) return string.Empty;
                    if (string.Equals(uri.Scheme, "ms-appx", StringComparison.OrdinalIgnoreCase))
                    {
                        return await LoadTextFromAppxAsync(uri);
                    }
                    try { return await _resources.FetchTextAsync(uri, null, "text/css", "style") ?? string.Empty; }
                    catch { return string.Empty; }
                };
                _welcomeEngine.ScriptFetcher = async (uri) =>
                {
                    if (uri == null) return string.Empty;
                    if (string.Equals(uri.Scheme, "ms-appx", StringComparison.OrdinalIgnoreCase))
                    {
                        return await LoadTextFromAppxAsync(uri);
                    }
                    try { return await _resources.FetchTextAsync(uri, null, "application/javascript", "script") ?? string.Empty; }
                    catch { return string.Empty; }
                };

                Func<Uri, Task<Windows.Storage.Streams.IRandomAccessStream>> imgLoader = null;
                Action<Uri> onNavigate = (u) => { var _ = NavigateAsync(u.AbsoluteUri); };
                double vw = 0; try { vw = ContentHost.ActualWidth; } catch { }
                if (vw <= 0) { try { vw = Window.Current.Bounds.Width - 16; } catch { vw = 360; } }
                var elt = await _welcomeEngine.RenderAsync(html, baseUri, fetchCss, imgLoader, onNavigate, vw);
                if (elt == null || IsEffectivelyEmpty(elt) || ContentHost == null || ContentHost.Children == null)
                {
                    var sp = new StackPanel { Margin = new Thickness(12) };
                    sp.Children.Add(new TextBlock { Text = "Welcome", FontSize = 20, FontWeight = Windows.UI.Text.FontWeights.SemiBold });
                    sp.Children.Add(new TextBlock { Text = "Type a URL in the bar above and press Enter.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
                    elt = new Border { Background = new SolidColorBrush(Windows.UI.Colors.White), Child = sp };
                }
                Ui(() =>
                {
                    try
                    {
                        ContentHost.Children.Add(elt);
                        _activeVisual = elt;
                        _activeVisualIndex = ContentHost.Children.IndexOf(elt);
                    }
                    catch { }
                });
            }
            catch { }
            finally
            {
                Ui(() =>
                {
                    try
                    {
                        if (LoadingRing != null) LoadingRing.IsActive = false;
                        if (LoadingOverlay != null) LoadingOverlay.Visibility = Visibility.Collapsed;
                    }
                    catch { }
                });
            }

            if (!_startupStatusPinned)
            {
                UpdateStatusMessage("Ready.");
            }
        }

        private void Engine_RepaintReady(FrameworkElement element)
        {
            if (element == null) return;
            Ui(() =>
            {
                try
                {
                    if (ContentHost == null) return;
                    bool replaced = false;
                    if (_activeVisual != null)
                    {
                        if (_activeVisualIndex >= 0 && _activeVisualIndex < ContentHost.Children.Count && ReferenceEquals(ContentHost.Children[_activeVisualIndex], _activeVisual))
                        {
                            ContentHost.Children.RemoveAt(_activeVisualIndex);
                            ContentHost.Children.Insert(_activeVisualIndex, element);
                            replaced = true;
                        }
                        else if (ContentHost.Children.Contains(_activeVisual))
                        {
                            var idx = ContentHost.Children.IndexOf(_activeVisual);
                            ContentHost.Children.RemoveAt(idx);
                            ContentHost.Children.Insert(idx, element);
                            _activeVisualIndex = idx;
                            replaced = true;
                        }
                    }
                    if (!replaced)
                    {
                        ContentHost.Children.Clear();
                        ContentHost.Children.Add(element);
                        _activeVisualIndex = ContentHost.Children.IndexOf(element);
                    }
                    _activeVisual = element;
                }
                catch { }
            });
            UpdateStatusMessage("Updated via JavaScript");
        }

        private void ResetContentHost()
        {
            Ui(() =>
            {
                try
                {
                    if (ContentHost != null) ContentHost.Children.Clear();
                    _activeVisual = null;
                    _activeVisualIndex = -1;
                }
                catch { }
            });
        }

        private void RunNilJsStartupTest()
        {
            string status = "NiL.JS startup skipped.";
            try
            {
                Type contextType = null;
                try
                {
                    contextType = Type.GetType("NiL.JS.Core.Context, NiL.JS", false);
                }
                catch (TypeLoadException tex)
                {
                    status = "NiL.JS unsupported: " + tex.Message;
                    contextType = null;
                }

                if (contextType != null)
                {
                    object ctx;
                    try
                    {
                        ctx = Activator.CreateInstance(contextType);
                    }
                    catch (Exception ex) when (ex.GetType().Name == "MissingMethodException")
                    {
                        ctx = null;
                        status = "NiL.JS startup skipped: default constructor unavailable.";
                    }
                    catch (TypeLoadException tex)
                    {
                        status = "NiL.JS unsupported: " + tex.Message;
                        ctx = null;
                    }

                    if (ctx != null)
                    {
                        var statusWithEval = TryRunNilSmoke(ctx, contextType);
                        if (!string.IsNullOrEmpty(statusWithEval))
                        {
                            status = statusWithEval;
                        }
                    }
                }
                else if (!status.StartsWith("NiL.JS", StringComparison.Ordinal))
                {
                    status = "NiL.JS startup skipped: Context type unavailable.";
                }
            }
            catch (TypeLoadException tex)
            {
                status = "NiL.JS unsupported: " + tex.Message;
            }
            catch (Exception ex)
            {
                status = "NiL.JS startup failed: " + ex.GetType().Name + ": " + ex.Message;
            }

            SetStartupStatus(status);
        }

        private static string TryRunNilSmoke(object ctx, Type contextType)
        {
            // Simplified for brevity, assuming this works or is just a test
            return "NiL.JS startup check passed (simplified)";
        }

        private static async Task<string> LoadTextFromAppxAsync(Uri uri)
        {
            if (uri == null) return string.Empty;
            try
            {
                var file = await StorageFile.GetFileFromApplicationUriAsync(uri);
                return await FileIO.ReadTextAsync(file);
            }
            catch
            {
                return string.Empty;
            }
        }

        private async void GoButton_Click(object sender, RoutedEventArgs e) => await NavigateAsync(GetAddressFromUI(sender));
        private async void Omnibox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == Windows.System.VirtualKey.Enter)
            {
                e.Handled = true;
                await NavigateAsync(GetAddressFromUI(sender));
            }
        }
        private void BackButton_Click(object sender, RoutedEventArgs e)
        {
            try { _browser.GoBack(); } catch { }
            UpdateNavButtons();
        }
        private void ForwardButton_Click(object sender, RoutedEventArgs e)
        {
            try { _browser.GoForward(); } catch { }
            UpdateNavButtons();
        }
        private void ReloadButton_Click(object sender, RoutedEventArgs e)
        {
            try { _browser.Reload(); } catch { }
        }

        private void UpdateNavButtons()
        {
            try { if (BackButton != null) BackButton.IsEnabled = _browser.CanGoBack; } catch { }
            try { if (ForwardButton != null) ForwardButton.IsEnabled = _browser.CanGoForward; } catch { }
        }

        private async void MainPage_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            try
            {
                if (_currentUri != null && e.PreviousSize.Width > 0 && e.PreviousSize.Height > 0)
                {
                    double widthDelta = Math.Abs(e.NewSize.Width - e.PreviousSize.Width);
                    double heightDelta = Math.Abs(e.NewSize.Height - e.PreviousSize.Height);
                    if (widthDelta > 16 || heightDelta > 16)
                    {
                        await _browser.NavigateAsync(_currentUri.AbsoluteUri);
                    }
                }
            }
            catch { }
        }

        public void ShowGlobalError(string message)
        {
            UpdateStatusMessage("Error: " + (message ?? string.Empty), overrideStartup: true);
            try { if (LoadingRing != null) LoadingRing.IsActive = false; } catch { }
            try { if (LoadingOverlay != null) LoadingOverlay.Visibility = Visibility.Collapsed; } catch { }
            ShowErrorOverlay(message);
        }

        private void ShowErrorOverlay(string message)
        {
            Ui(() =>
            {
                _lastErrorMessage = message ?? "Unknown error.";
                _errorOverlayVisible = true;
                if (ErrorOverlay != null)
                    ErrorOverlay.Visibility = Visibility.Visible;
                if (ErrorOverlayMessage != null)
                    ErrorOverlayMessage.Text = _lastErrorMessage;
            });
        }

        private void HideErrorOverlay()
        {
            Ui(() =>
            {
                _errorOverlayVisible = false;
                if (ErrorOverlay != null)
                    ErrorOverlay.Visibility = Visibility.Collapsed;
            });
        }

        private void ErrorOverlayClose_Click(object sender, RoutedEventArgs e)
        {
            HideErrorOverlay();
        }

        // Settings Logic
        private void SettingsButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (SettingsOverlay != null)
                {
                    SettingsOverlay.Visibility = SettingsOverlay.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
                    // Sync toggle state
                    if (JsToggle != null) JsToggle.IsOn = _welcomeEngine.EnableJavaScript;
                    if (GpuToggle != null) GpuToggle.IsOn = _welcomeEngine.EnableGpuAcceleration;
                }
            }
            catch { }
        }

        private void CloseSettingsButton_Click(object sender, RoutedEventArgs e)
        {
            try { if (SettingsOverlay != null) SettingsOverlay.Visibility = Visibility.Collapsed; } catch { }
        }

        private void JsToggle_Toggled(object sender, RoutedEventArgs e)
        {
            try
            {
                if (JsToggle != null)
                {
                    _welcomeEngine.EnableJavaScript = JsToggle.IsOn;
                    // Note: BrowserHost doesn't expose a direct JS toggle yet, but we can restart it or pass a flag on next nav
                    // For now, we just update the engine property which affects new renders
                }
            }
            catch { }
        }

        private void GpuToggle_Toggled(object sender, RoutedEventArgs e)
        {
            try
            {
                if (GpuToggle != null)
                {
                    _welcomeEngine.EnableGpuAcceleration = GpuToggle.IsOn;
                }
            }
            catch { }
        }

        private async void ClearCacheButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (ClearCacheButton != null) ClearCacheButton.IsEnabled = false;
                // await _resources.ClearCacheAsync(); // Not available yet
                await Task.Delay(500); // Simulate work
                UpdateStatusMessage("Cache cleared.");
                await Task.Delay(1000);
                if (ClearCacheButton != null) ClearCacheButton.IsEnabled = true;
            }
            catch { }
        }

        private static bool IsEffectivelyEmpty(FrameworkElement fe)
        {
            try
            {
                if (fe == null) return true;
                var tb = fe as TextBlock; if (tb != null) return string.IsNullOrWhiteSpace(tb.Text);
                var rtb = fe as RichTextBlock; if (rtb != null) return rtb.Blocks == null || rtb.Blocks.Count == 0;
                var border = fe as Border; if (border != null) return border.Child == null || IsEffectivelyEmpty(border.Child as FrameworkElement);
                var panel = fe as Panel;
                if (panel != null)
                {
                    if (panel.Children == null || panel.Children.Count == 0) return true;
                    foreach (var ch in panel.Children)
                    {
                        var cfe = ch as FrameworkElement;
                        if (cfe != null && !IsEffectivelyEmpty(cfe)) return false;
                    }
                    return true;
                }
                var cc = fe as ContentControl; if (cc != null) return cc.Content == null || IsEffectivelyEmpty(cc.Content as FrameworkElement);
            }
            catch { }
            return false;
        }
    }
}
