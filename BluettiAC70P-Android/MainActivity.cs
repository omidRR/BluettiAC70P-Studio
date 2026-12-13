using System.Text.Json;
using Android;
using Android.App;
using Android.Content.PM;
using Android.Content.Res;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Webkit;
using Android.Widget;
using BluettiAC70P.Android.Bluetooth;
using BluettiAC70P.Android.Services;
using Java.Interop;

namespace BluettiAC70P.Android;

[Activity(
    Label = "BLUETTI AC70P Studio",
    MainLauncher = true,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.KeyboardHidden | ConfigChanges.SmallestScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.UiMode,
    WindowSoftInputMode = SoftInput.AdjustResize)]
public sealed class MainActivity : Activity
{
    private const int PermRequestCode = 7041;
    private const string VirtualOrigin = "https://ac70p.studio.local";

    private WebView? _webView;
    private FrameLayout? _container;
    private AndroidStationManager? _manager;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        _manager = new AndroidStationManager(this);

        _webView = new WebView(this);
        _container = new FrameLayout(this);
        _container.AddView(_webView, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.MatchParent));
        _container.SetOnApplyWindowInsetsListener(new SystemBarInsetsListener());

        ApplySystemBarTheme(isDark: true);

        var settings = _webView.Settings;
        settings.JavaScriptEnabled = true;
        settings.DomStorageEnabled = true;
        settings.AllowFileAccess = false;
        settings.SetSupportZoom(false);
        settings.BuiltInZoomControls = false;
        settings.DisplayZoomControls = false;
        settings.MixedContentMode = MixedContentHandling.AlwaysAllow;

        _webView.AddJavascriptInterface(new Ac70pJsBridge(this, _manager, _webView), "BluettiAndroid");
        _webView.SetWebViewClient(new LocalAssetWebViewClient(Assets!));
        _webView.SetWebChromeClient(new WebChromeClient());

        SetContentView(_container);
        _container.RequestApplyInsets();
        _webView.LoadUrl($"{VirtualOrigin}/index.html");

        EnsureBlePermissions();
    }

    public void ApplySystemBarTheme(bool isDark)
    {
        var bg = Color.ParseColor(isDark ? "#080c11" : "#f3f6fa");
#pragma warning disable CA1422
        Window?.SetStatusBarColor(bg);
        Window?.SetNavigationBarColor(bg);
#pragma warning restore CA1422
        Window?.DecorView?.SetBackgroundColor(bg);
        _container?.SetBackgroundColor(bg);
        _webView?.SetBackgroundColor(bg);

        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            var ctrl = Window?.InsetsController;
            if (ctrl is not null)
            {
                int mask = (int)(WindowInsetsControllerAppearance.LightStatusBars | WindowInsetsControllerAppearance.LightNavigationBars);
                ctrl.SetSystemBarsAppearance(isDark ? 0 : mask, mask);
            }
        }
        else if (Window?.DecorView is not null)
        {
#pragma warning disable CA1422
            var flags = (int)Window.DecorView.SystemUiVisibility;
            int lightFlags = (int)(SystemUiFlags.LightStatusBar | SystemUiFlags.LightNavigationBar);
            Window.DecorView.SystemUiVisibility = (StatusBarVisibility)(isDark ? (flags & ~lightFlags) : (flags | lightFlags));
#pragma warning restore CA1422
        }
    }

    public void EnsureBlePermissions()
    {
        if (AndroidBleClient.HasBlePermissions(this))
        {
            _manager?.StartIfNeeded();
            return;
        }

        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            RequestPermissions([Manifest.Permission.BluetoothScan, Manifest.Permission.BluetoothConnect], PermRequestCode);
        }
        else
        {
            RequestPermissions([Manifest.Permission.AccessFineLocation, Manifest.Permission.AccessCoarseLocation], PermRequestCode);
        }
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == PermRequestCode && AndroidBleClient.HasBlePermissions(this))
        {
            _manager?.NotifyPermissionsGranted();
        }
        else
        {
            _manager?.StartIfNeeded();
        }
    }

    public override bool OnKeyDown(Keycode keyCode, KeyEvent? e)
    {
        if (keyCode == Keycode.Back && _webView is not null)
        {
            _webView.EvaluateJavascript(
                "(function(){ if(window.__closeTopModal && window.__closeTopModal()) return 'closed'; return 'exit'; })()",
                new BackCheckCallback(this));
            return true;
        }
        return base.OnKeyDown(keyCode, e);
    }

    protected override void OnDestroy()
    {
        base.OnDestroy();
        _webView?.Destroy();
        if (_manager is not null)
            _ = _manager.DisposeAsync();
    }

    private sealed class SystemBarInsetsListener : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        public WindowInsets OnApplyWindowInsets(View? v, WindowInsets? insets)
        {
            if (v is null || insets is null) return insets!;
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                var bars = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout());
                v.SetPadding(bars.Left, bars.Top, bars.Right, bars.Bottom);
                return WindowInsets.Consumed!;
            }
            else
            {
#pragma warning disable CA1422
                v.SetPadding(insets.SystemWindowInsetLeft, insets.SystemWindowInsetTop, insets.SystemWindowInsetRight, insets.SystemWindowInsetBottom);
                return insets.ConsumeSystemWindowInsets()!;
#pragma warning restore CA1422
            }
        }
    }

    private sealed class BackCheckCallback(MainActivity activity) : Java.Lang.Object, IValueCallback
    {
        public void OnReceiveValue(Java.Lang.Object? value)
        {
            var s = value?.ToString()?.Trim('"');
            if (s != "closed")
                activity.Finish();
        }
    }

    private sealed class LocalAssetWebViewClient(AssetManager assets) : WebViewClient
    {
        public override WebResourceResponse? ShouldInterceptRequest(WebView? view, IWebResourceRequest? request)
        {
            var url = request?.Url;
            if (url is null || !string.Equals(url.Host, "ac70p.studio.local", StringComparison.OrdinalIgnoreCase))
                return base.ShouldInterceptRequest(view, request);

            string rel = (url.EncodedPath ?? "/index.html").TrimStart('/');
            if (string.IsNullOrEmpty(rel)) rel = "index.html";

            string assetPath = $"web/{rel}";
            try
            {
                var stream = assets.Open(assetPath);
                string mime = rel.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ? "text/html"
                    : rel.EndsWith(".js", StringComparison.OrdinalIgnoreCase) ? "application/javascript"
                    : rel.EndsWith(".woff2", StringComparison.OrdinalIgnoreCase) ? "font/woff2"
                    : rel.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png"
                    : rel.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ? "image/jpeg"
                    : rel.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) ? "image/svg+xml"
                    : rel.EndsWith(".css", StringComparison.OrdinalIgnoreCase) ? "text/css"
                    : "application/octet-stream";

                var resp = new WebResourceResponse(mime, "utf-8", stream);
                resp.ResponseHeaders = new Dictionary<string, string>
                {
                    ["Cache-Control"] = "no-store",
                    ["Access-Control-Allow-Origin"] = "*"
                };
                return resp;
            }
            catch
            {
                return base.ShouldInterceptRequest(view, request);
            }
        }
    }

    private sealed class Ac70pJsBridge(MainActivity activity, AndroidStationManager manager, WebView webView) : Java.Lang.Object
    {
        [JavascriptInterface]
        [Export("callApi")]
        public void CallApi(int reqId, string method, string path, string bodyJson)
        {
            _ = Task.Run(async () =>
            {
                var (status, json) = await manager.HandleApiAsync(method ?? "GET", path ?? "/api/now", bodyJson ?? "{}");
                var safeJsonLiteral = JsonSerializer.Serialize(json);
                activity.RunOnUiThread(() =>
                {
                    webView.EvaluateJavascript($"window.__androidBridgeResolve && window.__androidBridgeResolve({reqId}, {status}, {safeJsonLiteral});", null);
                });
            });
        }

        [JavascriptInterface]
        [Export("requestBlePermissions")]
        public void RequestBlePermissions()
        {
            activity.RunOnUiThread(() => activity.EnsureBlePermissions());
        }

        [JavascriptInterface]
        [Export("hasBlePermissions")]
        public bool HasBlePermissions() => AndroidBleClient.HasBlePermissions(activity);

        [JavascriptInterface]
        [Export("setThemeMode")]
        public void SetThemeMode(bool isDark)
        {
            activity.RunOnUiThread(() => activity.ApplySystemBarTheme(isDark));
        }
    }
}
