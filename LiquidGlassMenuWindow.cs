using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using GlassBatteryBar.Services;
using MediaColor = System.Windows.Media.Color;
using MediaPoint = System.Windows.Point;
using MediaBrush = System.Windows.Media.Brush;
using MediaBrushes = System.Windows.Media.Brushes;
using MediaSolidColorBrush = System.Windows.Media.SolidColorBrush;
using MediaLinearGradientBrush = System.Windows.Media.LinearGradientBrush;
using MediaImage = System.Windows.Controls.Image;

namespace GlassBatteryBar;

public abstract record GlassMenuEntry;

public sealed record GlassMenuHeader(string Text) : GlassMenuEntry;

public sealed record GlassMenuSeparator : GlassMenuEntry;

public sealed record GlassMenuAction(
    string Label,
    Action OnClick,
    bool IsChecked = false,
    string? Badge = null,
    MediaColor? DotColor = null,
    bool KeepOpen = false
) : GlassMenuEntry;

public sealed record GlassMenuGridTile(string Label, bool IsSelected, Action OnClick);

public sealed record GlassMenuTileGrid(GlassMenuGridTile[] Tiles, int Columns = 2, bool KeepOpen = false) : GlassMenuEntry;

public sealed record GlassMenuSegmentOption(string Label, bool IsSelected, Action OnClick);

public sealed record GlassMenuSegmentRow(string Title, GlassMenuSegmentOption[] Options, bool KeepOpen = true) : GlassMenuEntry;

public sealed record GlassMenuColorSwatch(string Tooltip, MediaColor Color, bool IsRainbow, Action OnClick);

public sealed record GlassMenuColorRow(string Title, GlassMenuColorSwatch[] Swatches, bool KeepOpen = true) : GlassMenuEntry;

/// <summary>
/// Apple macOS Tahoe / iOS 26 style floating Liquid Glass popup context menu.
/// Device-pixel-exact live desktop refraction (30 fps), circular convex bezel lensing,
/// chromatic rim dispersion, cursor-tracking specular light, spring physics and layered shadows.
/// </summary>
public sealed class LiquidGlassMenuWindow : Window
{
    private const double PadX = 28;
    private const double PadTop = 18;
    private const double PadBottom = 40;
    private const double MenuCornerRadius = 22;
    private const string UiFont = "Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI";

    private readonly GlassThemeMode _themeMode;
    private bool _light;
    private readonly int _menuWidth;
    private readonly List<GlassMenuEntry> _entries;
    private readonly MediaPoint _anchorScreenDip;

    private int _cardW;
    private int _cardH;
    private readonly List<GlassSubLens> _subLenses = [];
    private LiquidGlassBackdrop? _backdrop;
    private MediaImage? _backdropImage;
    private Grid? _cardRoot;
    private Grid? _outer;
    private Canvas? _lightCanvas;
    private Ellipse? _cursorLight;
    private ScaleTransform? _popScale;
    private TranslateTransform? _popShift;
    private DispatcherTimer? _liveTimer;
    private IntPtr _hwnd;
    private bool _closing;
    private bool _openedAbove = true;

    private static readonly Duration HoverIn = new(TimeSpan.FromMilliseconds(80));
    private static readonly Duration HoverOut = new(TimeSpan.FromMilliseconds(160));

    public LiquidGlassMenuWindow(
        List<GlassMenuEntry> entries,
        MediaPoint anchorScreenDip,
        GlassThemeMode themeMode,
        bool lightAppearance,
        int menuWidth = 224)
    {
        _entries = entries;
        _anchorScreenDip = anchorScreenDip;
        _themeMode = themeMode;
        _light = themeMode switch
        {
            GlassThemeMode.Light => true,
            GlassThemeMode.Dark => false,
            _ => lightAppearance
        };
        _menuWidth = menuWidth;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = MediaBrushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.Grayscale);

