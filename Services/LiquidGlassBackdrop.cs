using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace GlassBatteryBar.Services;

/// <summary>
/// Physical 3D Apple Liquid Glass (iOS 26 / macOS Tahoe) optical engine:
/// - Analytical 3D convex meniscus surface normal N = (Nx, Ny, Nz) from rounded-box SDF
/// - Exact 3D Snell's Law ray refraction (air -> crown/flint glass IOR 1.47 / 1.52 / 1.58) with RGB dispersion
/// - Dual-sharpness sampling: crystal-sharp refracted reflections along the curved glass lip + gentle vibrancy blur inside
/// - Schlick Fresnel (1 - Nz)^5 + anisotropic dual-opposing specular rim (bright at 130° & 310°, vanishing at 45° & 225° diagonals)
/// - Subtle inner meniscus depth shading & bottom caustic glow
/// </summary>
public readonly record struct GlassSubLens(
    float X, float Y, float Width, float Height, float CornerRadius, bool IsSelected = true);

public sealed class LiquidGlassBackdrop : IDisposable
{
    public const int DefaultPillWidth = 268;
    public const int DefaultPillHeight = 44;

    private struct LensPixel
    {
        public byte Inside;
        public byte Alpha;
        public float Rx, Ry;
        public float Gx, Gy;
        public float Bx, By;
        public float ReflX, ReflY; // Grazing environment reflection sample on curved meniscus lip
        public float RimSharpMix;  // 1 = raw 0-blur meniscus refraction, 0 = crystal interior
        public float Fresnel;      // Grazing environment reflection weight (zero flat grey fog!)
        public float Specular;     // Razor-sharp anisotropic rim highlight + fine inner caustic filament
        public float SubTint;      // Translucent crystal-aqua volume glow inside active sub-lens droplets
        public float SubShadow;    // Delicate contact micro-shadow immediately outside raised sub-lens droplets
    }

    public int Width { get; }
    public int Height { get; }
    public float CornerRadius { get; }

    private readonly int Margin;
    private readonly bool _menuOptics;
    private readonly float _ps;
    private readonly int _capWidth;
    private readonly int _capHeight;
    private readonly LensPixel[] _lut;
    private readonly byte[] _rawCap;
    private byte[]? _blurTemp;
    private byte[]? _blurred;
    private readonly byte[] _outPixels;

    private ulong _lastSignature;
    private bool _lastLightGlass;
    private bool _disposed;

    public WriteableBitmap Surface { get; }
    public double LastAverageLuminance { get; private set; } = 0.25;
    public bool HasLiveDesktopCapture { get; private set; }

    public LiquidGlassBackdrop(
        int width = DefaultPillWidth,
        int height = DefaultPillHeight,
        float cornerRadius = 21.1f,
        float rimThickness = 15.0f,
        float maxRefractPx = 20.0f,
        int captureMargin = 28,
        bool menuOptics = false,
        float pixelScale = 1f,
        bool initialLightTheme = false,
        IReadOnlyList<GlassSubLens>? subLenses = null)
    {
        _ps = Math.Max(0.5f, pixelScale);
        Margin = Math.Max(8, captureMargin);
        _menuOptics = menuOptics;
        _lastLightGlass = initialLightTheme;
        LastAverageLuminance = initialLightTheme ? 0.62 : 0.22;
        Width = Math.Max(24, width);
        Height = Math.Max(24, height);
        CornerRadius = Math.Clamp(cornerRadius, 6f, Math.Min(Width, Height) * 0.5f - 0.8f);

        _capWidth = Width + Margin * 2;
        _capHeight = Height + Margin * 2;
        _rawCap = new byte[_capWidth * _capHeight * 4];
        _outPixels = new byte[Width * Height * 4];

        Surface = new WriteableBitmap(Width, Height, 96, 96, PixelFormats.Pbgra32, null);
        _lut = BuildLensLut(Width, Height, _capWidth, _capHeight, CornerRadius, rimThickness, maxRefractPx, Margin, _menuOptics, _ps, subLenses);
        RenderSyntheticFallback(lightTheme: initialLightTheme);
    }

