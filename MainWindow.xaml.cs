using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GlassBatteryBar.Services;
using Forms = System.Windows.Forms;
using MediaColor = System.Windows.Media.Color;
using MediaPoint = System.Windows.Point;
using MediaSolidColorBrush = System.Windows.Media.SolidColorBrush;
using MediaLinearGradientBrush = System.Windows.Media.LinearGradientBrush;

namespace GlassBatteryBar;

public partial class MainWindow : Window
{
    private enum PreviewMode
    {
        Live,
        Charging,
        FullGreen,
        LowRed
    }

    private const double BatteryFillMaxWidth = 25.4;
    private const double MiniBatteryFillMaxWidth = 17.4;
    private const double SnapThreshold = 14.0;
    private const double EdgeDockSnapThreshold = 18.0;
    private const int FullPillWidth = LiquidGlassBackdrop.DefaultPillWidth; // 268
    private const int CompactPillWidth = 68;
    private const double ShadowMarginX = 14.0;
    private const double EdgeTabVisibleWidth = 58.0;

    private static readonly (byte Mode, string Label)[] KeyboardLedModes =
    [
        (0, "关闭灯光"),
        (1, "常亮"),
        (2, "呼吸"),
        (3, "霓虹循环"),
        (4, "彩虹波浪"),
        (5, "按键涟漪"),
        (6, "繁星闪烁"),
        (7, "流光溢彩"),
        (8, "单点亮"),
        (10, "正弦波"),
        (17, "漫天飘雪"),
        (18, "极光流星")
    ];

    private static readonly (string Label, byte Flags, byte R, byte G, byte B, bool IsRainbow)[] KeyboardColors =
    [
        ("炫彩混光", 0x07, 0xFF, 0xFF, 0xFF, true),
        ("冰晶白",   0x08, 0xF5, 0xF8, 0xFA, false),
        ("液态蓝",   0x08, 0x1E, 0x90, 0xFF, false),
        ("翡翠绿",   0x08, 0x18, 0xE0, 0x7A, false),
        ("烈焰红",   0x08, 0xF0, 0x14, 0x24, false),
        ("赛博紫",   0x08, 0xA8, 0x38, 0xFF, false),
        ("琥珀金",   0x08, 0xFF, 0xB4, 0x18, false)
    ];

    private static readonly MediaColor[] DpiStageDotColors =
    [
        MediaColor.FromRgb(0xFF, 0x4D, 0x5E), // 400 Red
        MediaColor.FromRgb(0x22, 0xE5, 0x84), // 800 Green
        MediaColor.FromRgb(0x3B, 0x82, 0xF6), // 1200 Blue
        MediaColor.FromRgb(0xF5, 0xB8, 0x1C), // 1600 Gold
        MediaColor.FromRgb(0x06, 0xB6, 0xD4), // 2400 Cyan
        MediaColor.FromRgb(0xA8, 0x55, 0xF7)  // 3200 Purple
    ];

    private readonly HidBatteryReader _reader = new();
    private LiquidGlassBackdrop _glassBackdrop = new(FullPillWidth, LiquidGlassBackdrop.DefaultPillHeight, 21.3f, rimThickness: 17.5f, maxRefractPx: 25f, captureMargin: 32);
    private LiquidGlassBackdrop _compactBackdrop = new(CompactPillWidth, LiquidGlassBackdrop.DefaultPillHeight, 21.3f, rimThickness: 16.5f, maxRefractPx: 22f, captureMargin: 30);
    private float _backdropPixelScale = 1f;
    private readonly DispatcherTimer _pollTimer;
    private readonly DispatcherTimer _backdropTimer;
    private readonly Stopwatch _dragRefreshWatch = Stopwatch.StartNew();
    private readonly AppSettings _settings;

    private Forms.NotifyIcon? _trayIcon;
    private LiquidGlassMenuWindow? _activeGlassMenu;

    private DeviceBatteryInfo? _latestKeyboard;
    private DeviceBatteryInfo? _latestMouse;
    private MouseDpiInfo? _cachedMouseDpi;
    private KeyboardLedInfo? _cachedKeyboardLed;
    private PreviewMode _previewMode = PreviewMode.Live;
    private bool _isLightAppearance = true;
    private bool _isPolling;
    private bool _cursorSpecularVisible;
    private bool _isDragging;
    private bool _isEdgeCollapsed;
    private bool _isSlideAnimating;
    private bool _renderSyncHooked;
    private System.Drawing.Point _collapseStartMousePx;
    private DateTime? _mouseOutsideSince;

    private bool _kbdChargingAnimRunning;
    private bool _mouseChargingAnimRunning;
    private bool _kbdLowPulseRunning;
    private bool _mouseLowPulseRunning;

    public MainWindow()
    {
        InitializeComponent();

        _settings = SettingsService.Load();
        if (_settings.LastBatterySavedAtUtc.HasValue)
        {
            var cacheAge = DateTime.UtcNow - _settings.LastBatterySavedAtUtc.Value;
            if (cacheAge >= TimeSpan.Zero && cacheAge <= TimeSpan.FromHours(2))
            {
                _reader.SeedCachedPercentages(
                    _settings.LastKeyboardPct,
                    _settings.LastMousePct,
                    seedMouseStabilizer: cacheAge <= TimeSpan.FromMinutes(30));
            }
        }
        Topmost = _settings.AlwaysOnTop;
        BackdropImage.Source = _glassBackdrop.Surface;

        // 0xF7 is a 1ms local dongle SRAM read on cached HID paths (no RF packet sent),
        // so 500ms polling catches the magnetic dock voltage step within ~1-2s at ~0% CPU & 0% mouse battery cost
        _pollTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _pollTimer.Tick += async (_, _) => await RefreshBatteryAsync();

        _backdropTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(125)
        };
        _backdropTimer.Tick += (_, _) =>
        {
            UpdateLiveBackdrop();
            CheckEdgeAutoCollapseTick();
            if (_previewMode == PreviewMode.Live && _latestMouse?.IsCharging == true && _reader.TryExitInferredMouseChargingOnPickup())
            {
                _latestMouse = _latestMouse with { IsCharging = false };
                RenderCurrentState();
            }
        };

        LocationChanged += (_, _) =>
        {
            if (IsLoaded && _dragRefreshWatch.ElapsedMilliseconds >= 16)
            {
                _dragRefreshWatch.Restart();
                UpdateLiveBackdrop();
            }
        };

