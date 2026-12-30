using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace AudioDeck.Tray;

internal sealed class FlyoutForm : Form
{
    private const int DefaultWidth = 486;
    private const int MinHeight = 320;
    private const int MaxHeight = 760;
    private const int EdgeMargin = 8;
    private const double AnimDurationMs = 300.0;
    private const int SlideOffsetPx = 22;

    private readonly string _url;
    private readonly WebView2 _webView;
    private readonly System.Windows.Forms.Timer _animTimer;
    private bool _webViewInitialized;
    private bool _webViewInitializing;
    private long _lastDeactivateTick;
    private long _lastShowTick;
    private bool _isPinned;
    private int _desiredHeight = 540;

    // 300ms open / close kinetic animation state
    private enum AnimMode { None, Opening, Closing }
    private AnimMode _animMode = AnimMode.None;
    private long _animStartTimestamp;
    private double _animStartOpacity;
    private double _animTargetOpacity;
    private int _animStartY;
    private int _animTargetY;
    private int _restX;
    private int _restY;

    public bool IsPinned => _isPinned;

    public FlyoutForm(string url, Icon appIcon)
    {
        _url = url;

        Text = "AUDIO-DECK";
        Icon = appIcon;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.FromArgb(0x13, 0x13, 0x12);
        AutoScaleMode = AutoScaleMode.None;
        KeyPreview = true;
        Width = DefaultWidth;
        Height = _desiredHeight;

        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = Color.FromArgb(0x13, 0x13, 0x12)
        };
        Controls.Add(_webView);

        _animTimer = new System.Windows.Forms.Timer { Interval = 8 };
        _animTimer.Tick += OnAnimTick;