        BuildVisualTree();
        PositionAtAnchor();

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) SafeClose();
        };

        Deactivated += (_, _) => SafeClose();
        Loaded += LiquidGlassMenuWindow_Loaded;
        Closed += (_, _) =>
        {
            _liveTimer?.Stop();
            BehindWindowCapturer.UnregisterMenuWindow(_hwnd);
            BehindWindowCapturer.UnregisterWindow(_hwnd);
            _backdrop?.Dispose();
            _backdrop = null;
        };
    }

    private void PositionAtAnchor()
    {
        var work = SystemParameters.WorkArea;
        double desiredLeft = _anchorScreenDip.X - Width * 0.5;
        double desiredTop = _anchorScreenDip.Y - Height + PadBottom - 8;
        _openedAbove = true;

        if (desiredTop < work.Top + 4)
        {
            desiredTop = _anchorScreenDip.Y - PadTop + 8;
            _openedAbove = false;
        }

        Left = Math.Clamp(desiredLeft, work.Left + 4 - PadX, work.Right - Width + PadX - 4);
        Top = Math.Clamp(desiredTop, work.Top + 4 - PadTop, work.Bottom - Height + PadBottom - 4);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        NativeMethods.HideFromAltTab(_hwnd);
        BehindWindowCapturer.RegisterWindow(_hwnd);
        BehindWindowCapturer.RegisterMenuWindow(_hwnd);

        // Pre-create & capture glass BEFORE Frame 0 is ever painted (excludes any fading-out previous menu!).
        RebuildDevicePixelBackdrop();
        RefreshMenuBackdrop(false);

        if (_themeMode == GlassThemeMode.Auto && _backdrop != null && _backdrop.HasLiveDesktopCapture)
        {
            bool wantLight = _backdrop.LastAverageLuminance >= 0.48;
            if (wantLight != _light)
            {
                _light = wantLight;
                BuildVisualTree();
                RebuildDevicePixelBackdrop();
                RefreshMenuBackdrop(false);
            }
        }

        if (_backdropImage != null && _backdrop != null) _backdropImage.Source = _backdrop.Surface;
    }

    private void RebuildDevicePixelBackdrop()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        float ps = (float)Math.Max(1.0, dpi.DpiScaleX);
        int pxW = (int)Math.Round(_cardW * dpi.DpiScaleX);
        int pxH = (int)Math.Round(_cardH * dpi.DpiScaleY);
        var scaledSubLenses = new List<GlassSubLens>(_subLenses.Count);
        foreach (var sl in _subLenses)
        {
            scaledSubLenses.Add(new GlassSubLens(
                sl.X * ps, sl.Y * ps, sl.Width * ps, sl.Height * ps, sl.CornerRadius * ps, sl.IsSelected));
        }

        _backdrop?.Dispose();
        _backdrop = new LiquidGlassBackdrop(pxW, pxH,
            cornerRadius: (float)(MenuCornerRadius * ps),
            rimThickness: 32f * ps,
            maxRefractPx: 34f * ps,
            captureMargin: (int)Math.Ceiling(42 * ps),
            menuOptics: true,
            pixelScale: ps,
            initialLightTheme: _light,
            subLenses: scaledSubLenses);
    }

    private static MediaSolidColorBrush B(byte a, byte r, byte g, byte b) => new(MediaColor.FromArgb(a, r, g, b));

    private static void AnimateOpacity(UIElement el, double to, Duration d)
    {
        el.BeginAnimation(OpacityProperty,
            new DoubleAnimation(to, d) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    // Translucent 3D liquid droplet hover overlay (anisotropic 130°/310° wet catchlight, 0% at 45°/225° -> ZERO wireframe or solid blue block!)
    private static Border CreateLiquidHoverDroplet(double cornerRadius, bool light)
    {
        return new Border
        {
            CornerRadius = new CornerRadius(cornerRadius),
            IsHitTestVisible = false,
            Opacity = 0,
            BorderThickness = new Thickness(0.85),
            Background = new System.Windows.Media.RadialGradientBrush
            {
                Center = new MediaPoint(0.38, 0.12),
                GradientOrigin = new MediaPoint(0.38, 0.10),
                RadiusX = 0.85,
                RadiusY = 1.05,
                GradientStops =
                {
                    new GradientStop(light ? MediaColor.FromArgb(0x52, 0xFF, 0xFF, 0xFF) : MediaColor.FromArgb(0x28, 0xDC, 0xEE, 0xFF), 0.0),
                    new GradientStop(light ? MediaColor.FromArgb(0x1E, 0xD8, 0xEC, 0xFF) : MediaColor.FromArgb(0x14, 0x38, 0x98, 0xFF), 0.55),
                    new GradientStop(light ? MediaColor.FromArgb(0x0E, 0xA8, 0xD4, 0xFF) : MediaColor.FromArgb(0x0A, 0x18, 0x78, 0xFF), 1.0)
                }
            },
            BorderBrush = new MediaLinearGradientBrush
            {
                StartPoint = new MediaPoint(0.0, 0.0),
                EndPoint = new MediaPoint(1.0, 1.0),
                GradientStops =
                {
                    new GradientStop(MediaColor.FromArgb(light ? (byte)0xC8 : (byte)0x90, 0xFF, 0xFF, 0xFF), 0.0),
                    new GradientStop(MediaColor.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.28),
                    new GradientStop(MediaColor.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.72),
                    new GradientStop(MediaColor.FromArgb(light ? (byte)0x80 : (byte)0x58, 0x78, 0xC8, 0xFF), 1.0)
                }
            }
        };
    }

    private void BuildVisualTree()
    {
        bool light = _light;
        var trackedSubLenses = new List<(FrameworkElement Element, float Radius, bool IsSelected)>();

        var primaryText = light ? B(0xFF, 0x0B, 0x10, 0x1B) : B(0xFF, 0xF8, 0xFA, 0xFF);
        var mutedText = light ? B(0xAD, 0x18, 0x22, 0x34) : B(0xA8, 0xD6, 0xE4, 0xF8);
        var subtleStageText = light ? B(0x78, 0x1E, 0x2C, 0x42) : B(0x74, 0xCC, 0xDC, 0xF4);
        var activeStageText = light ? B(0xE8, 0x00, 0x5A, 0xCC) : B(0xEE, 0x8C, 0xCE, 0xFF);
        var accent = light ? MediaColor.FromRgb(0x00, 0x72, 0xF5) : MediaColor.FromRgb(0x4C, 0xAC, 0xFF);
        var accentBrush = new MediaSolidColorBrush(accent);
        var textShadow = light
            ? new DropShadowEffect { BlurRadius = 3.0, ShadowDepth = 0, Color = Colors.White, Opacity = 0.60 }
            : new DropShadowEffect { BlurRadius = 4.0, ShadowDepth = 0.7, Direction = 270, Color = Colors.Black, Opacity = 0.75 };
        var fontFamily = new System.Windows.Media.FontFamily(UiFont);

        // NO DropShadowEffect on stack container (prevents blurring or casting dirty black shadows behind glass rims!)
        var stack = new StackPanel { Margin = new Thickness(9, 9, 9, 9) };

        foreach (var entry in _entries)
        {
            switch (entry)
            {
                case GlassMenuHeader header:
                {
                    stack.Children.Add(new TextBlock
                    {
                        Text = header.Text,
                        FontFamily = fontFamily,
                        FontSize = 11.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = mutedText,
                        Effect = textShadow,
                        Margin = new Thickness(10, 4, 10, 3)
                    });
                    break;
                }

                case GlassMenuSeparator:
                {
                    stack.Children.Add(new System.Windows.Shapes.Rectangle
                    {
                        Height = 1,
                        Margin = new Thickness(10, 4, 10, 4),
                        Fill = new MediaLinearGradientBrush
                        {
                            StartPoint = new MediaPoint(0, 0.5),
                            EndPoint = new MediaPoint(1, 0.5),
                            GradientStops =
                            {
                                new GradientStop(MediaColor.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.0),
                                new GradientStop(light ? MediaColor.FromArgb(0x22, 0x10, 0x18, 0x28) : MediaColor.FromArgb(0x22, 0xFF, 0xFF, 0xFF), 0.5),
                                new GradientStop(MediaColor.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1.0)
                            }
                        },
                        SnapsToDevicePixels = true
                    });
                    break;
                }

                case GlassMenuAction action:
                {
                    var row = new Grid
                    {
                        Margin = new Thickness(0, 1, 0, 1),
                        Background = MediaBrushes.Transparent,
                        Cursor = System.Windows.Input.Cursors.Hand
                    };

                    var hoverDroplet = CreateLiquidHoverDroplet(11, light);
                    row.Children.Add(hoverDroplet);
                    if (action.IsChecked)
                    {
                        trackedSubLenses.Add((row, 11f, true));
                    }

                    var grid = new Grid { Margin = new Thickness(10, 6.5, 10, 6.5) };
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    if (action.IsChecked)
                    {
                        var checkPath = new System.Windows.Shapes.Path
                        {
                            Data = Geometry.Parse("M 1.5,5.6 L 4.4,8.4 L 10,2.2"),
                            Stroke = accentBrush,
                            StrokeThickness = 2.0,
                            StrokeStartLineCap = PenLineCap.Round,
                            StrokeEndLineCap = PenLineCap.Round,
                            StrokeLineJoin = PenLineJoin.Round,
                            Width = 12,
                            Height = 10,
                            Effect = textShadow,
                            VerticalAlignment = VerticalAlignment.Center,
                            HorizontalAlignment = System.Windows.HorizontalAlignment.Left
                        };
                        Grid.SetColumn(checkPath, 0);
                        grid.Children.Add(checkPath);
                    }
                    else if (action.DotColor.HasValue)
                    {
                        var dot = new Ellipse
                        {
                            Width = 8,
                            Height = 8,
                            Fill = new MediaSolidColorBrush(action.DotColor.Value),
                            Stroke = B(0x70, 0xFF, 0xFF, 0xFF),
                            StrokeThickness = 0.7,
                            VerticalAlignment = VerticalAlignment.Center,
                            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
                            Margin = new Thickness(1, 0, 0, 0)
                        };
                        Grid.SetColumn(dot, 0);
                        grid.Children.Add(dot);
                    }

                    var label = new TextBlock
                    {
                        Text = action.Label,
                        FontFamily = fontFamily,
                        FontSize = 13,
                        FontWeight = action.IsChecked ? FontWeights.SemiBold : FontWeights.Normal,
                        Foreground = primaryText,
                        Effect = textShadow,
                        VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    };
                    Grid.SetColumn(label, 1);
                    grid.Children.Add(label);

                    TextBlock? badgeText = null;
                    if (!string.IsNullOrWhiteSpace(action.Badge))
                    {
                        // Clean borderless Apple typography (zero ugly wireframe boxes on every row!)
                        badgeText = new TextBlock
                        {
                            Text = action.Badge,
                            FontFamily = fontFamily,
                            FontSize = 11,
                            FontWeight = action.IsChecked ? FontWeights.SemiBold : FontWeights.Normal,
                            Foreground = action.IsChecked ? activeStageText : subtleStageText,
                            Effect = textShadow,
                            Margin = new Thickness(10, 0, 1, 0),
                            VerticalAlignment = VerticalAlignment.Center
                        };
                        Grid.SetColumn(badgeText, 2);
                        grid.Children.Add(badgeText);
                    }

                    row.Children.Add(grid);
                    row.MouseEnter += (_, _) =>
                    {
                        AnimateOpacity(hoverDroplet, action.IsChecked ? 0.45 : 1.0, HoverIn);
                        if (badgeText != null && !action.IsChecked) badgeText.Foreground = primaryText;
                    };
                    row.MouseLeave += (_, _) =>
                    {
                        AnimateOpacity(hoverDroplet, 0.0, HoverOut);
                        if (badgeText != null && !action.IsChecked) badgeText.Foreground = subtleStageText;
                    };
                    row.MouseLeftButtonUp += (_, e) =>
                    {
                        e.Handled = true;
                        action.OnClick();
                        if (!action.KeepOpen) SafeClose();
                    };

                    stack.Children.Add(row);
                    break;
                }

                case GlassMenuTileGrid tileGrid:
                {
                    int cols = Math.Max(1, tileGrid.Columns);
                    int rows = (int)Math.Ceiling(tileGrid.Tiles.Length / (double)cols);
                    var grid = new Grid { Margin = new Thickness(4, 2, 4, 3) };
                    for (int c = 0; c < cols; c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    for (int r = 0; r < rows; r++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                    for (int i = 0; i < tileGrid.Tiles.Length; i++)
                    {
                        var tile = tileGrid.Tiles[i];
                        var tileHost = new Grid
                        {
                            Margin = new Thickness(3),
                            Background = MediaBrushes.Transparent,
                            Cursor = System.Windows.Input.Cursors.Hand,
                            RenderTransformOrigin = new MediaPoint(0.5, 0.5),
                            RenderTransform = new ScaleTransform(1, 1)
                        };

                        // Every tile is a genuine 3D refractive sub-lens in LiquidGlassBackdrop!
                        trackedSubLenses.Add((tileHost, 11.5f, tile.IsSelected));

                        var hoverDroplet = CreateLiquidHoverDroplet(11.5, light);
                        tileHost.Children.Add(hoverDroplet);

                        var tileLabel = new TextBlock
                        {
                            Text = tile.Label,
                            FontFamily = fontFamily,
                            FontSize = 12,
                            FontWeight = tile.IsSelected ? FontWeights.SemiBold : FontWeights.Normal,
                            Foreground = tile.IsSelected ? (light ? activeStageText : MediaBrushes.White) : primaryText,
                            Effect = textShadow,
                            Margin = new Thickness(6, 7.5, 6, 7.5),
                            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center,
                            TextTrimming = TextTrimming.CharacterEllipsis
                        };
                        tileHost.Children.Add(tileLabel);

                        var st = (ScaleTransform)tileHost.RenderTransform;
                        tileHost.MouseEnter += (_, _) => AnimateOpacity(hoverDroplet, tile.IsSelected ? 0.45 : 1.0, HoverIn);
                        tileHost.MouseLeave += (_, _) =>
                        {
                            AnimateOpacity(hoverDroplet, 0.0, HoverOut);
                            st.ScaleX = st.ScaleY = 1;
                        };
                        tileHost.MouseLeftButtonDown += (_, _) => st.ScaleX = st.ScaleY = 0.96;
                        tileHost.MouseLeftButtonUp += (_, e) =>
                        {
                            e.Handled = true;
                            st.ScaleX = st.ScaleY = 1;
                            tile.OnClick();
                            if (!tileGrid.KeepOpen) SafeClose();
                        };
                        Grid.SetRow(tileHost, i / cols);
                        Grid.SetColumn(tileHost, i % cols);
                        grid.Children.Add(tileHost);
                    }

                    stack.Children.Add(grid);
                    break;
                }

                case GlassMenuSegmentRow segRow:
                {
                    var container = new StackPanel { Margin = new Thickness(8, 3, 8, 5) };
                    container.Children.Add(new TextBlock
                    {
                        Text = segRow.Title,
                        FontFamily = fontFamily,
                        FontSize = 11.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = mutedText,
                        Effect = textShadow,
                        Margin = new Thickness(2, 0, 0, 5)
                    });

                    // Carved recessed dark crystal trough (zero bright grey wireframe outline!)
                    var barBorder = new Border
                    {
                        CornerRadius = new CornerRadius(11),
                        Padding = new Thickness(2.5),
                        Background = light ? B(0x12, 0x08, 0x12, 0x24) : B(0x28, 0x00, 0x00, 0x00),
                        BorderThickness = new Thickness(0.6),
                        BorderBrush = new MediaLinearGradientBrush
                        {
                            StartPoint = new MediaPoint(0.5, 0),
                            EndPoint = new MediaPoint(0.5, 1),
                            GradientStops =
                            {
                                new GradientStop(MediaColor.FromArgb(0x24, 0x00, 0x00, 0x00), 0.0),
                                new GradientStop(MediaColor.FromArgb(light ? (byte)0x38 : (byte)0x1E, 0xFF, 0xFF, 0xFF), 1.0)
                            }
                        }
                    };

                    var barGrid = new Grid();
                    for (int i = 0; i < segRow.Options.Length; i++)
                    {
                        barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                        var opt = segRow.Options[i];
                        var btn = new Grid
                        {
                            Background = MediaBrushes.Transparent,
                            Cursor = System.Windows.Input.Cursors.Hand
                        };
                        if (opt.IsSelected)
                        {
                            trackedSubLenses.Add((btn, 8.5f, true));
                        }

                        var hoverDroplet = CreateLiquidHoverDroplet(8.5, light);
                        btn.Children.Add(hoverDroplet);
                        btn.Children.Add(new TextBlock
                        {
                            Text = opt.Label,
                            FontFamily = fontFamily,
                            FontSize = 11.5,
                            FontWeight = opt.IsSelected ? FontWeights.SemiBold : FontWeights.Normal,
                            Foreground = opt.IsSelected ? (light ? activeStageText : MediaBrushes.White) : primaryText,
                            Effect = textShadow,
                            Margin = new Thickness(2, 5, 2, 5),
                            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center
                        });

                        btn.MouseEnter += (_, _) =>
                        {
                            if (!opt.IsSelected) AnimateOpacity(hoverDroplet, 0.9, HoverIn);
                        };
                        btn.MouseLeave += (_, _) =>
                        {
                            if (!opt.IsSelected) AnimateOpacity(hoverDroplet, 0.0, HoverOut);
                        };
                        btn.MouseLeftButtonUp += (_, e) =>
                        {
                            e.Handled = true;
                            opt.OnClick();
                            if (!segRow.KeepOpen) SafeClose();
                        };
                        Grid.SetColumn(btn, i);
                        barGrid.Children.Add(btn);
                    }

                    barBorder.Child = barGrid;
                    container.Children.Add(barBorder);
                    stack.Children.Add(container);
                    break;
                }

                case GlassMenuColorRow colorRow:
                {
                    var container = new StackPanel { Margin = new Thickness(8, 3, 8, 6) };
                    container.Children.Add(new TextBlock
                    {
                        Text = colorRow.Title,
                        FontFamily = fontFamily,
                        FontSize = 11.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = mutedText,
                        Effect = textShadow,
                        Margin = new Thickness(2, 0, 0, 6)
                    });

                    var swatchPanel = new StackPanel
                    {
                        Orientation = System.Windows.Controls.Orientation.Horizontal,
                        HorizontalAlignment = System.Windows.HorizontalAlignment.Center
                    };

                    foreach (var sw in colorRow.Swatches)
                    {
                        MediaBrush fill = sw.IsRainbow
                            ? new System.Windows.Media.RadialGradientBrush
                            {
                                GradientOrigin = new MediaPoint(0.3, 0.25),
                                GradientStops =
                                {
                                    new GradientStop(MediaColor.FromRgb(0xFF, 0xFF, 0xFF), 0.0),
                                    new GradientStop(MediaColor.FromRgb(0xFF, 0xD1, 0x66), 0.25),
                                    new GradientStop(MediaColor.FromRgb(0xFF, 0x4D, 0x6D), 0.55),
                                    new GradientStop(MediaColor.FromRgb(0x7B, 0x5C, 0xFF), 0.80),
                                    new GradientStop(MediaColor.FromRgb(0x06, 0xB6, 0xD4), 1.0)
                                }
                            }
                            : new MediaLinearGradientBrush
                            {
                                StartPoint = new MediaPoint(0.3, 0),
                                EndPoint = new MediaPoint(0.7, 1),
                                GradientStops =
                                {
                                    new GradientStop(Lighten(sw.Color, 0.28), 0.0),
                                    new GradientStop(sw.Color, 0.55),
                                    new GradientStop(Darken(sw.Color, 0.12), 1.0)
                                }
                            };

                        var circle = new Grid
                        {
                            Width = 22,
                            Height = 22,
                            Margin = new Thickness(3.5, 0, 3.5, 0),
                            Cursor = System.Windows.Input.Cursors.Hand,
                            ToolTip = sw.Tooltip,
                            RenderTransformOrigin = new MediaPoint(0.5, 0.5),
                            RenderTransform = new ScaleTransform(1, 1),
                            Background = MediaBrushes.Transparent
                        };
                        circle.Children.Add(new Ellipse
                        {
                            Fill = fill,
                            Stroke = light ? B(0x30, 0x00, 0x00, 0x00) : B(0x40, 0xFF, 0xFF, 0xFF),
                            StrokeThickness = 0.8,
                            Effect = new DropShadowEffect { BlurRadius = 5, ShadowDepth = 1, Direction = 270, Opacity = 0.25, Color = Colors.Black }
                        });
                        // Glass dome highlight on each swatch
                        circle.Children.Add(new Ellipse
                        {
                            Margin = new Thickness(3, 2, 3, 9),
                            IsHitTestVisible = false,
                            Fill = new MediaLinearGradientBrush
                            {
                                StartPoint = new MediaPoint(0.5, 0),
                                EndPoint = new MediaPoint(0.5, 1),
                                GradientStops =
                                {
                                    new GradientStop(MediaColor.FromArgb(0x90, 0xFF, 0xFF, 0xFF), 0),
                                    new GradientStop(MediaColor.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1)
                                }
                            }
                        });

                        var st = (ScaleTransform)circle.RenderTransform;
                        circle.MouseEnter += (_, _) => AnimateScale(st, 1.16, 180);
                        circle.MouseLeave += (_, _) => AnimateScale(st, 1.0, 220);
                        circle.MouseLeftButtonUp += (_, e) =>
                        {
                            e.Handled = true;
                            sw.OnClick();
                            if (!colorRow.KeepOpen) SafeClose();
                        };
                        swatchPanel.Children.Add(circle);
                    }

                    container.Children.Add(swatchPanel);
                    stack.Children.Add(container);
                    break;
                }
            }
        }

        // Exact content measurement so backdrop, clip and shadow match pixel-for-pixel.
        stack.Measure(new System.Windows.Size(_menuWidth, double.PositiveInfinity));
        _cardW = _menuWidth;
        _cardH = Math.Max(48, (int)Math.Ceiling(stack.DesiredSize.Height));

        _backdropImage = new MediaImage
        {
            Source = _backdrop?.Surface,
            Width = _cardW,
            Height = _cardH,
            Stretch = Stretch.Fill,
            IsHitTestVisible = false
        };
        RenderOptions.SetBitmapScalingMode(_backdropImage, BitmapScalingMode.Linear);

        // Delicate cursor-tracking wet glint (never a milky white fog cloud!)
        _cursorLight = new Ellipse
        {
            Width = 140,
            Height = 140,
            IsHitTestVisible = false,
            Opacity = 0,
            Fill = new System.Windows.Media.RadialGradientBrush
            {
                GradientStops =
                {
                    new GradientStop(MediaColor.FromArgb(light ? (byte)0x1E : (byte)0x10, 0xFF, 0xFF, 0xFF), 0.0),
                    new GradientStop(MediaColor.FromArgb(light ? (byte)0x08 : (byte)0x04, 0xFF, 0xFF, 0xFF), 0.45),
                    new GradientStop(MediaColor.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1.0)
                }
            }
        };
        _lightCanvas = new Canvas { IsHitTestVisible = false, ClipToBounds = true };
        _lightCanvas.Children.Add(_cursorLight);

        // Delicate anisotropic diagonal catchlight (ZERO opacity across 45°/225° diagonals so physical LUT Fresnel rim shines cleanly!)
        var specularRim = new Border
        {
            CornerRadius = new CornerRadius(MenuCornerRadius),
            BorderThickness = new Thickness(0.75),
            IsHitTestVisible = false,
            BorderBrush = new MediaLinearGradientBrush
            {
                StartPoint = new MediaPoint(0.0, 0.0),
                EndPoint = new MediaPoint(1.0, 1.0),
                GradientStops =
                {
                    new GradientStop(MediaColor.FromArgb(light ? (byte)0xB8 : (byte)0x84, 0xFF, 0xFF, 0xFF), 0.0),
                    new GradientStop(MediaColor.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.30),
                    new GradientStop(MediaColor.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.70),
                    new GradientStop(MediaColor.FromArgb(light ? (byte)0x78 : (byte)0x4E, 0xFF, 0xFF, 0xFF), 1.0)
                }
            }
        };

        // Subtle outer contour hairline only for separation over pure white backgrounds
        var outerHairline = new Border
        {
            CornerRadius = new CornerRadius(MenuCornerRadius),
            BorderThickness = new Thickness(0.5),
            IsHitTestVisible = false,
            BorderBrush = light ? B(0x18, 0x08, 0x12, 0x24) : B(0x38, 0x00, 0x00, 0x00)
        };

        _cardRoot = new Grid
        {
            Width = _cardW,
            Height = _cardH,
            Clip = new RectangleGeometry(new Rect(0, 0, _cardW, _cardH), MenuCornerRadius, MenuCornerRadius)
        };
        _cardRoot.Children.Add(_backdropImage);
        _cardRoot.Children.Add(_lightCanvas);
        _cardRoot.Children.Add(outerHairline);
        _cardRoot.Children.Add(specularRim);
        _cardRoot.Children.Add(stack);

        // Pre-arrange _cardRoot so every nested liquid droplet has exact pixel-aligned coordinates in _backdrop!
        _cardRoot.Measure(new System.Windows.Size(_cardW, _cardH));
        _cardRoot.Arrange(new Rect(0, 0, _cardW, _cardH));
        _subLenses.Clear();
        foreach (var (el, radiusDip, isSel) in trackedSubLenses)
        {
            if (el.ActualWidth > 2 && el.ActualHeight > 2)
            {
                var pt = el.TranslatePoint(new MediaPoint(0, 0), _cardRoot);
                _subLenses.Add(new GlassSubLens((float)pt.X, (float)pt.Y, (float)el.ActualWidth, (float)el.ActualHeight, radiusDip, isSel));
            }
        }

        _cardRoot.MouseMove += (_, e) =>
        {
            if (_cursorLight == null) return;
            var p = e.GetPosition(_cardRoot);
            Canvas.SetLeft(_cursorLight, p.X - _cursorLight.Width / 2);
            Canvas.SetTop(_cursorLight, p.Y - _cursorLight.Height / 2);
        };
        _cardRoot.MouseEnter += (_, _) => _cursorLight?.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(220)));
        _cardRoot.MouseLeave += (_, _) => _cursorLight?.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(320)));

        // Layered physical shadow: wide ambient occlusion + tight contact shadow.
        // (Opaque fill is required - DropShadowEffect derives its density from the element alpha.)
        var shadowColor = light ? MediaColor.FromRgb(0x0B, 0x12, 0x24) : Colors.Black;
        var ambientShadow = new Border
        {
            Margin = new Thickness(2),
            CornerRadius = new CornerRadius(MenuCornerRadius),
            Background = new MediaSolidColorBrush(shadowColor),
            IsHitTestVisible = false,
            Effect = new DropShadowEffect
            {
                BlurRadius = 40,
                ShadowDepth = 12,
                Direction = 270,
                Color = shadowColor,
                Opacity = light ? 0.26 : 0.55,
                RenderingBias = RenderingBias.Quality
            }
        };
        var contactShadow = new Border
        {
            Margin = new Thickness(1.5),
            CornerRadius = new CornerRadius(MenuCornerRadius),
            Background = new MediaSolidColorBrush(shadowColor),
            IsHitTestVisible = false,
            Effect = new DropShadowEffect
            {
                BlurRadius = 7,
                ShadowDepth = 1.5,
                Direction = 270,
                Color = shadowColor,
                Opacity = light ? 0.14 : 0.40
            }
        };

        _popScale = new ScaleTransform(0.9, 0.9);
        _popShift = new TranslateTransform(0, 0);
        var tg = new TransformGroup();
        tg.Children.Add(_popScale);
        tg.Children.Add(_popShift);

        _outer = new Grid
        {
            Width = _cardW,
            Height = _cardH,
            Margin = new Thickness(PadX, PadTop, PadX, PadBottom),
            RenderTransformOrigin = new MediaPoint(0.5, 1.0),
            RenderTransform = tg,
            Opacity = 0
        };
        _outer.Children.Add(ambientShadow);
        _outer.Children.Add(contactShadow);
        _outer.Children.Add(_cardRoot);

        Width = _cardW + PadX * 2;
        Height = _cardH + PadTop + PadBottom;
        Content = _outer;
    }

    private static MediaColor Lighten(MediaColor c, double t) => MediaColor.FromRgb(
        (byte)(c.R + (255 - c.R) * t), (byte)(c.G + (255 - c.G) * t), (byte)(c.B + (255 - c.B) * t));

    private static MediaColor Darken(MediaColor c, double t) => MediaColor.FromRgb(
        (byte)(c.R * (1 - t)), (byte)(c.G * (1 - t)), (byte)(c.B * (1 - t)));

    private static void AnimateScale(ScaleTransform st, double to, int ms)
    {
        var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.45 };
        st.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease });
        st.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease });
    }

    private (int L, int T, int W, int H) GetCardDeviceRect()
    {
        // Measured on the Window itself, NOT on the animated card, so the pop-in scale
        // transform never shifts or shrinks the captured desktop region.
        var tl = PointToScreen(new MediaPoint(PadX, PadTop));
        var br = PointToScreen(new MediaPoint(PadX + _cardW, PadTop + _cardH));
        return ((int)Math.Round(tl.X), (int)Math.Round(tl.Y),
                Math.Max(1, (int)Math.Round(br.X - tl.X)), Math.Max(1, (int)Math.Round(br.Y - tl.Y)));
    }

    private void LiquidGlassMenuWindow_Loaded(object sender, RoutedEventArgs e)
    {
        // Live refraction: follows videos / animations / windows moving behind the menu.
        _liveTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(50) };
        _liveTimer.Tick += (_, _) => RefreshMenuBackdrop(true);
        _liveTimer.Start();

        // Spring pop-in from the anchor side.
        if (_outer != null && _popScale != null && _popShift != null)
        {
            double originX = Math.Clamp((_anchorScreenDip.X - (Left + PadX)) / Math.Max(1, _cardW), 0.1, 0.9);
            _outer.RenderTransformOrigin = new MediaPoint(originX, _openedAbove ? 1.0 : 0.0);

            var spring = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.32 };
            var fade = new CubicEase { EasingMode = EasingMode.EaseOut };
            var dur = TimeSpan.FromMilliseconds(300);
            _outer.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120)) { EasingFunction = fade });
            _popScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.88, 1.0, dur) { EasingFunction = spring });
            _popScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.84, 1.0, dur) { EasingFunction = spring });
            _popShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(_openedAbove ? 8 : -8, 0, dur) { EasingFunction = spring });
        }
    }

    public void RefreshMenuBackdrop() => RefreshMenuBackdrop(false);

    private void RefreshMenuBackdrop(bool live)
    {
        if (_backdrop == null || _cardRoot == null || _hwnd == IntPtr.Zero) return;
        try
        {
            var r = GetCardDeviceRect();
            var theme = _light ? GlassThemeMode.Light : GlassThemeMode.Dark;
            bool ok = _backdrop.UpdateFromScreen(
                r.L, r.T, r.W, r.H, theme,
                strongerFrost: false, skipIfUnchanged: live,
                excludeMenusOnly: true);
            if (!ok && !live && !_backdrop.HasLiveDesktopCapture)
            {
                _backdrop.RenderSyntheticFallback(_light, strongerFrost: false);
            }
        }
        catch { }
    }

    public void SafeClose()
    {
        if (_closing) return;
        _closing = true;
        _liveTimer?.Stop();

        if (_outer == null || _popScale == null || !IsLoaded)
        {
            try { Close(); } catch { }
            return;
        }

        try
        {
            IsHitTestVisible = false;
            var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
            var d = TimeSpan.FromMilliseconds(110);
            var fade = new DoubleAnimation(0, d) { EasingFunction = ease };
            fade.Completed += (_, _) => { try { Close(); } catch { } };
            _popScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.94, d) { EasingFunction = ease });
            _popScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.94, d) { EasingFunction = ease });
            _outer.BeginAnimation(OpacityProperty, fade);
        }
        catch
        {
            try { Close(); } catch { }
        }
    }
}