        Loaded += MainWindow_Loaded;
        DpiChanged += (_, _) => EnsureDpiScaledBackdrops();
        Closing += MainWindow_Closing;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        NativeMethods.HideFromAltTab(hwnd);
        BehindWindowCapturer.RegisterWindow(hwnd);
    }

    public async void BringToFrontAndFlash()
    {
        Show();
        WindowState = WindowState.Normal;
        Topmost = true;
        if (_settings.DockSide != EdgeDockSide.None && _isEdgeCollapsed)
        {
            ExpandDockedBar(animated: true);
        }
        Activate();
        UpdateLiveBackdrop();

        CursorSpecularBrush.Center = new MediaPoint(0.5, 0.5);
        CursorSpecularBrush.GradientOrigin = new MediaPoint(0.5, 0.5);
        _cursorSpecularVisible = false;
        var flash = new DoubleAnimationUsingKeyFrames();
        flash.KeyFrames.Add(new LinearDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(150))));
        flash.KeyFrames.Add(new LinearDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(650))));
        CursorSpecularLayer.BeginAnimation(OpacityProperty, flash);

        await RefreshBatteryAsync();
    }

    private void EnsureDpiScaledBackdrops()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        float ps = (float)Math.Max(1.0, dpi.DpiScaleX);
        if (MathF.Abs(ps - _backdropPixelScale) < 0.02f)
            return;

        _backdropPixelScale = ps;
        var oldFull = _glassBackdrop;
        var oldCompact = _compactBackdrop;

        _glassBackdrop = new LiquidGlassBackdrop(
            width: (int)Math.Round(FullPillWidth * ps),
            height: (int)Math.Round(LiquidGlassBackdrop.DefaultPillHeight * ps),
            cornerRadius: 21.3f * ps,
            rimThickness: 17.5f * ps,
            maxRefractPx: 25.0f * ps,
            captureMargin: (int)Math.Ceiling(34 * ps),
            menuOptics: false,
            pixelScale: ps,
            initialLightTheme: _isLightAppearance);

        _compactBackdrop = new LiquidGlassBackdrop(
            width: (int)Math.Round(CompactPillWidth * ps),
            height: (int)Math.Round(LiquidGlassBackdrop.DefaultPillHeight * ps),
            cornerRadius: 21.3f * ps,
            rimThickness: 16.5f * ps,
            maxRefractPx: 22.0f * ps,
            captureMargin: (int)Math.Ceiling(30 * ps),
            menuOptics: false,
            pixelScale: ps,
            initialLightTheme: _isLightAppearance);

        BackdropImage.Source = IsUsingCompactGeometry ? _compactBackdrop.Surface : _glassBackdrop.Surface;
        oldFull.Dispose();
        oldCompact.Dispose();
        UpdateLiveBackdrop();
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        EnsureDpiScaledBackdrops();
        RestoreOrSnapDefaultPosition();
        InitTrayIcon();
        SetThemeMode(_settings.ThemeMode, save: false);

        await RefreshBatteryAsync();

        UpdateLiveBackdrop();
        _reader.HardwareEventReceived += () => Dispatcher.BeginInvoke(async () => await RefreshBatteryAsync());
        _reader.StartEventListener();
        _pollTimer.Start();
        _backdropTimer.Start();

        // Pre-warm DPI & LED cache once in background (serialized cleanly via _hidLock)
        _ = Task.Run(() =>
        {
            var dpi = _reader.GetMouseDpiInfo();
            var led = _reader.GetKeyboardLedInfo();
            Dispatcher.BeginInvoke(() =>
            {
                _cachedMouseDpi = dpi;
                if (led != null)
                {
                    _cachedKeyboardLed = led;
                    RememberLitKeyboardLed(led, saveToDisk: false);
                }
                RenderCurrentState();
            });
        });
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        StopSlideRenderSync();
        SavePosition();
        _pollTimer.Stop();
        _backdropTimer.Stop();
        _activeGlassMenu?.SafeClose();
        _reader.Dispose();
        _glassBackdrop.Dispose();
        _compactBackdrop.Dispose();
        BehindWindowCapturer.Shutdown();

        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            var oldIcon = _trayIcon.Icon;
            _trayIcon.Icon = null;
            oldIcon?.Dispose();
            _trayIcon.Dispose();
        }
    }

    private void UpdateLiveBackdrop()
    {
        if (!IsVisible || WindowState == WindowState.Minimized || !IsLoaded)
            return;

        try
        {
            var topLeftPx = RootGrid.PointToScreen(new MediaPoint(0, 0));
            var botRightPx = RootGrid.PointToScreen(new MediaPoint(RootGrid.ActualWidth, RootGrid.ActualHeight));

            int pxLeft = (int)Math.Round(topLeftPx.X);
            int pxTop = (int)Math.Round(topLeftPx.Y);
            int pxW = Math.Max(1, (int)Math.Round(botRightPx.X - topLeftPx.X));
            int pxH = Math.Max(1, (int)Math.Round(botRightPx.Y - topLeftPx.Y));

            var activeBackdrop = IsUsingCompactGeometry ? _compactBackdrop : _glassBackdrop;
            bool captured = activeBackdrop.UpdateFromScreen(pxLeft, pxTop, pxW, pxH, _settings.ThemeMode);
            if (!captured && !activeBackdrop.HasLiveDesktopCapture)
            {
                activeBackdrop.RenderSyntheticFallback(_isLightAppearance);
            }

            if (!_isSlideAnimating)
            {
                UpdateAdaptiveAppearanceFromLuminance(activeBackdrop.LastAverageLuminance);
            }
        }
        catch { }
    }

    private void UpdateAdaptiveAppearanceFromLuminance(double avgLuminance)
    {
        bool targetLight = _settings.ThemeMode switch
        {
            GlassThemeMode.Light => true,
            GlassThemeMode.Dark => false,
            _ => _isLightAppearance
                ? avgLuminance >= 0.44
                : avgLuminance >= 0.54
        };

        if (targetLight != _isLightAppearance)
        {
            _isLightAppearance = targetLight;
            ApplyForegroundAppearance();
            RenderCurrentState();
        }
    }

    private void SetThemeMode(GlassThemeMode mode, bool save = true)
    {
        _settings.ThemeMode = mode;
        if (save) SettingsService.Save(_settings);

        _isLightAppearance = mode switch
        {
            GlassThemeMode.Light => true,
            GlassThemeMode.Dark => false,
            _ => _glassBackdrop.LastAverageLuminance >= 0.48
        };

        ApplyForegroundAppearance();
        if (IsLoaded)
        {
            UpdateLiveBackdrop();
        }
        RenderCurrentState();
    }

    private void ApplyForegroundAppearance()
    {
        bool light = _isLightAppearance;

        if (light)
        {
            SpecularRimBorder.BorderBrush = new MediaLinearGradientBrush
            {
                StartPoint = new MediaPoint(0.0, 0.0),
                EndPoint = new MediaPoint(1.0, 1.0),
                GradientStops =
                {
                    new GradientStop(MediaColor.FromArgb(0xC0, 0xFF, 0xFF, 0xFF), 0.0),
                    new GradientStop(MediaColor.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.30),
                    new GradientStop(MediaColor.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.70),
                    new GradientStop(MediaColor.FromArgb(0x80, 0xFF, 0xFF, 0xFF), 1.0)
                }
            };
            PillDropShadow.Color = MediaColor.FromRgb(0x0B, 0x12, 0x22);
            PillDropShadow.Opacity = 0.26;
            MiniGrabberLeft.Background = new MediaSolidColorBrush(MediaColor.FromArgb(0x52, 0x1E, 0x29, 0x3B));
            MiniGrabberRight.Background = new MediaSolidColorBrush(MediaColor.FromArgb(0x52, 0x1E, 0x29, 0x3B));
            KbdBatteryShell.Background = new MediaSolidColorBrush(MediaColor.FromArgb(0x16, 0x0F, 0x17, 0x2A));
            MouseBatteryShell.Background = new MediaSolidColorBrush(MediaColor.FromArgb(0x16, 0x0F, 0x17, 0x2A));
            CenterDivider.Fill = new MediaLinearGradientBrush
            {
                StartPoint = new MediaPoint(0, 0),
                EndPoint = new MediaPoint(0, 1),
                GradientStops =
                {
                    new GradientStop(MediaColor.FromArgb(0x00, 0x0F, 0x17, 0x2A), 0.0),
                    new GradientStop(MediaColor.FromArgb(0x38, 0x0F, 0x17, 0x2A), 0.5),
                    new GradientStop(MediaColor.FromArgb(0x00, 0x0F, 0x17, 0x2A), 1.0)
                }
            };
            ContentGrid.Effect = new DropShadowEffect
            {
                BlurRadius = 3.5,
                ShadowDepth = 0,
                Color = Colors.White,
                Opacity = 0.65
            };
        }
        else
        {
            SpecularRimBorder.BorderBrush = new MediaLinearGradientBrush
            {
                StartPoint = new MediaPoint(0.0, 0.0),
                EndPoint = new MediaPoint(1.0, 1.0),
                GradientStops =
                {
                    new GradientStop(MediaColor.FromArgb(0x88, 0xFF, 0xFF, 0xFF), 0.0),
                    new GradientStop(MediaColor.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.30),
                    new GradientStop(MediaColor.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.70),
                    new GradientStop(MediaColor.FromArgb(0x52, 0xFF, 0xFF, 0xFF), 1.0)
                }
            };
            PillDropShadow.Color = Colors.Black;
            PillDropShadow.Opacity = 0.48;
            MiniGrabberLeft.Background = new MediaSolidColorBrush(MediaColor.FromArgb(0x72, 0xFF, 0xFF, 0xFF));
            MiniGrabberRight.Background = new MediaSolidColorBrush(MediaColor.FromArgb(0x72, 0xFF, 0xFF, 0xFF));
            KbdBatteryShell.Background = new MediaSolidColorBrush(MediaColor.FromArgb(0x28, 0x00, 0x00, 0x00));
            MouseBatteryShell.Background = new MediaSolidColorBrush(MediaColor.FromArgb(0x28, 0x00, 0x00, 0x00));
            CenterDivider.Fill = new MediaLinearGradientBrush
            {
                StartPoint = new MediaPoint(0, 0),
                EndPoint = new MediaPoint(0, 1),
                GradientStops =
                {
                    new GradientStop(MediaColor.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.0),
                    new GradientStop(MediaColor.FromArgb(0x58, 0xFF, 0xFF, 0xFF), 0.5),
                    new GradientStop(MediaColor.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1.0)
                }
            };
            ContentGrid.Effect = new DropShadowEffect
            {
                BlurRadius = 4,
                ShadowDepth = 0.8,
                Direction = 270,
                Color = Colors.Black,
                Opacity = 0.45
            };
        }
    }

    private bool IsUsingCompactGeometry =>
        _settings.DockSide == EdgeDockSide.None && _settings.CompactFloatingMode;

    private void ApplyPillGeometry(bool compactFloating)
    {
        int pillW = compactFloating ? CompactPillWidth : FullPillWidth;
        Width = pillW + ShadowMarginX * 2;
        RootGrid.Width = pillW;
        ShadowHost.Width = pillW - 5;
        InnerClipGeometry.Rect = new Rect(0, 0, pillW - 1.8, 42.2);
        BackdropImage.Source = compactFloating ? _compactBackdrop.Surface : _glassBackdrop.Surface;

        if (compactFloating)
        {
            ContentGrid.BeginAnimation(OpacityProperty, null);
            ContentGrid.Opacity = 0;
            ContentGrid.IsHitTestVisible = false;
            ContentGrid.Visibility = Visibility.Collapsed;

            MiniSummaryHost.BeginAnimation(OpacityProperty, null);
            MiniSummaryHost.Width = pillW - 2;
            MiniSummaryHost.HorizontalAlignment = System.Windows.HorizontalAlignment.Center;
            MiniStack.Margin = new Thickness(0);
            MiniGrabberLeft.Visibility = Visibility.Collapsed;
            MiniGrabberRight.Visibility = Visibility.Collapsed;
            MiniSummaryHost.IsHitTestVisible = true;
            MiniSummaryHost.Visibility = Visibility.Visible;
            MiniSummaryHost.Opacity = 1;
        }
        else if (_settings.DockSide == EdgeDockSide.None)
        {
            MiniSummaryHost.BeginAnimation(OpacityProperty, null);
            MiniSummaryHost.Opacity = 0;
            MiniSummaryHost.IsHitTestVisible = false;
            MiniSummaryHost.Visibility = Visibility.Collapsed;

            ContentGrid.BeginAnimation(OpacityProperty, null);
            ContentGrid.IsHitTestVisible = true;
            ContentGrid.Visibility = Visibility.Visible;
            ContentGrid.Opacity = 1;
        }
    }

    private Rect GetCurrentMonitorWorkAreaDip()
    {
        double sx = 1.0, sy = 1.0;
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget != null)
        {
            var toDev = source.CompositionTarget.TransformToDevice;
            sx = toDev.M11 > 0 ? toDev.M11 : 1.0;
            sy = toDev.M22 > 0 ? toDev.M22 : 1.0;
        }
        else
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            sx = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
            sy = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
        }

        double centerDipX = (double.IsNaN(Left) ? 200 : Left) + Width * 0.5;
        double centerDipY = (double.IsNaN(Top) ? 200 : Top) + Height * 0.5;
        var screen = Forms.Screen.FromPoint(new System.Drawing.Point(
            (int)Math.Round(centerDipX * sx),
            (int)Math.Round(centerDipY * sy)));
        var w = screen.WorkingArea;
        return new Rect(w.Left / sx, w.Top / sy, w.Width / sx, w.Height / sy);
    }

    // Fixed docked HWND X (100% inside monitor workArea -> zero Win32 SetWindowPos tearing during slide!)
    private double GetDockedWindowLeft(EdgeDockSide side, Rect workDip) =>
        side == EdgeDockSide.Left
            ? workDip.Left
            : workDip.Right - (FullPillWidth + ShadowMarginX * 2);

    private static double GetExpandedSlideX(EdgeDockSide side) =>
        side == EdgeDockSide.Left
            ? -(ShadowMarginX - 4)
            : +(ShadowMarginX - 4);

    private static double GetCollapsedSlideX(EdgeDockSide side) =>
        side == EdgeDockSide.Left
            ? -(ShadowMarginX + FullPillWidth - EdgeTabVisibleWidth)
            : +(ShadowMarginX + FullPillWidth - EdgeTabVisibleWidth);

    private void ConfigureMiniDockAlignment(EdgeDockSide side)
    {
        MiniSummaryHost.Width = EdgeTabVisibleWidth;
        if (side == EdgeDockSide.Right)
        {
            // Left cap of the pill protrudes from the right screen edge
            MiniSummaryHost.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
            MiniStack.Margin = new Thickness(9, 0, 2, 0);
            MiniGrabberLeft.Visibility = Visibility.Visible;
            MiniGrabberRight.Visibility = Visibility.Collapsed;
        }
        else if (side == EdgeDockSide.Left)
        {
            // Right cap of the pill protrudes from the left screen edge
            MiniSummaryHost.HorizontalAlignment = System.Windows.HorizontalAlignment.Right;
            MiniStack.Margin = new Thickness(2, 0, 9, 0);
            MiniGrabberLeft.Visibility = Visibility.Collapsed;
            MiniGrabberRight.Visibility = Visibility.Visible;
        }
    }

    private void OnSlideFrameRendering(object? sender, EventArgs e)
    {
        if (_dragRefreshWatch.ElapsedMilliseconds >= 14)
        {
            _dragRefreshWatch.Restart();
            UpdateLiveBackdrop();
        }
    }

    private void StartSlideRenderSync()
    {
        _isSlideAnimating = true;
        if (!_renderSyncHooked)
        {
            CompositionTarget.Rendering += OnSlideFrameRendering;
            _renderSyncHooked = true;
        }
    }

    private void StopSlideRenderSync()
    {
        _isSlideAnimating = false;
        if (_renderSyncHooked)
        {
            CompositionTarget.Rendering -= OnSlideFrameRendering;
            _renderSyncHooked = false;
        }
    }

    private void SetDockSlideImmediate(double slideX)
    {
        StopSlideRenderSync();
        DockSlideTransform.BeginAnimation(TranslateTransform.XProperty, null);
        DockSlideTransform.X = slideX;
    }

    private void AnimateDockSlide(double targetSlideX, int durationMs)
    {
        double curX = DockSlideTransform.X;
        if (Math.Abs(curX - targetSlideX) < 0.5 || durationMs <= 0)
        {
            SetDockSlideImmediate(targetSlideX);
            UpdateLiveBackdrop();
            return;
        }

        StartSlideRenderSync();
        var anim = new DoubleAnimation(targetSlideX, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        anim.Completed += (_, _) =>
        {
            StopSlideRenderSync();
            UpdateLiveBackdrop();
        };
        DockSlideTransform.BeginAnimation(TranslateTransform.XProperty, anim);
    }

    private void CollapseDockedBar(bool animated)
    {
        if (_settings.DockSide == EdgeDockSide.None) return;

        ApplyPillGeometry(compactFloating: false);
        ConfigureMiniDockAlignment(_settings.DockSide);
        _isEdgeCollapsed = true;
        _collapseStartMousePx = Forms.Control.MousePosition;
        _mouseOutsideSince = null;

        var work = GetCurrentMonitorWorkAreaDip();
        Top = Math.Clamp(Top, work.Top + 4, Math.Max(work.Top + 4, work.Bottom - Height - 4));
        Left = GetDockedWindowLeft(_settings.DockSide, work);
        double targetSlideX = GetCollapsedSlideX(_settings.DockSide);

        ContentGrid.IsHitTestVisible = false;
        MiniSummaryHost.IsHitTestVisible = true;

        if (animated && IsLoaded)
        {
            AnimateDockSlide(targetSlideX, 220);
            var fadeOut = new DoubleAnimation(0, TimeSpan.FromMilliseconds(85));
            fadeOut.Completed += (_, _) =>
            {
                if (_isEdgeCollapsed) ContentGrid.Visibility = Visibility.Collapsed;
            };
            ContentGrid.BeginAnimation(OpacityProperty, fadeOut);

            MiniSummaryHost.Visibility = Visibility.Visible;
            MiniSummaryHost.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(150)));
        }
        else
        {
            SetDockSlideImmediate(targetSlideX);
            ContentGrid.BeginAnimation(OpacityProperty, null);
            ContentGrid.Opacity = 0;
            ContentGrid.Visibility = Visibility.Collapsed;

            MiniSummaryHost.BeginAnimation(OpacityProperty, null);
            MiniSummaryHost.Visibility = Visibility.Visible;
            MiniSummaryHost.Opacity = 1;
            if (IsLoaded) UpdateLayout();
            UpdateLiveBackdrop();
        }
    }

    private void ExpandDockedBar(bool animated)
    {
        if (_settings.DockSide == EdgeDockSide.None) return;

        ApplyPillGeometry(compactFloating: false);
        _isEdgeCollapsed = false;
        _mouseOutsideSince = null;

        var work = GetCurrentMonitorWorkAreaDip();
        Top = Math.Clamp(Top, work.Top + 4, Math.Max(work.Top + 4, work.Bottom - Height - 4));
        Left = GetDockedWindowLeft(_settings.DockSide, work);
        double targetSlideX = GetExpandedSlideX(_settings.DockSide);

        MiniSummaryHost.IsHitTestVisible = false;
        ContentGrid.IsHitTestVisible = true;
        ContentGrid.Visibility = Visibility.Visible;

        if (animated && IsLoaded)
        {
            AnimateDockSlide(targetSlideX, 200);
            ContentGrid.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(150)));

            var fadeMini = new DoubleAnimation(0, TimeSpan.FromMilliseconds(75));
            fadeMini.Completed += (_, _) =>
            {
                if (!_isEdgeCollapsed && _settings.DockSide != EdgeDockSide.None)
                    MiniSummaryHost.Visibility = Visibility.Collapsed;
            };
            MiniSummaryHost.BeginAnimation(OpacityProperty, fadeMini);
        }
        else
        {
            SetDockSlideImmediate(targetSlideX);
            MiniSummaryHost.BeginAnimation(OpacityProperty, null);
            MiniSummaryHost.Opacity = 0;
            MiniSummaryHost.Visibility = Visibility.Collapsed;

            ContentGrid.BeginAnimation(OpacityProperty, null);
            ContentGrid.Opacity = 1;
            if (IsLoaded) UpdateLayout();
            UpdateLiveBackdrop();
        }
    }

    private bool IsCursorNearWindow(double padDip = 10)
    {
        var cursorDip = GetCursorDipPosition();
        double slideX = _settings.DockSide != EdgeDockSide.None ? DockSlideTransform.X : 0;
        double pillLeft = Left + ShadowMarginX + slideX;
        double pillRight = pillLeft + RootGrid.Width;
        double pillTop = Top + 10;
        double pillBottom = pillTop + RootGrid.Height;
        return cursorDip.X >= pillLeft - padDip
            && cursorDip.X <= pillRight + padDip
            && cursorDip.Y >= pillTop - padDip
            && cursorDip.Y <= pillBottom + padDip;
    }

    private void CheckEdgeAutoCollapseTick()
    {
        if (_settings.DockSide == EdgeDockSide.None || _isEdgeCollapsed)
            return;

        if (_isDragging || _isSlideAnimating || (_activeGlassMenu != null && _activeGlassMenu.IsLoaded) || IsCursorNearWindow(10))
        {
            _mouseOutsideSince = null;
            return;
        }

        _mouseOutsideSince ??= DateTime.UtcNow;
        if ((DateTime.UtcNow - _mouseOutsideSince.Value) >= TimeSpan.FromMilliseconds(320))
        {
            CollapseDockedBar(animated: true);
        }
    }

    private void DockToScreenEdge(EdgeDockSide side, bool collapseImmediately)
    {
        double curPillLeft = Left + ShadowMarginX + DockSlideTransform.X;
        _settings.DockSide = side;
        _settings.CompactFloatingMode = false;
        ApplyPillGeometry(compactFloating: false);
        var work = GetCurrentMonitorWorkAreaDip();
        Top = Math.Clamp(Top, work.Top + 4, Math.Max(work.Top + 4, work.Bottom - Height - 4));
        double dockedWinLeft = GetDockedWindowLeft(side, work);
        double startSlideX = Math.Clamp(curPillLeft - (dockedWinLeft + ShadowMarginX), -FullPillWidth, FullPillWidth);
        Left = dockedWinLeft;
        SetDockSlideImmediate(startSlideX);
        SavePosition();

        if (collapseImmediately)
            CollapseDockedBar(animated: true);
        else
            ExpandDockedBar(animated: true);
    }

    private void ToggleFloatingCompactMode()
    {
        double prevPillCenter = Left + ShadowMarginX + DockSlideTransform.X + RootGrid.Width * 0.5;
        SetDockSlideImmediate(0);
        var work = GetCurrentMonitorWorkAreaDip();

        if (_settings.DockSide != EdgeDockSide.None)
        {
            // Undock slightly inward and switch into compact floating mode
            var prevSide = _settings.DockSide;
            _settings.DockSide = EdgeDockSide.None;
            _isEdgeCollapsed = false;
            _settings.CompactFloatingMode = true;
            ApplyPillGeometry(compactFloating: true);
            Left = prevSide == EdgeDockSide.Left
                ? work.Left + 18
                : work.Right - Width - 18;
        }
        else
        {
            _settings.CompactFloatingMode = !_settings.CompactFloatingMode;
            ApplyPillGeometry(_settings.CompactFloatingMode);
            Left = Math.Clamp(prevPillCenter - Width * 0.5, work.Left + 4, Math.Max(work.Left + 4, work.Right - Width - 4));
        }

        UpdateLayout();
        UpdateLiveBackdrop();
        SavePosition();
    }

    private void RestoreOrSnapDefaultPosition()
    {
        if (_settings.WindowLeft.HasValue && _settings.WindowTop.HasValue)
        {
            SetDockSlideImmediate(0);
            if (_settings.DockSide == EdgeDockSide.None)
            {
                ApplyPillGeometry(_settings.CompactFloatingMode);
            }

            double x = _settings.WindowLeft.Value;
            double y = _settings.WindowTop.Value;

            double vLeft = SystemParameters.VirtualScreenLeft;
            double vTop = SystemParameters.VirtualScreenTop;
            double vRight = vLeft + SystemParameters.VirtualScreenWidth - Width;
            double vBottom = vTop + SystemParameters.VirtualScreenHeight - Height;

            Left = Math.Clamp(x, vLeft, Math.Max(vLeft, vRight));
            Top = Math.Clamp(y, vTop, Math.Max(vTop, vBottom));

            if (_settings.DockSide != EdgeDockSide.None)
            {
                CollapseDockedBar(animated: false);
            }
        }
        else
        {
            ResetPositionToCorner();
        }
    }

    private void ResetPositionToCorner()
    {
        SetDockSlideImmediate(0);
        _settings.DockSide = EdgeDockSide.None;
        _settings.CompactFloatingMode = false;
        _isEdgeCollapsed = false;
        ApplyPillGeometry(compactFloating: false);

        var workArea = SystemParameters.WorkArea;
        Left = workArea.Right - Width - 20;
        Top = workArea.Bottom - Height - 8;
        SavePosition();
    }

    private void SavePosition()
    {
        if (_settings.DockSide != EdgeDockSide.None)
        {
            var work = GetCurrentMonitorWorkAreaDip();
            _settings.WindowLeft = GetDockedWindowLeft(_settings.DockSide, work);
        }
        else
        {
            _settings.WindowLeft = Left;
        }
        _settings.WindowTop = Top;
        SettingsService.Save(_settings);
    }

    private async Task RefreshBatteryAsync()
    {
        if (_isPolling) return;
        _isPolling = true;
        try
        {
            var (kbd, mouse) = await Task.Run(() => _reader.PollDevices());
            bool stateChanged = _latestKeyboard == null || _latestMouse == null
                || _latestKeyboard.Percentage != kbd.Percentage
                || _latestKeyboard.IsCharging != kbd.IsCharging
                || _latestKeyboard.IsOnline != kbd.IsOnline
                || _latestMouse.Percentage != mouse.Percentage
                || _latestMouse.IsCharging != mouse.IsCharging
                || _latestMouse.IsOnline != mouse.IsOnline;

            _latestKeyboard = kbd;
            _latestMouse = mouse;
            if (stateChanged)
            {
                if (kbd.Percentage.HasValue || mouse.Percentage.HasValue)
                {
                    if (kbd.Percentage.HasValue) _settings.LastKeyboardPct = kbd.Percentage;
                    if (mouse.Percentage.HasValue) _settings.LastMousePct = mouse.Percentage;
                    _settings.LastBatterySavedAtUtc = DateTime.UtcNow;
                    SettingsService.Save(_settings);
                }
                RenderCurrentState();
            }
        }
        finally
        {
            _isPolling = false;
        }
    }

    private void RenderCurrentState()
    {
        var kbd = _latestKeyboard;
        var mouse = _latestMouse;

        if (_previewMode == PreviewMode.Charging)
        {
            kbd = new DeviceBatteryInfo(PeripheralKind.Keyboard, kbd?.Name ?? "MonsGeek 2.4G 键盘", 0x3151, 0x5026, 76, true, true, true, DateTime.Now);
            mouse = new DeviceBatteryInfo(PeripheralKind.Mouse, mouse?.Name ?? "AJAZZ 2.4G 鼠标", 0x3151, 0x402D, 64, true, true, true, DateTime.Now, _cachedMouseDpi?.Stages[_cachedMouseDpi.ActiveStage]);
        }
        else if (_previewMode == PreviewMode.FullGreen)
        {
            kbd = new DeviceBatteryInfo(PeripheralKind.Keyboard, kbd?.Name ?? "MonsGeek 2.4G 键盘", 0x3151, 0x5026, 100, true, true, false, DateTime.Now);
            mouse = new DeviceBatteryInfo(PeripheralKind.Mouse, mouse?.Name ?? "AJAZZ 2.4G 鼠标", 0x3151, 0x402D, 100, true, true, false, DateTime.Now, _cachedMouseDpi?.Stages[_cachedMouseDpi.ActiveStage]);
        }
        else if (_previewMode == PreviewMode.LowRed)
        {
            kbd = new DeviceBatteryInfo(PeripheralKind.Keyboard, kbd?.Name ?? "MonsGeek 2.4G 键盘", 0x3151, 0x5026, 15, true, true, false, DateTime.Now);
            mouse = new DeviceBatteryInfo(PeripheralKind.Mouse, mouse?.Name ?? "AJAZZ 2.4G 鼠标", 0x3151, 0x402D, 12, true, true, false, DateTime.Now, _cachedMouseDpi?.Stages[_cachedMouseDpi.ActiveStage]);
        }

        UpdateDeviceVisual(
            kbd, KbdBatteryFill, MiniKbdBatteryFill, KbdBatteryShell, KbdBatteryTip,
            KbdPercentText, KbdAmbientGlow, KbdGlowStop0,
            KbdChargeFlow, KbdChargeFlow2, KbdChargeFlowTx, KbdChargeFlowTx2,
            KbdBoltIcon, KeyboardZone,
            ref _kbdChargingAnimRunning, ref _kbdLowPulseRunning);

        UpdateDeviceVisual(
            mouse, MouseBatteryFill, MiniMouseBatteryFill, MouseBatteryShell, MouseBatteryTip,
            MousePercentText, MouseAmbientGlow, MouseGlowStop0,
            MouseChargeFlow, MouseChargeFlow2, MouseChargeFlowTx, MouseChargeFlowTx2,
            MouseBoltIcon, MouseZone,
            ref _mouseChargingAnimRunning, ref _mouseLowPulseRunning);

        string miniKbd = kbd?.Percentage.HasValue == true ? $"{kbd.Percentage}%" : "--%";
        string miniMouse = mouse?.Percentage.HasValue == true ? $"{mouse.Percentage}%" : "--%";
        if (kbd?.IsCharging == true) miniKbd += " ⚡";
        if (mouse?.IsCharging == true) miniMouse += " ⚡";
        MiniSummaryHost.ToolTip = $"键盘: {miniKbd}  ·  鼠标: {miniMouse}\n（悬停展开 / 双击切换简略模式）";

        UpdateTrayVisuals(kbd, mouse);
    }

    private void UpdateDeviceVisual(
        DeviceBatteryInfo? info,
        Border fillBar,
        Border miniFillBar,
        Border shell,
        Border tip,
        TextBlock percentText,
        Border ambientGlow,
        GradientStop glowStop,
        System.Windows.Shapes.Rectangle chargeFlowRect1,
        System.Windows.Shapes.Rectangle chargeFlowRect2,
        TranslateTransform chargeFlowTx1,
        TranslateTransform chargeFlowTx2,
        UIElement boltIcon,
        FrameworkElement zone,
        ref bool chargingAnimRunning,
        ref bool lowPulseRunning)
    {
        bool light = _isLightAppearance;
        int? pct = info?.Percentage;
        bool isOnline = info?.IsOnline ?? false;
        bool isCharging = info?.IsCharging ?? false;

        double targetWidth = pct.HasValue
            ? Math.Max(3.2, BatteryFillMaxWidth * Math.Clamp(pct.Value, 0, 100) / 100.0)
            : 0;
        double miniTargetWidth = pct.HasValue
            ? Math.Max(2.2, MiniBatteryFillMaxWidth * Math.Clamp(pct.Value, 0, 100) / 100.0)
            : 0;
        AnimateWidth(fillBar, targetWidth);
        miniFillBar.Width = miniTargetWidth;

        MediaColor fillStart, fillEnd, textColor, shellColor, glowColor;
        double glowOpacity;
        bool triggerLowPulse = false;

        if (!pct.HasValue)
        {
            fillStart = MediaColor.FromArgb(0x66, 0x94, 0xA3, 0xB8);
            fillEnd = MediaColor.FromArgb(0x44, 0x64, 0x74, 0x8B);
            textColor = light ? MediaColor.FromArgb(0xAA, 0x47, 0x55, 0x69) : MediaColor.FromArgb(0xAA, 0xCB, 0xD5, 0xE1);
            shellColor = light ? MediaColor.FromArgb(0x66, 0x33, 0x41, 0x55) : MediaColor.FromArgb(0x66, 0xFF, 0xFF, 0xFF);
            glowColor = MediaColor.FromArgb(0x00, 0x00, 0x00, 0x00);
            glowOpacity = 0.0;
        }
        else if (isCharging)
        {
            // Rich lush emerald green base so bright flowing liquid shimmer waves pop vividly!
            fillStart = MediaColor.FromRgb(0x0A, 0xA8, 0x52);
            fillEnd = MediaColor.FromRgb(0x28, 0xE5, 0x7E);
            textColor = light ? MediaColor.FromRgb(0x04, 0x7E, 0x40) : MediaColor.FromRgb(0x52, 0xFA, 0xA2);
            shellColor = light ? MediaColor.FromArgb(0xD8, 0x0A, 0xA8, 0x58) : MediaColor.FromArgb(0xD8, 0x52, 0xFA, 0xA2);
            glowColor = MediaColor.FromArgb(0x40, 0x1E, 0xE6, 0x80);
            glowOpacity = 0.16;
        }
        else if (pct.Value < 20)
        {
            fillStart = MediaColor.FromRgb(0xFF, 0x4D, 0x5E);
            fillEnd = MediaColor.FromRgb(0xE1, 0x1D, 0x48);
            textColor = light ? MediaColor.FromRgb(0xD4, 0x14, 0x34) : MediaColor.FromRgb(0xFF, 0x6E, 0x7E);
            shellColor = light ? MediaColor.FromArgb(0xCC, 0xE1, 0x1D, 0x48) : MediaColor.FromArgb(0xCC, 0xFF, 0x6B, 0x7A);
            glowColor = MediaColor.FromArgb(0x50, 0xFF, 0x38, 0x4C);
            glowOpacity = 0.24;
            triggerLowPulse = true;
        }
        else if (pct.Value >= 95)
        {
            fillStart = MediaColor.FromRgb(0x2E, 0xEC, 0x84);
            fillEnd = MediaColor.FromRgb(0x0D, 0xC4, 0x64);
            textColor = light ? MediaColor.FromRgb(0x04, 0x6E, 0x38) : MediaColor.FromRgb(0x52, 0xFA, 0xA2);
            shellColor = light ? MediaColor.FromArgb(0xB8, 0x0A, 0xA3, 0x58) : MediaColor.FromArgb(0xC0, 0x52, 0xFA, 0xA2);
            glowColor = MediaColor.FromArgb(0x34, 0x1E, 0xDE, 0x7B);
            glowOpacity = 0.08;
        }
        else
        {
            fillStart = light ? MediaColor.FromRgb(0x2F, 0x80, 0xFF) : MediaColor.FromRgb(0xEB, 0xF5, 0xFF);
            fillEnd = light ? MediaColor.FromRgb(0x1D, 0x5E, 0xE6) : MediaColor.FromRgb(0x96, 0xC9, 0xFF);
            textColor = light ? MediaColor.FromRgb(0x0B, 0x12, 0x20) : MediaColor.FromRgb(0xF6, 0xFA, 0xFF);
            shellColor = light ? MediaColor.FromArgb(0x96, 0x1E, 0x29, 0x3B) : MediaColor.FromArgb(0xA8, 0xFF, 0xFF, 0xFF);
            glowColor = light ? MediaColor.FromArgb(0x18, 0x3B, 0x82, 0xF6) : MediaColor.FromArgb(0x1C, 0x93, 0xC5, 0xFD);
            glowOpacity = 0.06;
        }

        fillBar.Background = new MediaLinearGradientBrush(fillStart, fillEnd, new MediaPoint(0, 0), new MediaPoint(1, 0));
        percentText.Foreground = new MediaSolidColorBrush(textColor);
        percentText.Text = pct.HasValue ? $"{pct.Value}%" : "--%";
        shell.BorderBrush = new MediaSolidColorBrush(shellColor);
        tip.Background = new MediaSolidColorBrush(shellColor);
        glowStop.Color = glowColor;

        boltIcon.Visibility = isCharging ? Visibility.Visible : Visibility.Collapsed;
        chargeFlowRect1.Visibility = isCharging ? Visibility.Visible : Visibility.Collapsed;
        chargeFlowRect2.Visibility = isCharging ? Visibility.Visible : Visibility.Collapsed;

        // Directly animate TranslateTransform.XProperty (100% reliable 60fps WPF liquid wave; preserves continuity across polls!)
        if (isCharging)
        {
            if (lowPulseRunning)
            {
                ambientGlow.BeginAnimation(OpacityProperty, null);
                lowPulseRunning = false;
            }
            if (!chargingAnimRunning)
            {
                var wave1 = new DoubleAnimation(-24, 34, TimeSpan.FromMilliseconds(1150))
                {
                    RepeatBehavior = RepeatBehavior.Forever
                };
                var wave2 = new DoubleAnimation(-24, 34, TimeSpan.FromMilliseconds(1150))
                {
                    BeginTime = TimeSpan.FromMilliseconds(575),
                    RepeatBehavior = RepeatBehavior.Forever
                };
                chargeFlowTx1.BeginAnimation(TranslateTransform.XProperty, wave1);
                chargeFlowTx2.BeginAnimation(TranslateTransform.XProperty, wave2);

                var glowPulse = new DoubleAnimation(0.24, 0.56, TimeSpan.FromMilliseconds(1200))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                };
                ambientGlow.BeginAnimation(OpacityProperty, glowPulse);
                chargingAnimRunning = true;
            }
        }
        else
        {
            if (chargingAnimRunning)
            {
                chargeFlowTx1.BeginAnimation(TranslateTransform.XProperty, null);
                chargeFlowTx2.BeginAnimation(TranslateTransform.XProperty, null);
                ambientGlow.BeginAnimation(OpacityProperty, null);
                chargingAnimRunning = false;
            }

            if (triggerLowPulse)
            {
                if (!lowPulseRunning)
                {
                    var pulse = new DoubleAnimation(0.28, 0.92, TimeSpan.FromMilliseconds(1050))
                    {
                        AutoReverse = true,
                        RepeatBehavior = RepeatBehavior.Forever,
                        EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                    };
                    ambientGlow.BeginAnimation(OpacityProperty, pulse);
                    lowPulseRunning = true;
                }
            }
            else
            {
                if (lowPulseRunning)
                {
                    ambientGlow.BeginAnimation(OpacityProperty, null);
                    lowPulseRunning = false;
                }
                ambientGlow.Opacity = glowOpacity;
            }
        }

        zone.Opacity = (info == null || isOnline || isCharging) ? 1.0 : 0.62;

        if (info != null)
        {
            string stateLabel = isCharging
                ? "⚡ 充电中"
                : info.IsOnline ? "在线" : (info.IsConnected ? "休眠中（保留上次电量）" : "未连接");
            string pctLabel = pct.HasValue ? $"{pct.Value}%" : "未知";
            string extraHint = info.Kind == PeripheralKind.Mouse
                ? (_cachedMouseDpi != null
                    ? $"\n当前 DPI: {_cachedMouseDpi.Stages[_cachedMouseDpi.ActiveStage]}（右键切换 DPI）"
                    : "\n右键此区域可切换鼠标 DPI")
                : (_cachedKeyboardLed != null
                    ? (IsKeyboardLedOff(_cachedKeyboardLed)
                        ? "\n当前灯效: 已关闭（右键开启灯效）"
                        : $"\n当前灯效: {GetLedModeName(_cachedKeyboardLed.Mode)} · 亮度 {_cachedKeyboardLed.Brightness * 25}%（右键更改灯效）")
                    : "\n右键此区域可更改键盘灯效");
            string previewNote = _previewMode switch
            {
                PreviewMode.Charging => "\n[当前为充电动态预览模式]",
                PreviewMode.FullGreen => "\n[当前为满电预览模式]",
                PreviewMode.LowRed => "\n[当前为低电(<20%)预览模式]",
                _ => ""
            };
            zone.ToolTip = $"{info.Name}\n电量: {pctLabel} · {stateLabel}{extraHint}\n更新: {info.UpdatedAt:HH:mm:ss}{previewNote}";
        }
    }

    private static string GetLedModeName(byte mode)
    {
        foreach (var (m, label) in KeyboardLedModes)
        {
            if (m == mode) return label;
        }
        return $"模式 {mode}";
    }

    private static void AnimateWidth(Border element, double toWidth)
    {
        var anim = new DoubleAnimation
        {
            To = toWidth,
            Duration = TimeSpan.FromMilliseconds(320),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        element.BeginAnimation(WidthProperty, anim);
    }

    // Seamless frameless hover lift (no grey box cutting into the clear liquid capsule!)
    private static void AnimateZoneHover(ScaleTransform scale, double to, int ms)
    {
        var anim = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    private void KeyboardZone_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e) =>
        AnimateZoneHover(KeyboardHoverScale, 1.05, 150);

    private void KeyboardZone_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e) =>
        AnimateZoneHover(KeyboardHoverScale, 1.0, 190);

    private void MouseZone_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e) =>
        AnimateZoneHover(MouseHoverScale, 1.05, 150);

    private void MouseZone_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e) =>
        AnimateZoneHover(MouseHoverScale, 1.0, 190);

    private MediaPoint GetCursorDipPosition()
    {
        var px = Forms.Control.MousePosition;
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget != null)
        {
            var m = source.CompositionTarget.TransformFromDevice;
            return m.Transform(new MediaPoint(px.X, px.Y));
        }

        // Reliable fallback when floating pill is hidden (Hide()) on high-DPI monitors (e.g. 124%/150%/200%)
        var dpi = VisualTreeHelper.GetDpi(this);
        double sx = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        double sy = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
        return new MediaPoint(px.X / sx, px.Y / sy);
    }

    private void ShowGlassMenu(List<GlassMenuEntry> entries, MediaPoint anchorDip, int width = 224)
    {
        _activeGlassMenu?.SafeClose();
        var menu = new LiquidGlassMenuWindow(entries, anchorDip, _settings.ThemeMode, _isLightAppearance, width);
        _activeGlassMenu = menu;
        menu.Closed += (_, _) =>
        {
            if (_activeGlassMenu == menu) _activeGlassMenu = null;
        };
        menu.Show();
        menu.Activate();
    }

    // Apple Liquid Glass Right-Click Menu: KEYBOARD RGB LIGHTING
    private static bool IsKeyboardLedOff(KeyboardLedInfo led) =>
        led.Mode == 0 || led.Brightness == 0 || ((led.Flags & 0x0F) == 0x08 && led.R < 8 && led.G < 8 && led.B < 8);

    private void RememberLitKeyboardLed(KeyboardLedInfo led, bool saveToDisk)
    {
        if (IsKeyboardLedOff(led)) return;
        _settings.SavedLedMode = led.Mode >= 1 ? led.Mode : (byte)1;
        _settings.SavedLedSpeed = led.Speed;
        _settings.SavedLedBrightness = led.Brightness >= 1 ? led.Brightness : (byte)4;
        _settings.SavedLedFlags = led.Flags;
        _settings.SavedLedR = led.R;
        _settings.SavedLedG = led.G;
        _settings.SavedLedB = led.B;
        if (saveToDisk)
        {
            SettingsService.Save(_settings);
        }
    }

    private async void KeyboardZone_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        var anchor = GetCursorDipPosition();

        var led = await Task.Run(() => _reader.GetKeyboardLedInfo())
                  ?? _cachedKeyboardLed
                  ?? new KeyboardLedInfo(
                      _settings.SavedLedMode, _settings.SavedLedSpeed, _settings.SavedLedBrightness,
                      _settings.SavedLedFlags, _settings.SavedLedR, _settings.SavedLedG, _settings.SavedLedB);
        _cachedKeyboardLed = led;
        RememberLitKeyboardLed(led, saveToDisk: true);

        ShowGlassMenu(BuildKeyboardMenuEntries(led, anchor), anchor, width: 244);
    }

    private List<GlassMenuEntry> BuildKeyboardMenuEntries(KeyboardLedInfo led, MediaPoint anchor)
    {
        bool isOff = IsKeyboardLedOff(led);
        byte restoreMode = (!isOff && led.Mode >= 1) ? led.Mode : (_settings.SavedLedMode >= 1 ? _settings.SavedLedMode : (byte)1);
        byte restoreSpeed = !isOff ? led.Speed : _settings.SavedLedSpeed;
        byte restoreBright = (!isOff && led.Brightness >= 1) ? led.Brightness : (_settings.SavedLedBrightness >= 1 ? _settings.SavedLedBrightness : (byte)4);
        byte restoreFlags = !isOff ? led.Flags : _settings.SavedLedFlags;
        bool validRgb = !(led.R < 8 && led.G < 8 && led.B < 8);
        byte restoreR = (!isOff && validRgb) ? led.R : _settings.SavedLedR;
        byte restoreG = (!isOff && validRgb) ? led.G : _settings.SavedLedG;
        byte restoreB = (!isOff && validRgb) ? led.B : _settings.SavedLedB;

        var tiles = KeyboardLedModes.Select(item =>
        {
            byte capturedMode = item.Mode;
            bool selected = capturedMode == 0 ? isOff : (!isOff && led.Mode == capturedMode);
            return new GlassMenuGridTile(
                item.Label,
                selected,
                () =>
                {
                    if (capturedMode == 0)
                    {
                        _ = ApplyKeyboardLedAsync(0, restoreSpeed, 0, 0x08, 0, 0, 0, null);
                    }
                    else
                    {
                        _ = ApplyKeyboardLedAsync(capturedMode, restoreSpeed, restoreBright, restoreFlags, restoreR, restoreG, restoreB, null);
                    }
                });
        }).ToArray();

        string headerState = isOff ? "已关闭" : GetLedModeName(led.Mode);
        var entries = new List<GlassMenuEntry>
        {
            new GlassMenuHeader($"键盘灯效 · {headerState}"),
            new GlassMenuSegmentRow(
                "亮度",
                [
                    new GlassMenuSegmentOption("关", isOff, () => _ = ApplyKeyboardLedAsync(0, restoreSpeed, 0, 0x08, 0, 0, 0, anchor)),
                    new GlassMenuSegmentOption("25%", !isOff && led.Brightness == 1, () => _ = ApplyKeyboardLedAsync(restoreMode, restoreSpeed, 1, restoreFlags, restoreR, restoreG, restoreB, anchor)),
                    new GlassMenuSegmentOption("50%", !isOff && led.Brightness == 2, () => _ = ApplyKeyboardLedAsync(restoreMode, restoreSpeed, 2, restoreFlags, restoreR, restoreG, restoreB, anchor)),
                    new GlassMenuSegmentOption("75%", !isOff && led.Brightness == 3, () => _ = ApplyKeyboardLedAsync(restoreMode, restoreSpeed, 3, restoreFlags, restoreR, restoreG, restoreB, anchor)),
                    new GlassMenuSegmentOption("100%", !isOff && led.Brightness >= 4, () => _ = ApplyKeyboardLedAsync(restoreMode, restoreSpeed, 4, restoreFlags, restoreR, restoreG, restoreB, anchor))
                ],
                KeepOpen: false),
            new GlassMenuColorRow(
                "配色",
                KeyboardColors.Select(c => new GlassMenuColorSwatch(
                    c.Label,
                    MediaColor.FromRgb(c.R, c.G, c.B),
                    c.IsRainbow,
                    () => _ = ApplyKeyboardLedAsync(
                        restoreMode,
                        restoreSpeed,
                        restoreBright,
                        c.Flags, c.R, c.G, c.B, anchor))).ToArray(),
                KeepOpen: false),
            new GlassMenuSeparator(),
            new GlassMenuTileGrid(tiles, Columns: 2, KeepOpen: false),
            new GlassMenuSeparator(),
            new GlassMenuAction("更多设置与预览...", () => Dispatcher.BeginInvoke(() => ShowGeneralGlassMenu(anchor)))
        };

        return entries;
    }

    private async Task ApplyKeyboardLedAsync(byte mode, byte speed, byte brightness, byte flags, byte r, byte g, byte b, MediaPoint? reopenAnchor)
    {
        bool ok = await Task.Run(() => _reader.SetKeyboardLed(mode, speed, brightness, flags, r, g, b));
        if (ok)
        {
            var next = (mode == 0 || brightness == 0)
                ? new KeyboardLedInfo(0, speed, 0, 0x08, 0, 0, 0)
                : new KeyboardLedInfo(mode, speed, brightness, flags, r, g, b);
            _cachedKeyboardLed = next;
            RememberLitKeyboardLed(next, saveToDisk: true);
            RenderCurrentState();
            if (reopenAnchor.HasValue)
            {
                ShowGlassMenu(BuildKeyboardMenuEntries(_cachedKeyboardLed, reopenAnchor.Value), reopenAnchor.Value, width: 244);
            }
        }
    }

    // Apple Liquid Glass Right-Click Menu: MOUSE DPI SWITCHER
    private async void MouseZone_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        var anchor = GetCursorDipPosition();

        var dpiInfo = await Task.Run(() => _reader.GetMouseDpiInfo()) ?? _cachedMouseDpi;
        _cachedMouseDpi = dpiInfo;

        ShowGlassMenu(BuildMouseDpiMenuEntries(dpiInfo, anchor), anchor, width: 214);
    }

    private List<GlassMenuEntry> BuildMouseDpiMenuEntries(MouseDpiInfo? dpiInfo, MediaPoint anchor)
    {
        int[] stages = dpiInfo?.Stages ?? [400, 800, 1200, 1600, 2400, 3200];
        int active = dpiInfo?.ActiveStage ?? -1;
        string activeLabel = (active >= 0 && active < stages.Length) ? $"{stages[active]} DPI" : "未知";

        var entries = new List<GlassMenuEntry>
        {
            new GlassMenuHeader($"鼠标 DPI · 当前 {activeLabel}"),
            new GlassMenuSeparator()
        };

        for (int i = 0; i < stages.Length; i++)
        {
            int capturedIndex = i;
            int dpiVal = stages[i];
            var dotColor = DpiStageDotColors[i % DpiStageDotColors.Length];
            entries.Add(new GlassMenuAction(
                $"{dpiVal} DPI",
                async () =>
                {
                    bool ok = await Task.Run(() => _reader.SetMouseDpiStage(capturedIndex));
                    if (ok)
                    {
                        _cachedMouseDpi = await Task.Run(() => _reader.GetMouseDpiInfo()) ??
                                          new MouseDpiInfo(capturedIndex, stages, dpiInfo?.RawD4Packet ?? new byte[65]);
                        RenderCurrentState();
                    }
                },
                IsChecked: i == active,
                Badge: i == active ? "当前" : $"档位 {i + 1}",
                DotColor: i == active ? null : dotColor));
        }

        entries.Add(new GlassMenuSeparator());
        entries.Add(new GlassMenuAction("更多设置与预览...", () => Dispatcher.BeginInvoke(() => ShowGeneralGlassMenu(anchor))));
        return entries;
    }

    // Apple Liquid Glass General Settings Menu
    private void ShowGeneralGlassMenu(MediaPoint anchor)
    {
        string kbdStr = _latestKeyboard?.Percentage.HasValue == true ? $"{_latestKeyboard.Percentage}%" : "--%";
        string mouseStr = _latestMouse?.Percentage.HasValue == true ? $"{_latestMouse.Percentage}%" : "--%";

        var entries = new List<GlassMenuEntry>
        {
            new GlassMenuHeader($"键盘 {kbdStr}  ·  鼠标 {mouseStr}"),
            new GlassMenuSegmentRow(
                "液态玻璃外观",
                [
                    new GlassMenuSegmentOption("自动", _settings.ThemeMode == GlassThemeMode.Auto, () => SetThemeMode(GlassThemeMode.Auto)),
                    new GlassMenuSegmentOption("浅色", _settings.ThemeMode == GlassThemeMode.Light, () => SetThemeMode(GlassThemeMode.Light)),
                    new GlassMenuSegmentOption("深色", _settings.ThemeMode == GlassThemeMode.Dark, () => SetThemeMode(GlassThemeMode.Dark))
                ],
                KeepOpen: false),
            new GlassMenuSegmentRow(
                "状态效果预览",
                [
                    new GlassMenuSegmentOption("实时", _previewMode == PreviewMode.Live, () => SetPreviewMode(PreviewMode.Live)),
                    new GlassMenuSegmentOption("⚡充电", _previewMode == PreviewMode.Charging, () => SetPreviewMode(PreviewMode.Charging)),
                    new GlassMenuSegmentOption("满电", _previewMode == PreviewMode.FullGreen, () => SetPreviewMode(PreviewMode.FullGreen)),
                    new GlassMenuSegmentOption("<20%", _previewMode == PreviewMode.LowRed, () => SetPreviewMode(PreviewMode.LowRed))
                ],
                KeepOpen: false),
            new GlassMenuSeparator(),
            new GlassMenuAction("紧凑简略模式（双击切换）", () => ToggleFloatingCompactMode(),
                IsChecked: _settings.CompactFloatingMode && _settings.DockSide == EdgeDockSide.None),
            new GlassMenuAction("贴靠左边缘自动收缩", () =>
            {
                if (_settings.DockSide == EdgeDockSide.Left) ResetPositionToCorner();
                else DockToScreenEdge(EdgeDockSide.Left, collapseImmediately: true);
            }, IsChecked: _settings.DockSide == EdgeDockSide.Left),
            new GlassMenuAction("贴靠右边缘自动收缩", () =>
            {
                if (_settings.DockSide == EdgeDockSide.Right) ResetPositionToCorner();
                else DockToScreenEdge(EdgeDockSide.Right, collapseImmediately: true);
            }, IsChecked: _settings.DockSide == EdgeDockSide.Right),
            new GlassMenuSeparator(),
            new GlassMenuAction("立即刷新电量", () =>
            {
                _reader.ResetStabilizers();
                _ = RefreshBatteryAsync();
            }),
            new GlassMenuAction("窗口置顶显示", () =>
            {
                _settings.AlwaysOnTop = !_settings.AlwaysOnTop;
                Topmost = _settings.AlwaysOnTop;
                SettingsService.Save(_settings);
            }, IsChecked: _settings.AlwaysOnTop),
            new GlassMenuAction(IsVisible ? "隐藏悬浮状态栏" : "显示悬浮状态栏", () =>
            {
                if (IsVisible) Hide();
                else { Show(); Activate(); UpdateLiveBackdrop(); }
            }),
            new GlassMenuAction("重置位置到右下角", () =>
            {
                Show();
                ResetPositionToCorner();
                UpdateLiveBackdrop();
            }),
            new GlassMenuAction("开机自动启动", () =>
            {
                bool next = !SettingsService.IsAutoStartEnabled();
                SettingsService.SetAutoStart(next);
            }, IsChecked: SettingsService.IsAutoStartEnabled()),
            new GlassMenuSeparator(),
            new GlassMenuAction("退出程序", () =>
            {
                Close();
                System.Windows.Application.Current.Shutdown();
            })
        };

        ShowGlassMenu(entries, anchor, width: 236);
    }

    private void InitTrayIcon()
    {
        _trayIcon = new Forms.NotifyIcon
        {
            Text = "键鼠电量状态栏",
            Visible = true
        };
        _trayIcon.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left)
            {
                if (IsVisible) Hide();
                else { Show(); Activate(); UpdateLiveBackdrop(); }
            }
            else if (args.Button == Forms.MouseButtons.Right)
            {
                Dispatcher.Invoke(() => ShowGeneralGlassMenu(GetCursorDipPosition()));
            }
        };
    }

    private void SetPreviewMode(PreviewMode mode)
    {
        _previewMode = mode;
        RenderCurrentState();
    }

    private void UpdateTrayVisuals(DeviceBatteryInfo? kbd, DeviceBatteryInfo? mouse)
    {
        if (_trayIcon == null) return;

        string kbdStr = kbd?.Percentage.HasValue == true ? $"{kbd.Percentage}%" : "--%";
        string mouseStr = mouse?.Percentage.HasValue == true ? $"{mouse.Percentage}%" : "--%";
        if (kbd?.IsCharging == true) kbdStr += "⚡";
        if (mouse?.IsCharging == true) mouseStr += "⚡";

        string tipText = $"键盘: {kbdStr}  鼠标: {mouseStr}";
        _trayIcon.Text = tipText.Length > 63 ? tipText[..63] : tipText;

        var oldIcon = _trayIcon.Icon;
        _trayIcon.Icon = CreateDualBatteryTrayIcon(kbd?.Percentage, kbd?.IsCharging ?? false, mouse?.Percentage, mouse?.IsCharging ?? false);
        oldIcon?.Dispose();
    }

    private static System.Drawing.Icon CreateDualBatteryTrayIcon(int? kbdPct, bool kbdChg, int? mousePct, bool mouseChg)
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(System.Drawing.Color.Transparent);

        DrawMiniVerticalBar(g, 3, 4, 11, 24, kbdPct, kbdChg);
        DrawMiniVerticalBar(g, 18, 4, 11, 24, mousePct, mouseChg);

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var temp = System.Drawing.Icon.FromHandle(hIcon);
            return (System.Drawing.Icon)temp.Clone();
        }
        finally
        {
            NativeMethods.DestroyIcon(hIcon);
        }
    }

    private static void DrawMiniVerticalBar(Graphics g, int x, int y, int w, int h, int? pct, bool charging)
    {
        using var capBrush = new SolidBrush(System.Drawing.Color.FromArgb(210, 235, 244, 255));
        g.FillRectangle(capBrush, x + 3, y - 2, w - 6, 2);

        using var bgBrush = new SolidBrush(System.Drawing.Color.FromArgb(145, 18, 26, 38));
        using var borderPen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(220, 235, 244, 255), 1.6f);
        g.FillRectangle(bgBrush, x, y, w, h);
        g.DrawRectangle(borderPen, x, y, w, h);

        if (!pct.HasValue) return;

        System.Drawing.Color fillColor = charging
            ? System.Drawing.Color.FromArgb(255, 34, 229, 132)
            : pct.Value < 20
                ? System.Drawing.Color.FromArgb(255, 255, 71, 87)
                : pct.Value >= 95
                    ? System.Drawing.Color.FromArgb(255, 34, 229, 132)
                    : System.Drawing.Color.FromArgb(255, 96, 165, 250);

        int innerH = h - 4;
        int fillH = Math.Max(2, (int)Math.Round(innerH * Math.Clamp(pct.Value, 0, 100) / 100.0));
        using var fillBrush = new SolidBrush(fillColor);
        g.FillRectangle(fillBrush, x + 2, y + h - 2 - fillH, w - 4, fillH);
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed) return;
        _activeGlassMenu?.SafeClose();

        if (e.ClickCount == 2)
        {
            e.Handled = true;
            ToggleFloatingCompactMode();
            return;
        }

        SetDockSlideImmediate(DockSlideTransform.X);
        double startLeft = Left;
        double startTop = Top;
        _isDragging = true;
        try
        {
            DragMove();
        }
        catch
        {
            // Ignore if mouse button was already released before modal drag loop began
        }
        finally
        {
            _isDragging = false;
        }

        if (Math.Abs(Left - startLeft) > 1.5 || Math.Abs(Top - startTop) > 1.5)
        {
            UpdateDockStateAfterDrag();
            UpdateLiveBackdrop();
        }
    }

    private void UpdateDockStateAfterDrag()
    {
        var work = GetCurrentMonitorWorkAreaDip();
        if (Math.Abs(Top - work.Top) < SnapThreshold) Top = work.Top + 4;
        else if (Math.Abs((Top + Height) - work.Bottom) < SnapThreshold) Top = work.Bottom - Height - 4;
        Top = Math.Clamp(Top, work.Top + 4, Math.Max(work.Top + 4, work.Bottom - Height - 4));

        double pillLeft = Left + ShadowMarginX + DockSlideTransform.X;
        double pillRight = pillLeft + RootGrid.Width;

        if (pillLeft <= work.Left + EdgeDockSnapThreshold)
        {
            _settings.DockSide = EdgeDockSide.Left;
            _settings.CompactFloatingMode = false;
            ApplyPillGeometry(compactFloating: false);
            double dockedWinLeft = GetDockedWindowLeft(EdgeDockSide.Left, work);
            double curSlideX = Math.Clamp(pillLeft - (dockedWinLeft + ShadowMarginX), -FullPillWidth, FullPillWidth);
            Left = dockedWinLeft;
            SetDockSlideImmediate(curSlideX);
            if (IsCursorNearWindow(10))
                ExpandDockedBar(animated: true);
            else
                CollapseDockedBar(animated: true);
            SavePosition();
        }
        else if (pillRight >= work.Right - EdgeDockSnapThreshold)
        {
            _settings.DockSide = EdgeDockSide.Right;
            _settings.CompactFloatingMode = false;
            ApplyPillGeometry(compactFloating: false);
            double dockedWinLeft = GetDockedWindowLeft(EdgeDockSide.Right, work);
            double curSlideX = Math.Clamp(pillLeft - (dockedWinLeft + ShadowMarginX), -FullPillWidth, FullPillWidth);
            Left = dockedWinLeft;
            SetDockSlideImmediate(curSlideX);
            if (IsCursorNearWindow(10))
                ExpandDockedBar(animated: true);
            else
                CollapseDockedBar(animated: true);
            SavePosition();
        }
        else
        {
            double freeLeft = pillLeft - ShadowMarginX;
            SetDockSlideImmediate(0);
            Left = freeLeft;
            if (_settings.DockSide != EdgeDockSide.None)
            {
                _settings.DockSide = EdgeDockSide.None;
                _isEdgeCollapsed = false;
                ApplyPillGeometry(_settings.CompactFloatingMode);
            }
            SavePosition();
        }
    }

    private void Window_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled) return;
        ShowGeneralGlassMenu(GetCursorDipPosition());
    }

    private bool CanTriggerDockedExpandFromHover()
    {
        if (_settings.DockSide == EdgeDockSide.None || !_isEdgeCollapsed || _isDragging)
            return false;
        if (_isSlideAnimating)
        {
            // Ignore WPF synthetic MouseEnter/MouseMove fired as the collapsing pill slides under a stationary cursor
            var cur = Forms.Control.MousePosition;
            int moved = Math.Abs(cur.X - _collapseStartMousePx.X) + Math.Abs(cur.Y - _collapseStartMousePx.Y);
            if (moved < 5) return false;
        }
        return true;
    }

    private void Window_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _mouseOutsideSince = null;
        if (CanTriggerDockedExpandFromHover())
        {
            ExpandDockedBar(animated: true);
        }
    }

    private void Window_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _mouseOutsideSince = null;
        if (CanTriggerDockedExpandFromHover())
        {
            ExpandDockedBar(animated: true);
        }

        var pt = e.GetPosition(RootGrid);
        double rx = Math.Clamp(pt.X / Math.Max(1, RootGrid.ActualWidth), 0, 1);
        double ry = Math.Clamp(pt.Y / Math.Max(1, RootGrid.ActualHeight), 0, 1);

        CursorSpecularBrush.Center = new MediaPoint(rx, ry);
        CursorSpecularBrush.GradientOrigin = new MediaPoint(rx, ry);

        if (!_cursorSpecularVisible)
        {
            _cursorSpecularVisible = true;
            CursorSpecularLayer.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(160)));
        }
    }

    private void Window_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_cursorSpecularVisible)
        {
            _cursorSpecularVisible = false;
            CursorSpecularLayer.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(240)));
        }

        if (_settings.DockSide != EdgeDockSide.None && !_isEdgeCollapsed && !_isDragging &&
            (_activeGlassMenu == null || !_activeGlassMenu.IsLoaded))
        {
            _mouseOutsideSince ??= DateTime.UtcNow;
        }
    }

    private void Window_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Handled in Window_MouseLeftButtonDown (e.ClickCount == 2) before DragMove() captures mouse
    }
}