        Deactivate += (_, _) =>
        {
            if (_isPinned || !Visible || _animMode == AnimMode.Closing) return;

            // Grace period right after ShowFlyout so initial activation/WebView2 focus never self-hides
            if (Environment.TickCount64 - _lastShowTick < 340) return;

            // Guard: if focus moved into our own WebView2 child HWND, do not hide
            IntPtr fg = GetForegroundWindow();
            if (fg == Handle || (fg != IntPtr.Zero && IsChild(Handle, fg))) return;

            _lastDeactivateTick = Environment.TickCount64;
            HideFlyout();
        };

        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape)
            {
                e.Handled = true;
                HideFlyout();
            }
        };

        FormClosing += (_, e) =>
        {
            if (e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                HideFlyout();
            }
        };
    }

    public void Prewarm()
    {
        if (_webViewInitialized || _webViewInitializing) return;
        if (!IsHandleCreated) CreateHandle();
        _ = InitializeWebViewAsync();
    }

    private async Task InitializeWebViewAsync()
    {
        if (_webViewInitialized || _webViewInitializing) return;
        _webViewInitializing = true;
        try
        {
            string userDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AudioDeck",
                "WebView2");
            Directory.CreateDirectory(userDataDir);

            var env = await CoreWebView2Environment.CreateAsync(null, userDataDir);
            await _webView.EnsureCoreWebView2Async(env);

            var settings = _webView.CoreWebView2.Settings;
            settings.AreDefaultContextMenusEnabled = false;
            settings.AreDevToolsEnabled = false;
            settings.IsStatusBarEnabled = false;
            settings.IsZoomControlEnabled = false;
            settings.IsBuiltInErrorPageEnabled = true;

            _webView.CoreWebView2.Profile.PreferredColorScheme = CoreWebView2PreferredColorScheme.Dark;

            _webView.Source = new Uri(_url);
            _webViewInitialized = true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[AudioDeck] WebView2 init failed: {ex.Message}");
        }
        finally
        {
            _webViewInitializing = false;
        }
    }

    public void ToggleFlyout()
    {
        // Clicking the tray icon while the flyout is open shifts focus to the taskbar first,
        // firing Deactivate -> HideFlyout() milliseconds before NotifyIcon.MouseClick arrives.
        // Ignore that paired MouseClick so the close animation finishes instead of reopening.
        if (Environment.TickCount64 - _lastDeactivateTick < 380)
        {
            return;
        }

        if (Visible && _animMode != AnimMode.Closing)
        {
            HideFlyout();
            return;
        }

        ShowFlyout();
    }

    public void ShowFlyout()
    {
        if (!_webViewInitialized && !_webViewInitializing)
        {
            _ = InitializeWebViewAsync();
        }

        _lastShowTick = Environment.TickCount64;
        ComputeRestBounds();

        bool wasVisible = Visible;
        double startOpacity = (wasVisible && _animMode == AnimMode.Closing) ? Opacity : 0.0;
        int startY = (wasVisible && _animMode == AnimMode.Closing) ? Location.Y : (_restY + SlideOffsetPx);

        Opacity = startOpacity;
        Location = new Point(_restX, startY);

        if (!wasVisible)
        {
            Show();
        }
        WindowState = FormWindowState.Normal;
        BringToFront();
        Activate();
        SetForegroundWindow(Handle);

        PostWebMessage("deck:open");
        StartAnimation(AnimMode.Opening, startOpacity, 1.0, startY, _restY);
    }

    public void HideFlyout()
    {
        if (!Visible || _animMode == AnimMode.Closing)
            return;

        PostWebMessage("deck:close");
        StartAnimation(AnimMode.Closing, Opacity, 0.0, Location.Y, _restY + SlideOffsetPx);
    }

    public void SetPinned(bool pinned)
    {
        _isPinned = pinned;
        TopMost = true;
    }

    public void SetDesiredHeight(int heightPx)
    {
        int clamped = Math.Clamp(heightPx, MinHeight, MaxHeight);
        if (clamped == _desiredHeight) return;
        _desiredHeight = clamped;
        ComputeRestBounds();
        if (_animMode == AnimMode.None)
        {
            Location = new Point(_restX, _restY);
        }
        else if (_animMode == AnimMode.Opening)
        {
            _animTargetY = _restY;
        }
        else if (_animMode == AnimMode.Closing)
        {
            _animTargetY = _restY + SlideOffsetPx;
        }
    }

    private void StartAnimation(AnimMode mode, double startOp, double targetOp, int startY, int targetY)
    {
        _animMode = mode;
        _animStartTimestamp = Stopwatch.GetTimestamp();
        _animStartOpacity = startOp;
        _animTargetOpacity = targetOp;
        _animStartY = startY;
        _animTargetY = targetY;
        _animTimer.Start();
    }

    private void OnAnimTick(object? sender, EventArgs e)
    {
        if (_animMode == AnimMode.None)
        {
            _animTimer.Stop();
            return;
        }

        double elapsedMs = (Stopwatch.GetTimestamp() - _animStartTimestamp) * 1000.0 / Stopwatch.Frequency;
        double t = Math.Clamp(elapsedMs / AnimDurationMs, 0.0, 1.0);

        // Smooth expressive easing: quintic ease-out on open, smooth cubic ease-in on close
        double eased = _animMode == AnimMode.Opening
            ? 1.0 - Math.Pow(1.0 - t, 3.6)
            : Math.Pow(t, 2.2);

        double curOp = _animStartOpacity + (_animTargetOpacity - _animStartOpacity) * eased;
        int curY = (int)Math.Round(_animStartY + (_animTargetY - _animStartY) * eased);

        Opacity = Math.Clamp(curOp, 0.0, 1.0);
        if (Location.X != _restX || Location.Y != curY)
        {
            Location = new Point(_restX, curY);
        }

        if (t >= 1.0)
        {
            var finished = _animMode;
            _animMode = AnimMode.None;
            _animTimer.Stop();

            if (finished == AnimMode.Closing)
            {
                Hide();
                Opacity = 1.0;
                Location = new Point(_restX, _restY);
            }
            else
            {
                Opacity = 1.0;
                Location = new Point(_restX, _restY);
            }
        }
    }

    private void PostWebMessage(string message)
    {
        try
        {
            if (_webViewInitialized && _webView.CoreWebView2 != null)
            {
                _webView.CoreWebView2.PostWebMessageAsString(message);
            }
        }
        catch { }
    }

    private void ComputeRestBounds()
    {
        Screen screen = Screen.FromPoint(Cursor.Position) ?? Screen.PrimaryScreen!;
        Rectangle wa = screen.WorkingArea;

        int maxAllowedH = Math.Min(MaxHeight, Math.Max(MinHeight, wa.Height - (EdgeMargin * 2)));
        int h = Math.Clamp(_desiredHeight, MinHeight, maxAllowedH);
        int w = Math.Min(DefaultWidth, wa.Width - (EdgeMargin * 2));

        Width = w;
        Height = h;

        _restX = wa.Right - w - EdgeMargin;
        _restY = wa.Bottom - h - EdgeMargin;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _animTimer.Stop();
            _animTimer.Dispose();
        }
        base.Dispose(disposing);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            const int WS_EX_TOOLWINDOW = 0x00000080;
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOOLWINDOW;
            return cp;
        }
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool IsChild(IntPtr hWndParent, IntPtr hWnd);
}
