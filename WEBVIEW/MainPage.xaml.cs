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
using BrowserCore.Api; // Added project include for BrowserApi.cs
using Windows.Web.Http;
using Windows.Storage;

namespace WEBVIEW
{
    // Clean, single coherent implementation of MainPage. Removed corrupted duplicate blocks and legacy rendering pipeline.
    public sealed partial class MainPage : Page
    {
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

                _resources = new ResourceManager(_http);

                // Register visual root for any JS hit-test logic (ignore failures on older devices)
                try { if (ContentArea != null) JavaScriptEngine.RegisterVisualRoot(ContentArea); } catch { }
                try { if (ContentArea != null) ContentArea.Background = new SolidColorBrush(Windows.UI.Colors.White); } catch { }
                try
                {
                    if (ContentHost != null && ContentHost.Children.Count == 0)
                            if (ContentHost.Children != null)
                                ContentHost.Children.Add(new TextBlock { Text = "BOOT OK — UI pipeline alive", FontSize = 16, Margin = new Thickness(8, 6, 8, 6) });
                }
                catch { }

                // Welcome engine (only used for start page HTML)
                _welcomeEngine.EnableJavaScript = true;
                _welcomeEngine.RepaintReady += Engine_RepaintReady;
                _welcomeEngine.LoadingChanged += (s, loading) => Ui(() =>
                {
                    if (LoadingRing != null) LoadingRing.IsActive = loading;
                    if (LoadingOverlay != null) LoadingOverlay.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
                });

                // Browser facade wiring
                _browser = new BrowserHost(); // BrowserHost now compiled via BrowserApi.cs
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

                RunNilJsStartupTest();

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

            // --- UI thread helpers -------------------------------------------------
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