    private static LensPixel[] BuildLensLut(
        int width, int height, int capW, int capH,
        float radius, float rimThickness, float maxRefractPx,
        int margin, bool menu, float ps, IReadOnlyList<GlassSubLens>? subLenses)
    {
        var lut = new LensPixel[width * height];
        float halfW = width * 0.5f;
        float halfH = height * 0.5f;
        float inset = 0.75f * ps;
        float r = Math.Min(radius, Math.Min(halfW, halfH) - inset);
        float bx = (halfW - inset) - r;
        float by = (halfH - inset) - r;

        // C1-continuous lens normal field radius: keeping rLens >= rimThickness * 1.2f guarantees
        // zero 45° diagonal normal creases inside the rounded corners!
        float rLens = Math.Min(Math.Max(r, rimThickness * 1.22f), Math.Min(halfW, halfH) - inset);
        float lbx = (halfW - inset) - rLens;
        float lby = (halfH - inset) - rLens;

        // Chromatic indices of refraction (air = 1.0 -> high-dispersion liquid crystal)
        const float EtaR = 1.0f / 1.44f;
        const float EtaG = 1.0f / 1.52f;
        const float EtaB = 1.0f / 1.62f;

        // Normalize max Snell deflection at grazing sinTheta = 0.94 so maxRefractPx controls exact peak pixel shift
        float refPeak = SnellDeflection(0.94f, EtaG);
        float slabScale = maxRefractPx / MathF.Max(0.05f, refPeak);
        float minHalf = MathF.Max(8f, Math.Min(halfW, halfH) - inset);
        float peakDomeMag = menu ? 0.068f : 0.092f;

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                float px = (x + 0.5f) - halfW;
                float py = (y + 0.5f) - halfH;

                float qx = MathF.Abs(px) - bx;
                float qy = MathF.Abs(py) - by;
                float ox = MathF.Max(qx, 0f);
                float oy = MathF.Max(qy, 0f);
                float outsideDist = MathF.Sqrt(ox * ox + oy * oy);
                float insideDist = MathF.Min(MathF.Max(qx, qy), 0f);
                float sdf = outsideDist + insideDist - r;

                int idx = y * width + x;
                if (sdf > 0.85f)
                {
                    lut[idx].Inside = 0;
                    lut[idx].Alpha = 0;
                    continue;
                }

                float coverage = Math.Clamp(0.5f - sdf, 0f, 1f);
                byte alpha = (byte)Math.Round(coverage * 255f);

                // C1-smooth 2D outward unit normal from crease-free lens SDF
                float lqx = MathF.Abs(px) - lbx;
                float lqy = MathF.Abs(py) - lby;
                float lox = MathF.Max(lqx, 0f);
                float loy = MathF.Max(lqy, 0f);
                float nx, ny;
                if (lox > 0.0001f || loy > 0.0001f)
                {
                    float invLen = 1f / MathF.Sqrt(lox * lox + loy * loy);
                    nx = MathF.CopySign(lox * invLen, px);
                    ny = MathF.CopySign(loy * invLen, py);
                }
                else
                {
                    float wx = MathF.Exp(lqx * 0.35f);
                    float wy = MathF.Exp(lqy * 0.35f);
                    float invW = 1f / MathF.Max(0.0001f, MathF.Sqrt(wx * wx + wy * wy));
                    nx = MathF.CopySign(wx * invW, px);
                    ny = MathF.CopySign(wy * invW, py);
                }

                float distFromEdge = MathF.Max(0f, -sdf);

                // u = 0 at outer glass edge, u = 1 at inner rim transition; uBody = 1 at center spine
                float u = Math.Clamp(distFromEdge / MathF.Max(2f, rimThickness), 0f, 1f);
                float uBody = Math.Clamp(distFromEdge / minHalf, 0f, 1f);
                float oneMinusU = 1f - u;

                // Smooth G2 convex water-droplet meniscus slope
                float s = MathF.Pow(oneMinusU, menu ? 1.85f : 1.60f);
                float sinTheta = Math.Clamp(s * 0.94f, 0f, 0.94f);
                float cosTheta = MathF.Sqrt(1f - sinTheta * sinTheta); // Nz

                // Exact 3D Snell's Law ray deflection per RGB wavelength
                float dispR = SnellDeflection(sinTheta, EtaR) * slabScale;
                float dispG = SnellDeflection(sinTheta, EtaG) * slabScale;
                float dispB = SnellDeflection(sinTheta, EtaB) * slabScale;

                // Continuous 3D liquid pillow thickness dome (curves straight lines across BOTH body & vertical walls!)
                float rimSmooth = u * u * (3f - 2f * u);
                float dome = rimSmooth * (0.64f + 0.36f * MathF.Sin(uBody * MathF.PI * 0.5f));
                float lipPinch = (menu ? 0.032f : 0.038f) * s;
                float magG = peakDomeMag * dome - lipPinch;
                float magR = magG * 0.91f;
                float magB = magG * 1.09f;

                float cx = x + margin;
                float cy = y + margin;

                // Pure crystal clarity: wide raw 0-blur meniscus zone, smoothly blending into 1px micro-AA crystal interior
                float rimSharpMix = Math.Clamp(MathF.Pow(oneMinusU, 1.35f) * 1.05f, 0f, 1f);

                // Grazing Fresnel environment reflection (rimCos -> 0 right at 90° outer lip so colorful edge reflection pops!)
                float rimCos = MathF.Sqrt(MathF.Max(0f, 1f - s * s));
                float fresnel = MathF.Pow(1f - rimCos, 3.2f);
                float reflShift = (menu ? 18f : 12f) * ps * oneMinusU;
                float reflX = Math.Clamp(cx + nx * reflShift, 0f, capW - 1.01f);
                float reflY = Math.Clamp(cy + ny * reflShift, 0f, capH - 1.01f);

                // Razor-sharp anisotropic dual-opposing rim catchlight (NO wide softLip/topSheen/botCaustic grey haze!)
                float keyDot = MathF.Max(0f, -(nx * 0.58f + ny * 0.815f));
                float bounceDot = MathF.Max(0f, nx * 0.58f + ny * 0.815f);
                float aniso = 0.04f + 1.24f * MathF.Pow(keyDot, 2.4f) + 0.78f * MathF.Pow(bounceDot, 2.7f);

                float razorLip = MathF.Exp(-distFromEdge / (0.92f * ps));
                float innerCausticCrest = MathF.Exp(-MathF.Pow((distFromEdge - 2.3f * ps) / (0.85f * ps), 2f))
                                          * (0.18f * MathF.Pow(bounceDot, 2.0f) + 0.12f * MathF.Pow(keyDot, 2.2f));

                float spec = razorLip * aniso * 0.96f + innerCausticCrest;
                float rx = cx - px * magR - nx * dispR;
                float ry = cy - py * magR - ny * dispR;
                float gx = cx - px * magG - nx * dispG;
                float gy = cy - py * magG - ny * dispG;
                float bxCoord = cx - px * magB - nx * dispB;
                float byCoord = cy - py * magB - ny * dispB;
                float subTint = 0f;
                float subShadow = 0f;

                // Nested 3D Liquid Droplet Sub-Lenses (active DPI capsule, brightness droplet, sculpted LED crystal pads)
                if (subLenses is { Count: > 0 })
                {
                    float pad = 5.5f * ps;
                    float fx = x + 0.5f;
                    float fy = y + 0.5f;
                    for (int k = 0; k < subLenses.Count; k++)
                    {
                        var sl = subLenses[k];
                        if (fx < sl.X - pad || fx > sl.X + sl.Width + pad ||
                            fy < sl.Y - pad || fy > sl.Y + sl.Height + pad)
                            continue;

                        float shW = sl.Width * 0.5f;
                        float shH = sl.Height * 0.5f;
                        float spx = fx - (sl.X + shW);
                        float spy = fy - (sl.Y + shH);
                        float sr = Math.Min(sl.CornerRadius, Math.Min(shW, shH) - 0.5f * ps);
                        float sbx = shW - sr;
                        float sby = shH - sr;

                        float sqx = MathF.Abs(spx) - sbx;
                        float sqy = MathF.Abs(spy) - sby;
                        float sox = MathF.Max(sqx, 0f);
                        float soy = MathF.Max(sqy, 0f);
                        float subSdf = MathF.Sqrt(sox * sox + soy * soy) + MathF.Min(MathF.Max(sqx, sqy), 0f) - sr;

                        if (subSdf > 0.6f)
                        {
                            // Subtle downward-biased ambient contact shadow under raised active liquid droplets
                            if (sl.IsSelected)
                            {
                                float shFade = MathF.Exp(-subSdf / (2.2f * ps));
                                float downBias = spy > 0f ? 1.15f : 0.45f;
                                subShadow = MathF.Max(subShadow, shFade * downBias * 0.16f);
                            }
                            continue;
                        }

                        float subCov = Math.Clamp(0.5f - subSdf, 0f, 1f);
                        float subRim = Math.Min((sl.IsSelected ? 8.5f : 5.0f) * ps, Math.Min(shW, shH) - 0.5f * ps);
                        float srLens = Math.Min(Math.Max(sr, subRim * 1.2f), Math.Min(shW, shH) - 0.5f * ps);
                        float slqx = MathF.Abs(spx) - (shW - srLens);
                        float slqy = MathF.Abs(spy) - (shH - srLens);
                        float slox = MathF.Max(slqx, 0f);
                        float sloy = MathF.Max(slqy, 0f);
                        float snx, sny;
                        if (slox > 0.0001f || sloy > 0.0001f)
                        {
                            float inv = 1f / MathF.Sqrt(slox * slox + sloy * sloy);
                            snx = MathF.CopySign(slox * inv, spx);
                            sny = MathF.CopySign(sloy * inv, spy);
                        }
                        else
                        {
                            float wx = MathF.Exp(slqx * 0.45f);
                            float wy = MathF.Exp(slqy * 0.45f);
                            float inv = 1f / MathF.Max(0.0001f, MathF.Sqrt(wx * wx + wy * wy));
                            snx = MathF.CopySign(wx * inv, spx);
                            sny = MathF.CopySign(wy * inv, spy);
                        }

                        float distIn = MathF.Max(0f, -subSdf);
                        float su = Math.Clamp(distIn / MathF.Max(1.5f, subRim), 0f, 1f);
                        float sOneMinusU = 1f - su;
                        float ss = MathF.Pow(sOneMinusU, 1.65f);

                        // Physical 3D droplet refraction + RGB dispersion inside the nested capsule!
                        float subDisp = (sl.IsSelected ? 11.5f : 5.2f) * ps * ss;
                        float subMag = (sl.IsSelected ? 0.055f : 0.022f) * (su * su * (3f - 2f * su));
                        rx += (-spx * subMag * 0.90f - snx * subDisp * 0.88f) * subCov;
                        ry += (-spy * subMag * 0.90f - sny * subDisp * 0.88f) * subCov;
                        gx += (-spx * subMag - snx * subDisp) * subCov;
                        gy += (-spy * subMag - sny * subDisp) * subCov;
                        bxCoord += (-spx * subMag * 1.10f - snx * subDisp * 1.12f) * subCov;
                        byCoord += (-spy * subMag * 1.10f - sny * subDisp * 1.12f) * subCov;
                        rimSharpMix = MathF.Max(rimSharpMix, sOneMinusU * subCov);

                        // Anisotropic wet catchlight (bright at 130° top-left & 310° bottom-right, 0% at 45°/225° -> ZERO wireframe box!)
                        float sKey = MathF.Max(0f, -(snx * 0.56f + sny * 0.828f));
                        float sBounce = MathF.Max(0f, snx * 0.56f + sny * 0.828f);
                        float sRazor = MathF.Exp(-distIn / (0.85f * ps));
                        if (sl.IsSelected)
                        {
                            float sAniso = 1.08f * MathF.Pow(sKey, 2.5f) + 0.72f * MathF.Pow(sBounce, 2.7f);
                            float sCaustic = MathF.Exp(-MathF.Pow((distIn - 2.0f * ps) / (0.85f * ps), 2f))
                                             * (0.22f * MathF.Pow(sBounce, 2.1f) + 0.12f * MathF.Pow(sKey, 2.2f));
                            float yRel = Math.Clamp((fy - sl.Y) / MathF.Max(1f, sl.Height), 0f, 1f);
                            float domeSheen = yRel < 0.45f ? MathF.Pow(1f - yRel / 0.45f, 2.2f) * 0.055f : 0f;
                            spec += (sRazor * sAniso * 0.88f + sCaustic + domeSheen) * subCov;
                            subTint = MathF.Max(subTint, (0.38f + 0.62f * sOneMinusU) * subCov);
                        }
                        else
                        {
                            // Unselected sculpted glass pad: whisper-delicate 130°/310° wet bevel, zero harsh outline
                            float sAniso = 0.42f * MathF.Pow(sKey, 2.8f) + 0.24f * MathF.Pow(sBounce, 3.0f);
                            float yRel = Math.Clamp((fy - sl.Y) / MathF.Max(1f, sl.Height), 0f, 1f);
                            float domeSheen = yRel < 0.38f ? MathF.Pow(1f - yRel / 0.38f, 2.4f) * 0.022f : 0f;
                            spec += (sRazor * sAniso + domeSheen) * subCov;
                            subTint = MathF.Max(subTint, 0.08f * subCov);
                        }
                    }
                }

                lut[idx] = new LensPixel
                {
                    Inside = 1,
                    Alpha = alpha,
                    Rx = Math.Clamp(rx, 0f, capW - 1.01f),
                    Ry = Math.Clamp(ry, 0f, capH - 1.01f),
                    Gx = Math.Clamp(gx, 0f, capW - 1.01f),
                    Gy = Math.Clamp(gy, 0f, capH - 1.01f),
                    Bx = Math.Clamp(bxCoord, 0f, capW - 1.01f),
                    By = Math.Clamp(byCoord, 0f, capH - 1.01f),
                    ReflX = reflX,
                    ReflY = reflY,
                    RimSharpMix = rimSharpMix,
                    Fresnel = fresnel,
                    Specular = spec,
                    SubTint = subTint,
                    SubShadow = subShadow
                };
            }
        }

        return lut;
    }

    private static float SnellDeflection(float sinThetaI, float eta)
    {
        float sinThetaT = eta * sinThetaI;
        if (sinThetaT >= 0.999f) return sinThetaI;
        float thetaI = MathF.Asin(sinThetaI);
        float thetaT = MathF.Asin(sinThetaT);
        return MathF.Tan(thetaI - thetaT);
    }

    public bool UpdateFromScreen(
        int screenLeftPx, int screenTopPx, int screenWidthPx, int screenHeightPx,
        GlassThemeMode themeMode, bool strongerFrost = false, bool skipIfUnchanged = false,
        bool excludeMenusOnly = false)
    {
        if (_disposed)
            return false;

        double scaleX = screenWidthPx / (double)Width;
        double scaleY = screenHeightPx / (double)Height;
        int marginPxX = (int)Math.Round(Margin * scaleX);
        int marginPxY = (int)Math.Round(Margin * scaleY);

        int srcLeft = screenLeftPx - marginPxX;
        int srcTop = screenTopPx - marginPxY;
        int srcW = Math.Max(1, screenWidthPx + marginPxX * 2);
        int srcH = Math.Max(1, screenHeightPx + marginPxY * 2);

        int vLeft = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
        int vTop = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
        int vW = Math.Max(1, NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN));
        int vH = Math.Max(1, NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN));
        int vRight = vLeft + vW;
        int vBottom = vTop + vH;

        int cLeft = Math.Max(srcLeft, vLeft);
        int cTop = Math.Max(srcTop, vTop);
        int cRight = Math.Min(srcLeft + srcW, vRight);
        int cBottom = Math.Min(srcTop + srcH, vBottom);
        int cW = cRight - cLeft;
        int cH = cBottom - cTop;

        if (cW <= 2 || cH <= 2)
        {
            HasLiveDesktopCapture = false;
            return false;
        }

        // Keep Magnifier capture box constant-size (boxW x boxH) so sliding across screen edges
        // NEVER resizes _magHwnd (zero Win32 Magnifier resize flicker!).
        int boxW = Math.Min(srcW, vW);
        int boxH = Math.Min(srcH, vH);
        int boxLeft = Math.Clamp(srcLeft, vLeft, vRight - boxW);
        int boxTop = Math.Clamp(srcTop, vTop, vBottom - boxH);
        int srcCropX = cLeft - boxLeft;
        int srcCropY = cTop - boxTop;

        int dstX0 = Math.Clamp((int)Math.Round((cLeft - srcLeft) * _capWidth / (double)srcW), 0, _capWidth - 1);
        int dstX1 = Math.Clamp((int)Math.Round((cRight - srcLeft) * _capWidth / (double)srcW), dstX0 + 1, _capWidth);
        int dstY0 = Math.Clamp((int)Math.Round((cTop - srcTop) * _capHeight / (double)srcH), 0, _capHeight - 1);
        int dstY1 = Math.Clamp((int)Math.Round((cBottom - srcTop) * _capHeight / (double)srcH), dstY0 + 1, _capHeight);
        int dstW = dstX1 - dstX0;
        int dstH = dstY1 - dstY0;

        bool ok = BehindWindowCapturer.CaptureRectIntoBuffer(
            boxLeft, boxTop, boxW, boxH,
            srcCropX, srcCropY, cW, cH,
            _rawCap, _capWidth,
            dstX0, dstY0, dstW, dstH,
            excludeMenusOnly);

        if (!ok)
        {
            return false;
        }

        // Edge-replicate clamped columns/rows when partially slid off-screen (edge dock mode)
        if (dstX0 > 0 || dstX1 < _capWidth)
        {
            for (int y = dstY0; y < dstY1; y++)
            {
                int row = y * _capWidth;
                if (dstX0 > 0)
                {
                    int srcIdx = (row + dstX0) * 4;
                    for (int x = 0; x < dstX0; x++)
                        Buffer.BlockCopy(_rawCap, srcIdx, _rawCap, (row + x) * 4, 4);
                }
                if (dstX1 < _capWidth)
                {
                    int srcIdx = (row + dstX1 - 1) * 4;
                    for (int x = dstX1; x < _capWidth; x++)
                        Buffer.BlockCopy(_rawCap, srcIdx, _rawCap, (row + x) * 4, 4);
                }
            }
        }
        if (dstY0 > 0 || dstY1 < _capHeight)
        {
            int rowBytes = _capWidth * 4;
            for (int y = 0; y < dstY0; y++)
                Buffer.BlockCopy(_rawCap, dstY0 * rowBytes, _rawCap, y * rowBytes, rowBytes);
            for (int y = dstY1; y < _capHeight; y++)
                Buffer.BlockCopy(_rawCap, (dstY1 - 1) * rowBytes, _rawCap, y * rowBytes, rowBytes);
        }

        long nonZeroCheck = 0;
        for (int i = 0; i < _rawCap.Length; i += 64)
        {
            nonZeroCheck += _rawCap[i] + _rawCap[i + 1] + _rawCap[i + 2];
        }

        if (nonZeroCheck == 0)
        {
            HasLiveDesktopCapture = false;
            return false;
        }

        if (skipIfUnchanged)
        {
            ulong sig = 1469598103934665603UL;
            for (int i = 0; i < _rawCap.Length; i += 12)
            {
                sig = (sig ^ _rawCap[i] ^ ((ulong)_rawCap[i + 1] << 8) ^ ((ulong)_rawCap[i + 2] << 16)) * 1099511628211UL;
            }
            if (HasLiveDesktopCapture && sig == _lastSignature)
                return true;
            _lastSignature = sig;
        }

        HasLiveDesktopCapture = true;
        ProcessCapturedBuffer(themeMode, strongerFrost, dstX0, dstX1);
        return true;
    }

    public void RenderFromCustomBuffer(byte[] bgraCapBuffer, GlassThemeMode themeMode, bool strongerFrost = false)
    {
        Buffer.BlockCopy(bgraCapBuffer, 0, _rawCap, 0, Math.Min(bgraCapBuffer.Length, _rawCap.Length));
        HasLiveDesktopCapture = true;
        ProcessCapturedBuffer(themeMode, strongerFrost);
    }

    public void RenderSyntheticFallback(bool lightTheme, bool strongerFrost = false)
    {
        for (int y = 0; y < _capHeight; y++)
        {
            float t = y / (float)Math.Max(1, _capHeight - 1);
            for (int x = 0; x < _capWidth; x++)
            {
                float u = x / (float)Math.Max(1, _capWidth - 1);
                int i = (y * _capWidth + x) * 4;
                if (lightTheme)
                {
                    _rawCap[i + 0] = (byte)(236 - 18 * u);
                    _rawCap[i + 1] = (byte)(212 - 14 * t);
                    _rawCap[i + 2] = (byte)(186 + 20 * u);
                }
                else
                {
                    _rawCap[i + 0] = (byte)(64 + 22 * u);
                    _rawCap[i + 1] = (byte)(40 + 14 * t);
                    _rawCap[i + 2] = (byte)(26 + 18 * u);
                }
                _rawCap[i + 3] = 255;
            }
        }

        ProcessCapturedBuffer(lightTheme ? GlassThemeMode.Light : GlassThemeMode.Dark, strongerFrost);
    }

    private void ProcessCapturedBuffer(GlassThemeMode themeMode, bool strongerFrost, int validX0 = 0, int validX1 = -1)
    {
        if (validX1 < 0) validX1 = _capWidth;
        int lx0 = Math.Max(Margin + 4, validX0);
        int lx1 = Math.Min(_capWidth - Margin - 4, validX1);
        if (lx1 <= lx0) { lx0 = validX0; lx1 = validX1; }

        double lumaSum = 0;
        int lumaCount = 0;
        for (int y = Margin + 4; y < _capHeight - Margin - 4; y += 4)
        {
            int row = y * _capWidth;
            for (int x = lx0; x < lx1; x += 4)
            {
                int i = (row + x) * 4;
                double l = (0.114 * _rawCap[i] + 0.587 * _rawCap[i + 1] + 0.299 * _rawCap[i + 2]) / 255.0;
                lumaSum += l;
                lumaCount++;
            }
        }
        double measuredLuma = lumaCount > 0 ? lumaSum / lumaCount : 0.5;
        LastAverageLuminance = LastAverageLuminance * 0.60 + measuredLuma * 0.40;

        bool isLightGlass = themeMode switch
        {
            GlassThemeMode.Light => true,
            GlassThemeMode.Dark => false,
            _ => _lastLightGlass ? LastAverageLuminance >= 0.42 : LastAverageLuminance >= 0.54
        };
        _lastLightGlass = isLightGlass;

        // True Liquid Glass: ZERO blur by default (100% pure crystal water refraction from _rawCap!).
        byte[]? softBuf = null;
        if (strongerFrost)
        {
            var tmp = _blurTemp ??= new byte[_capWidth * _capHeight * 4];
            softBuf = _blurred ??= new byte[_capWidth * _capHeight * 4];
            int microR = Math.Max(1, (int)MathF.Round(1.2f * _ps));
            BoxBlurHorizontal(_rawCap, tmp, _capWidth, _capHeight, microR);
            BoxBlurVertical(tmp, softBuf, _capWidth, _capHeight, microR);
        }

        // Pure optical crystal water (zero milky white or muddy slate paint!)
        float L = (float)measuredLuma;
        float veilR, veilG, veilB, baseVeil, satBoost, specStrength;
        if (isLightGlass)
        {
            veilR = 254f; veilG = 255f; veilB = 255f;
            baseVeil = _menuOptics
                ? 0.035f + Math.Clamp(0.40f - L, 0f, 0.40f) * 0.06f
                : 0.015f + Math.Clamp(0.38f - L, 0f, 0.38f) * 0.04f;
            satBoost = _menuOptics ? 1.22f : 1.26f;
            specStrength = 1.05f;
        }
        else
        {
            veilR = 4f; veilG = 6f; veilB = 10f;
            baseVeil = _menuOptics
                ? 0.05f + Math.Clamp(L - 0.35f, 0f, 0.65f) * 0.16f
                : 0.025f + Math.Clamp(L - 0.45f, 0f, 0.55f) * 0.10f;
            satBoost = _menuOptics ? 1.20f : 1.24f;
            specStrength = 0.95f;
        }

        for (int p = 0; p < _lut.Length; p++)
        {
            ref readonly var lp = ref _lut[p];
            int o = p * 4;
            if (lp.Inside == 0 || lp.Alpha == 0)
            {
                _outPixels[o] = 0;
                _outPixels[o + 1] = 0;
                _outPixels[o + 2] = 0;
                _outPixels[o + 3] = 0;
                continue;
            }

            float sharpMix = lp.RimSharpMix;
            float r, g, b;
            if (softBuf == null || sharpMix >= 0.99f)
            {
                r = SampleChannelBilinear(_rawCap, _capWidth, _capHeight, lp.Rx, lp.Ry, 2);
                g = SampleChannelBilinear(_rawCap, _capWidth, _capHeight, lp.Gx, lp.Gy, 1);
                b = SampleChannelBilinear(_rawCap, _capWidth, _capHeight, lp.Bx, lp.By, 0);
            }
            else
            {
                float rSoft = SampleChannelBilinear(softBuf, _capWidth, _capHeight, lp.Rx, lp.Ry, 2);
                float gSoft = SampleChannelBilinear(softBuf, _capWidth, _capHeight, lp.Gx, lp.Gy, 1);
                float bSoft = SampleChannelBilinear(softBuf, _capWidth, _capHeight, lp.Bx, lp.By, 0);
                float rSharp = SampleChannelBilinear(_rawCap, _capWidth, _capHeight, lp.Rx, lp.Ry, 2);
                float gSharp = SampleChannelBilinear(_rawCap, _capWidth, _capHeight, lp.Gx, lp.Gy, 1);
                float bSharp = SampleChannelBilinear(_rawCap, _capWidth, _capHeight, lp.Bx, lp.By, 0);
                r = rSoft + (rSharp - rSoft) * sharpMix;
                g = gSoft + (gSharp - gSoft) * sharpMix;
                b = bSoft + (bSharp - bSoft) * sharpMix;
            }

            // Grazing Fresnel environment reflection along curved meniscus lip (reflects real scene colors, 0 grey fog on black!)
            float fresnelMix = Math.Clamp(lp.Fresnel * 0.42f, 0f, 0.42f);
            if (fresnelMix > 0.005f)
            {
                float rr = SampleChannelBilinear(_rawCap, _capWidth, _capHeight, lp.ReflX, lp.ReflY, 2);
                float rg = SampleChannelBilinear(_rawCap, _capWidth, _capHeight, lp.ReflX, lp.ReflY, 1);
                float rb = SampleChannelBilinear(_rawCap, _capWidth, _capHeight, lp.ReflX, lp.ReflY, 0);
                r += (rr - r) * fresnelMix;
                g += (rg - g) * fresnelMix;
                b += (rb - b) * fresnelMix;
            }

            // Liquid crystal vibrancy boost (richer prism color along curved meniscus)
            float localSat = satBoost + sharpMix * 0.16f;
            float gray = 0.299f * r + 0.587f * g + 0.114f * b;
            r = gray + (r - gray) * localSat;
            g = gray + (g - gray) * localSat;
            b = gray + (b - gray) * localSat;

            // Ultra-clear optical tint (tapers to pure 0% veil on curved glass lip!)
            float localVeil = baseVeil * (1f - sharpMix * 0.85f);
            r = r * (1f - localVeil) + veilR * localVeil;
            g = g * (1f - localVeil) + veilG * localVeil;
            b = b * (1f - localVeil) + veilB * localVeil;

            // Raised sub-lens droplet contact shadow & translucent crystal-sapphire volume glow
            if (lp.SubShadow > 0.002f)
            {
                float shMul = 1f - lp.SubShadow;
                r *= shMul; g *= shMul; b *= shMul;
            }
            if (lp.SubTint > 0.002f)
            {
                float tintMix = lp.SubTint * (isLightGlass ? 0.20f : 0.24f);
                float tr = isLightGlass ? 236f : 38f;
                float tg = isLightGlass ? 246f : 142f;
                float tb = 255f;
                r = r * (1f - tintMix) + tr * tintMix;
                g = g * (1f - tintMix) + tg * tintMix;
                b = b * (1f - tintMix) + tb * tintMix;
            }

            float specAdd = lp.Specular * 255f * specStrength;
            r = Math.Clamp(r + specAdd, 0f, 255f);
            g = Math.Clamp(g + specAdd, 0f, 255f);
            b = Math.Clamp(b + specAdd, 0f, 255f);

            float aNorm = lp.Alpha / 255f;
            _outPixels[o + 0] = (byte)(b * aNorm);
            _outPixels[o + 1] = (byte)(g * aNorm);
            _outPixels[o + 2] = (byte)(r * aNorm);
            _outPixels[o + 3] = lp.Alpha;
        }

        Surface.WritePixels(new Int32Rect(0, 0, Width, Height), _outPixels, Width * 4, 0);
    }

    /// <summary>Quick average luminance (0..1) of a screen rectangle in device pixels, or null on failure.</summary>
    public static double? SampleScreenLuminance(int left, int top, int width, int height)
    {
        const int S = 32;
        IntPtr screenDc = NativeMethods.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return null;
        IntPtr memDc = IntPtr.Zero, bmp = IntPtr.Zero, old = IntPtr.Zero;
        try
        {
            memDc = NativeMethods.CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero) return null;
            var bmi = new NativeMethods.BITMAPINFO
            {
                bmiHeader = new NativeMethods.BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                    biWidth = S,
                    biHeight = -S,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                }
            };
            bmp = NativeMethods.CreateDIBSection(memDc, ref bmi, 0, out IntPtr bits, IntPtr.Zero, 0);
            if (bmp == IntPtr.Zero || bits == IntPtr.Zero) return null;
            old = NativeMethods.SelectObject(memDc, bmp);
            NativeMethods.SetStretchBltMode(memDc, 4);
            NativeMethods.SetBrushOrgEx(memDc, 0, 0, IntPtr.Zero);
            if (!NativeMethods.StretchBlt(memDc, 0, 0, S, S, screenDc, left, top, Math.Max(1, width), Math.Max(1, height), NativeMethods.SRCCOPY))
                return null;
            var buf = new byte[S * S * 4];
            Marshal.Copy(bits, buf, 0, buf.Length);
            double sum = 0; long nz = 0;
            for (int i = 0; i < buf.Length; i += 4)
            {
                sum += (0.114 * buf[i] + 0.587 * buf[i + 1] + 0.299 * buf[i + 2]) / 255.0;
                nz += buf[i] + buf[i + 1] + buf[i + 2];
            }
            if (nz == 0) return null;
            return sum / (S * S);
        }
        catch { return null; }
        finally
        {
            if (memDc != IntPtr.Zero)
            {
                if (old != IntPtr.Zero) NativeMethods.SelectObject(memDc, old);
                if (bmp != IntPtr.Zero) NativeMethods.DeleteObject(bmp);
                NativeMethods.DeleteDC(memDc);
            }
            NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static float SampleChannelBilinear(byte[] buf, int capW, int capH, float x, float y, int ch)
    {
        int x0 = (int)x;
        int y0 = (int)y;
        int x1 = Math.Min(x0 + 1, capW - 1);
        int y1 = Math.Min(y0 + 1, capH - 1);
        float fx = x - x0;
        float fy = y - y0;

        int i00 = (y0 * capW + x0) * 4 + ch;
        int i10 = (y0 * capW + x1) * 4 + ch;
        int i01 = (y1 * capW + x0) * 4 + ch;
        int i11 = (y1 * capW + x1) * 4 + ch;

        float top = buf[i00] + (buf[i10] - buf[i00]) * fx;
        float bot = buf[i01] + (buf[i11] - buf[i01]) * fx;
        return top + (bot - top) * fy;
    }

    private static void BoxBlurHorizontal(byte[] src, byte[] dst, int w, int h, int radius)
    {
        float inv = 1f / (radius * 2 + 1);
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            int sumB = 0, sumG = 0, sumR = 0;

            for (int k = -radius; k <= radius; k++)
            {
                int sx = Math.Clamp(k, 0, w - 1);
                int idx = (row + sx) * 4;
                sumB += src[idx];
                sumG += src[idx + 1];
                sumR += src[idx + 2];
            }

            for (int x = 0; x < w; x++)
            {
                int di = (row + x) * 4;
                dst[di] = (byte)(sumB * inv);
                dst[di + 1] = (byte)(sumG * inv);
                dst[di + 2] = (byte)(sumR * inv);
                dst[di + 3] = 255;

                int oldX = Math.Clamp(x - radius, 0, w - 1);
                int newX = Math.Clamp(x + radius + 1, 0, w - 1);
                int oi = (row + oldX) * 4;
                int ni = (row + newX) * 4;
                sumB += src[ni] - src[oi];
                sumG += src[ni + 1] - src[oi + 1];
                sumR += src[ni + 2] - src[oi + 2];
            }
        }
    }

    private static void BoxBlurVertical(byte[] src, byte[] dst, int w, int h, int radius)
    {
        float inv = 1f / (radius * 2 + 1);
        for (int x = 0; x < w; x++)
        {
            int sumB = 0, sumG = 0, sumR = 0;

            for (int k = -radius; k <= radius; k++)
            {
                int sy = Math.Clamp(k, 0, h - 1);
                int idx = (sy * w + x) * 4;
                sumB += src[idx];
                sumG += src[idx + 1];
                sumR += src[idx + 2];
            }

            for (int y = 0; y < h; y++)
            {
                int di = (y * w + x) * 4;
                dst[di] = (byte)(sumB * inv);
                dst[di + 1] = (byte)(sumG * inv);
                dst[di + 2] = (byte)(sumR * inv);
                dst[di + 3] = 255;

                int oldY = Math.Clamp(y - radius, 0, h - 1);
                int newY = Math.Clamp(y + radius + 1, 0, h - 1);
                int oi = (oldY * w + x) * 4;
                int ni = (newY * w + x) * 4;
                sumB += src[ni] - src[oi];
                sumG += src[ni + 1] - src[oi + 1];
                sumR += src[ni + 2] - src[oi + 2];
            }
        }
    }

    public void Dispose()
    {
        _disposed = true;
    }
}