            // --- Navigation helpers ------------------------------------------------
            private void UpdateCurrentLocation(Uri uri)
            {
                _currentUri = uri;
                if (uri == null) return;
                Ui(() =>
                {
                    try { if (Omnibox != null) Omnibox.Text = uri.AbsoluteUri; } catch { }
                    try { if (SearchBox != null) SearchBox.Text = uri.AbsoluteUri; } catch { }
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
                    var tb = sender as TextBox;
                    if (tb != null && !string.IsNullOrWhiteSpace(tb.Text)) return tb.Text.Trim();
                }
                catch { }
                try { if (SearchBox != null && !string.IsNullOrWhiteSpace(SearchBox.Text)) return SearchBox.Text.Trim(); } catch { }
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
                if (!address.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                {
                    var raw = address.Trim();
                    address = LooksLikeUrl(raw) ? ("https://" + raw) : BuildSearchUrl(raw);
                }
                ClearStartupStatus();
                ResetContentHost();
                await _browser.NavigateAsync(address);
            }

            // --- Welcome page ------------------------------------------------------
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
                    if (vw <= 0) { try { vw = Window.Current.Bounds.Width; } catch { vw = 360; } }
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


            // --- Repaint pipeline --------------------------------------------------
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
                    // Load NiL.JS lazily so the WP8.1 runtime can handle missing System.ICloneable gracefully.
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
                if (ctx == null || contextType == null) return "NiL.JS startup skipped: no context instance.";

                MethodInfo evalMethod = null;
                ParameterInfo[] evalParameters = null;
                int evalScriptIndex = -1;

                MethodInfo getVariableMethod = null;
                ParameterInfo[] getVariableParameters = null;
                int getVariableNameIndex = -1;

                IEnumerable<MethodInfo> EnumerateCandidateMethods()
                {
                    var currentInfo = contextType.GetTypeInfo();
                    while (currentInfo != null)
                    {
                        foreach (var method in currentInfo.DeclaredMethods)
                        {
                            yield return method;
                        }

                        var baseType = currentInfo.BaseType;
                        currentInfo = baseType != null ? baseType.GetTypeInfo() : null;
                    }
                }

                bool IsEvalCandidate(string methodName, ParameterInfo[] parameters)
                {
                    if (string.IsNullOrEmpty(methodName) || parameters == null || parameters.Length == 0) return false;
                    if (!string.Equals(methodName, "Eval", StringComparison.Ordinal) && !string.Equals(methodName, "Evaluate", StringComparison.Ordinal)) return false;
                    return Array.Exists(parameters, p => p?.ParameterType == typeof(string));
                }

                foreach (var method in EnumerateCandidateMethods())
                {
                    try
                    {
                        if (method == null) continue;
                        var parameters = method.GetParameters();

                        if (IsEvalCandidate(method.Name, parameters))
                        {
                            var candidateIndex = Array.FindIndex(parameters, p => p?.ParameterType == typeof(string));
                            if (candidateIndex >= 0 && (evalMethod == null || parameters.Length < evalParameters.Length))
                            {
                                evalMethod = method;
                                evalParameters = parameters;
                                evalScriptIndex = candidateIndex;
                            }
                            continue;
                        }

                        if (string.Equals(method.Name, "GetVariable", StringComparison.Ordinal))
                        {
                            var candidateIndex = Array.FindIndex(parameters, p => p?.ParameterType == typeof(string));
                            if (candidateIndex >= 0 && (getVariableMethod == null || parameters.Length < getVariableParameters.Length))
                            {
                                getVariableMethod = method;
                                getVariableParameters = parameters;
                                getVariableNameIndex = candidateIndex;
                            }
                        }
                    }
                    catch { }
                }

                if (evalMethod == null || evalParameters == null || evalScriptIndex < 0)
                {
                    return "NiL.JS startup skipped: Eval API unavailable.";
                }

                object[] BuildInvocationArgs(ParameterInfo[] parameters, int stringIndex, string stringValue)
                {
                    if (parameters == null) return null;
                    var args = new object[parameters.Length];
                    for (int i = 0; i < parameters.Length; i++)
                    {
                        var param = parameters[i];
                        if (param == null) return null;

                        if (i == stringIndex)
                        {
                            args[i] = stringValue;
                            continue;
                        }

                        if (param.HasDefaultValue)
                        {
                            var defaultValue = param.DefaultValue;
                            args[i] = defaultValue == null ? null : defaultValue;
                            continue;
                        }

                        if (param.IsOptional)
                        {
                            args[i] = Type.Missing;
                            continue;
                        }

                        var paramType = param.ParameterType;
                        if (paramType == null || !paramType.GetTypeInfo().IsValueType || Nullable.GetUnderlyingType(paramType) != null)
                        {
                            args[i] = null;
                            continue;
                        }

                        try
                        {
                            args[i] = Activator.CreateInstance(paramType);
                        }
                        catch
                        {
                            return null;
                        }
                    }
                    return args;
                }

                try
                {
                    var initArgs = BuildInvocationArgs(evalParameters, evalScriptIndex, "var output=''; var console={ log:function(msg){ output += String(msg) + '\\n'; } }; output;");
                    var logArgs = BuildInvocationArgs(evalParameters, evalScriptIndex, "console.log('This is a JavaScript engine written in C#.\\nThis engine can perform js code on .NET 4 and 4.5, Universal Windows Platform and .NET Core');");

                    if (initArgs == null || logArgs == null)
                    {
                        return "NiL.JS startup skipped: Eval API unsupported signature.";
                    }

                    evalMethod.Invoke(ctx, initArgs);
                    evalMethod.Invoke(ctx, logArgs);

                    object output = null;
                    if (getVariableMethod != null && getVariableParameters != null && getVariableNameIndex >= 0)
                    {
                        var getArgs = BuildInvocationArgs(getVariableParameters, getVariableNameIndex, "output");
                        if (getArgs != null)
                        {
                            output = getVariableMethod.Invoke(ctx, getArgs);
                        }
                    }
                    var text = output != null ? output.ToString() : "(no output)";
                    if (text == null) text = "(null output)";
                    return "NiL.JS startup: " + text.Replace("\r\n", " ").Replace("\n", " ").Trim();
                }
                catch (TargetInvocationException invocationEx)
                {
                    var inner = invocationEx.InnerException;
                    var detail = inner != null ? (inner.GetType().Name + ": " + inner.Message) : invocationEx.Message;
                    return "NiL.JS startup failed: " + detail;
                }
                catch (Exception ex)
                {
                    return "NiL.JS startup failed: " + ex.GetType().Name + ": " + ex.Message;
                }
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

            // --- Buttons / UI events ----------------------------------------------
            private async void SearchButton_Click(object sender, RoutedEventArgs e) => await NavigateAsync(GetAddressFromUI());
            private async void GoButton_Click(object sender, RoutedEventArgs e) => await NavigateAsync(GetAddressFromUI(sender));
            private async void SearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
            {
                if (e.Key == Windows.System.VirtualKey.Enter)
                {
                    e.Handled = true;
                    await NavigateAsync(GetAddressFromUI(sender));
                }
            }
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

            // --- Resize handling ---------------------------------------------------
            private async void MainPage_SizeChanged(object sender, SizeChangedEventArgs e)
            {
                try
                {
                    if (_currentUri != null && e.PreviousSize.Width > 0 && e.PreviousSize.Height > 0)
                    {
                        // In future: inform BrowserHost of viewport change instead of full reload
                        await _browser.NavigateAsync(_currentUri.AbsoluteUri);
                    }
                }
                catch { }
            }

            // --- Error / fallback helpers -----------------------------------------
            public void ShowGlobalError(string message)
            {
                UpdateStatusMessage("Error: " + (message ?? string.Empty), overrideStartup: true);
                try { if (LoadingRing != null) LoadingRing.IsActive = false; } catch { }
                try { if (LoadingOverlay != null) LoadingOverlay.Visibility = Visibility.Collapsed; } catch { }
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
