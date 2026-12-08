using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace GlassBatteryBar.Services;

public enum PeripheralKind
{
    Keyboard,
    Mouse
}

public sealed record DeviceBatteryInfo(
    PeripheralKind Kind,
    string Name,
    ushort VendorId,
    ushort ProductId,
    int? Percentage,
    bool IsOnline,
    bool IsConnected,
    bool IsCharging,
    DateTime UpdatedAt,
    int? ActiveDpi = null,
    string RawHex = ""
);

public sealed record MouseDpiInfo(
    int ActiveStage,
    int[] Stages,
    byte[] RawD4Packet
);

public sealed record KeyboardLedInfo(
    byte Mode,
    byte Speed,
    byte Brightness,
    byte Flags,
    byte R,
    byte G,
    byte B
);

public sealed class HidBatteryReader : IDisposable
{
    private const ushort VID_YICHIP_RONGYUAN = 0x3151;
    private const ushort PID_MONSGEEK_KBD = 0x5026;
    private const ushort PID_AJAZZ_MOUSE = 0x402D;

    private static readonly HashSet<ushort> KnownDonglePids =
    [
        0x5026, // MonsGeek 2.4G dongle
        0x402D, // AJAZZ 2.4G 8K dongle
        0x5038, // MonsGeek/VGN 2.4G dongle
        0x503A,
        0x503D,
        0x502B,
        0x5006
    ];

    private const uint DIGCF_PRESENT = 0x02;
    private const uint DIGCF_DEVICEINTERFACE = 0x10;
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x01;
    private const uint FILE_SHARE_WRITE = 0x02;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_OVERLAPPED = 0x40000000;

    private readonly object _hidLock = new();
    // Keyboard: rock-solid ADC (no 8K sensor sag), large 4000-8000mAh battery (~5-12 min per 1% in CV phase)
    private readonly BatteryStabilizer _kbdStabilizer = new(
        isMouse: false,
        windowSize: 3,
        minClimbDelta: 2,
        nearFullClimbDelta: 2,
        stallTimeout: TimeSpan.FromMinutes(15.0),
        dischargeSuppressMaxJump: 2);

    // Mouse (AJAZZ AJ179 PRO magnetic dock): 8K sensor ADC sag/rebound on desk,
    // instant +5~10% terminal voltage step when snapped onto 5V magnetic charging dock,
    // followed by -1~3% CC/CV settle while stationary on dock, and instant cursor motion on pickup.
    private readonly BatteryStabilizer _mouseStabilizer = new(
        isMouse: true,
        windowSize: 5,
        minClimbDelta: 3,
        nearFullClimbDelta: 2,
        stallTimeout: TimeSpan.FromMinutes(6.0),
        dischargeSuppressMaxJump: 4);

    // Thread-safe cursor motion tracker so wireless magnetic-dock charging exits in ~125ms on pickup
    // without stealing movement deltas from 500ms PollDevices() or racing across UI/worker threads.
    private readonly object _cursorLock = new();
    private int _lastCursorX;
    private int _lastCursorY;
    private bool _hasCursorPos;
    private DateTime _lastCursorMoveAt = DateTime.MinValue;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    /// <summary>
    /// Non-blocking 125ms pickup check called from UI timer while mouse is in inferred wireless dock charging:
    /// returns true the instant user picks up and moves the mouse (>= 18px), clearing charging in ~0.12s.
    /// </summary>
    public bool TryExitInferredMouseChargingOnPickup()
    {
        if (!_mouseStabilizer.IsInferredCharging) return false;
        var now = DateTime.Now;
        var (movedNow, _) = SampleCursorState(now);
        if (!movedNow) return false;

        if (!Monitor.TryEnter(_hidLock))
        {
            // PollDevices holds _hidLock and will observe _lastCursorMoveAt on its own pass within milliseconds
            return false;
        }
        try
        {
            if (!_mouseStabilizer.IsInferredCharging) return false;
            _mouseStabilizer.ForceExitInferredCharging(now);
            return true;
        }
        finally
        {
            Monitor.Exit(_hidLock);
        }
    }

    private (bool MovedRecently, TimeSpan IdleDuration) SampleCursorState(DateTime now)
    {
        if (!GetCursorPos(out POINT pt))
            return (false, TimeSpan.FromSeconds(10));

        lock (_cursorLock)
        {
            if (!_hasCursorPos)
            {
                _lastCursorX = pt.X;
                _lastCursorY = pt.Y;
                _hasCursorPos = true;
                _lastCursorMoveAt = now;
                return (false, TimeSpan.Zero);
            }

            long dx = (long)pt.X - _lastCursorX;
            long dy = (long)pt.Y - _lastCursorY;

            // Anchor-based deadband: ignore 1-17px desk vibrations without resetting the anchor,
            // so even slow continuous cursor movement (>= 18px total displacement) triggers immediately.
            if (dx * dx + dy * dy >= 18 * 18)
            {
                _lastCursorX = pt.X;
                _lastCursorY = pt.Y;
                _lastCursorMoveAt = now;
            }

            TimeSpan idle = now - _lastCursorMoveAt;
            bool movedRecently = idle < TimeSpan.FromSeconds(1.0);
            return (movedRecently, idle);
        }
    }

    // Passive EP2 interrupt listener for MonsGeek keyboard async 0x88 battery/charging event (05 88 00 00 lvl flags)
    private readonly object _ep2Lock = new();
    private CancellationTokenSource? _ep2Cts;
    private bool? _ep2KbdCharging;
    private int? _ep2KbdLevel;
    private DateTime _ep2KbdUpdatedAt = DateTime.MinValue;

    public event Action? HardwareEventReceived;

    private int? _lastKeyboardPct;
    private int? _lastRawKeyboardPct;
    private int? _lastMousePct;
    private int? _lastRawMousePct;
    private int? _lastMouseActiveDpi;
    private bool _wasKbdOnline;
    private bool _wasKbdSleeping;
    private string _lastKeyboardName = "MonsGeek 2.4G 键盘";
    private string _lastMouseName = "AJAZZ 2.4G 鼠标";

    public void ResetStabilizers()
    {
        lock (_hidLock)
        {
            _kbdStabilizer.Reset();
            _mouseStabilizer.Reset();
            _wasKbdOnline = false;
            _wasKbdSleeping = false;
            _lastRawKeyboardPct = null;
            _lastRawMousePct = null;
        }
    }

    public void SeedCachedPercentages(int? keyboardPct, int? mousePct, bool seedMouseStabilizer = false)
    {
        lock (_hidLock)
        {
            if (keyboardPct is >= 1 and <= 100) _lastKeyboardPct ??= keyboardPct;
            if (mousePct is >= 1 and <= 100)
            {
                _lastMousePct ??= mousePct;
                if (seedMouseStabilizer)
                    _mouseStabilizer.SeedInitialDisplayed(mousePct.Value, DateTime.Now);
            }
        }
    }

    // Cached HID endpoint paths so 500ms fast 0xF7 polling skips expensive SetupDi enumeration
    private List<FoundHidEndpoint> _cachedEndpoints = [];
    private bool _cachedWiredKeyboard;
    private bool _cachedWiredMouse;
    private DateTime _lastUsbScanAt = DateTime.MinValue;

    /// <summary>
    /// Starts a zero-CPU passive async listener on MonsGeek MI_01&amp;COL05 (UP=0xFFFF, U=0x0001)
    /// to capture hardware-authoritative 0x88 battery/charging events (flags bit 1 = charging) if firmware emits them.
    /// </summary>
    public void StartEventListener()
    {
        if (_ep2Cts != null) return;
        _ep2Cts = new CancellationTokenSource();
        var ct = _ep2Cts.Token;
        _ = Task.Run(() => RunKeyboardEp2ListenerAsync(ct), ct);
    }

    public void Dispose()
    {
        try
        {
            _ep2Cts?.Cancel();
            _ep2Cts?.Dispose();
            _ep2Cts = null;
        }
        catch { }
    }

    private async Task RunKeyboardEp2ListenerAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            string? ep2Path = FindKeyboardEp2EventPath();
            if (string.IsNullOrEmpty(ep2Path))
            {
                try { await Task.Delay(5000, ct); } catch { break; }
                continue;
            }

            IntPtr rawHandle = CreateFile(ep2Path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, IntPtr.Zero);
            if (rawHandle == new IntPtr(-1))
            {
                try { await Task.Delay(5000, ct); } catch { break; }
                continue;
            }

            try
            {
                using var safeHandle = new SafeFileHandle(rawHandle, ownsHandle: true);
                using var stream = new FileStream(safeHandle, FileAccess.Read, 32, isAsync: true);
                byte[] buf = new byte[32];
                while (!ct.IsCancellationRequested)
                {
                    int n = await stream.ReadAsync(buf.AsMemory(0, buf.Length), ct);
                    if (n >= 5 && buf[0] == 0x05 && buf[1] == 0x88)
                    {
                        // Supports both custom 2305_v305 EP2 hook (05 88 CA lvl flags) and stock (05 88 00 00 lvl flags)
                        bool customTag = buf[2] == 0xCA;
                        if (customTag || n >= 6)
                        {
                            int lvl = customTag ? buf[3] : buf[4];
                            byte flags = customTag ? buf[4] : buf[5];
                            bool charging = customTag ? (flags & 0x03) != 0 : (flags & 0x02) != 0;
                            lock (_ep2Lock)
                            {
                                if (lvl >= 1 && lvl <= 100) _ep2KbdLevel = lvl;
                                _ep2KbdCharging = charging;
                                _ep2KbdUpdatedAt = DateTime.Now;
                            }
                            HardwareEventReceived?.Invoke();
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                try { await Task.Delay(4000, ct); } catch { break; }
            }
        }
    }

    /// <summary>
    /// Eliminates wireless ADC voltage sag/rebound jitter, rejects single-frame HID glitches,
    /// and combines authoritative hardware charging signals (wired USB-C / EP2 0x88 bit 1)
    /// with zero-false-positive sustained-climb inference for 2.4G dock/wall chargers.
    /// </summary>
    private sealed class BatteryStabilizer
    {
        private readonly bool _isMouse;
        private readonly int _windowSize;
        private readonly int _minClimbDelta;
        private readonly int _nearFullClimbDelta;
        private readonly TimeSpan _stallTimeout;
        private readonly int _dischargeSuppressMaxJump;

        private readonly Queue<int> _window = new();
        private int? _displayed;
        private DateTime _lastDisplayStepAt = DateTime.MinValue;
        private int _downConfirmCount;
        private int _upSyncConfirmCount;
        private int? _pendingSpike;

        private int? _recentTrough;
        private int? _inHandRawTrough;
        private int? _stationaryTrough;
        private DateTime _troughAt = DateTime.MinValue;
        private int _preChargeBase;
        private int _chargePeak;
        private DateTime _chargeEnteredAt = DateTime.MinValue;
        private DateTime _lastChargeExitedAt = DateTime.MinValue;
        private DateTime _lastClimbAt = DateTime.MinValue;
        private volatile bool _inferredCharging;

        public bool IsInferredCharging => _inferredCharging;

        public void SeedInitialDisplayed(int sample, DateTime now)
        {
            if (_displayed.HasValue || sample < 1 || sample > 100) return;
            _displayed = sample;
            _lastDisplayStepAt = now;
            _recentTrough = sample;
            _troughAt = now;
        }

        public void Reset()
        {
            _window.Clear();
            _displayed = null;
            _pendingSpike = null;
            _recentTrough = null;
            _inHandRawTrough = null;
            _stationaryTrough = null;
            _inferredCharging = false;
            _lastChargeExitedAt = DateTime.MinValue;
            _downConfirmCount = 0;
            _upSyncConfirmCount = 0;
        }

        public (int? Percentage, bool IsCharging) SyncImmediate(int sample, bool? hardwareCharging, DateTime now)
        {
            _window.Clear();
            _window.Enqueue(sample);
            _displayed = sample;
            _recentTrough = sample;
            _stationaryTrough = null;
            _troughAt = now;
            _lastDisplayStepAt = now;
            _pendingSpike = null;
            _inferredCharging = false;
            _downConfirmCount = 0;
            _upSyncConfirmCount = 0;
            return (_displayed, hardwareCharging ?? false);
        }

        public void ForceExitInferredCharging(DateTime now)
        {
            _inferredCharging = false;
            _lastChargeExitedAt = now;
            _window.Clear();
            _stationaryTrough = null;
            // Reset trough to in-hand baseline so inflated dock charging voltage is never locked in
            _recentTrough = _inHandRawTrough;
            _troughAt = now;
        }

        public BatteryStabilizer(
            bool isMouse,
            int windowSize,
            int minClimbDelta,
            int nearFullClimbDelta,
            TimeSpan stallTimeout,
            int dischargeSuppressMaxJump)
        {
            _isMouse = isMouse;
            _windowSize = windowSize;
            _minClimbDelta = minClimbDelta;
            _nearFullClimbDelta = nearFullClimbDelta;
            _stallTimeout = stallTimeout;
            _dischargeSuppressMaxJump = dischargeSuppressMaxJump;
        }

        public (int? Percentage, bool IsCharging) Update(
            int? rawSample,
            bool? hardwareCharging,
            DateTime now,
            bool verifiedDoubleRead = false,
            bool mouseMovedRecently = false,
            bool mouseStationary = false,
            bool mouseSettled = false)
        {
            if (!rawSample.HasValue || rawSample.Value < 1 || rawSample.Value > 100)
                return (_displayed, hardwareCharging ?? _inferredCharging);

            int sample = rawSample.Value;

            // Only apply single-frame spike guard to UNVERIFIED readings.
            // A double-verified HID read (two matching 0xF7 reads 50ms apart) is real battery voltage
            // (e.g. magnetic dock 89% -> 97% +8% charging voltage step, or pickup 97% -> 89% drop!).
            if (!verifiedDoubleRead && _displayed.HasValue && Math.Abs(sample - _displayed.Value) > 6)
            {
                if (_pendingSpike.HasValue && Math.Abs(_pendingSpike.Value - sample) <= 3)
                {
                    _pendingSpike = null;
                }
                else
                {
                    _pendingSpike = sample;
                    return (_displayed, hardwareCharging ?? _inferredCharging);
                }
            }
            else
            {
                _pendingSpike = null;
            }

            // Fast magnetic-dock snap entry:
            // Compare strictly against _displayed (NEVER against 8K moving under-load sag _inHandRawTrough,
            // which always rebounds +1~3% on the desk when the user lets go of the mouse!),
            // and skip wireless voltage-step inference when already >= 98% full (0xF7 caps at 100%).
            if (_isMouse && verifiedDoubleRead && _displayed.HasValue && _displayed.Value <= 97 && !hardwareCharging.HasValue && !_inferredCharging && mouseStationary)
            {
                int baseVal = (_lastChargeExitedAt != DateTime.MinValue && _stationaryTrough.HasValue)
                    ? Math.Max(_displayed.Value, _stationaryTrough.Value)
                    : _displayed.Value;
                int fastDelta = baseVal >= 92 ? 3 : 4;

                if (sample >= baseVal + fastDelta)
                {
                    _window.Clear();
                    _window.Enqueue(sample);
                    _stationaryTrough = null;
                    _preChargeBase = baseVal;
                    _inferredCharging = true;
                    _chargeEnteredAt = now;
                    _chargePeak = sample;
                    _lastClimbAt = now;
                    _downConfirmCount = 0;
                    _upSyncConfirmCount = 0;
                    return (_displayed, true);
                }
            }

            _window.Enqueue(sample);
            while (_window.Count > _windowSize) _window.Dequeue();

            int[] sorted = _window.ToArray();
            Array.Sort(sorted);
            int median = sorted[sorted.Length / 2];

            if (!_displayed.HasValue)
            {
                _displayed = median;
                _lastDisplayStepAt = now;
                _recentTrough = median;
                _troughAt = now;
                return (_displayed, hardwareCharging ?? false);
            }

            // Authoritative hardware signal (wired USB-C or EP2 0x88 flags bit 1) overrides heuristic cleanly
            if (hardwareCharging.HasValue)
            {
                _inferredCharging = false;
                _recentTrough = median;
                _troughAt = now;
            }
            else
            {
                if (!_inferredCharging)
                {
                    if (_isMouse)
                    {
                        if (mouseMovedRecently)
                        {
                            _stationaryTrough = null;
                            if (!_inHandRawTrough.HasValue || sample <= _inHandRawTrough.Value || (now - _troughAt) > TimeSpan.FromMinutes(5))
                            {
                                _inHandRawTrough = sample;
                            }
                            if (!_recentTrough.HasValue || sample < _recentTrough.Value)
                            {
                                _recentTrough = sample;
                                _troughAt = now;
                            }
                        }
                        else if (mouseSettled)
                        {
                            // Record stationary baseline ONLY after >=5s idle so 8K sensor load-removal rebound has settled
                            if (!_stationaryTrough.HasValue || median < _stationaryTrough.Value || (now - _troughAt) > TimeSpan.FromMinutes(15))
                            {
                                _stationaryTrough = median;
                                _troughAt = now;
                            }

                            if (_displayed.Value <= 98)
                            {
                                int stepBase = (_lastChargeExitedAt != DateTime.MinValue && _stationaryTrough.HasValue)
                                    ? Math.Max(_displayed.Value, _stationaryTrough.Value)
                                    : _displayed.Value;
                                int dockDelta = stepBase >= 92 ? 3 : 4;
                                bool dockStep = stepBase <= 97 && median >= stepBase + dockDelta;
                                bool postSettleClimb = _stationaryTrough.HasValue
                                    && median >= _stationaryTrough.Value + 2
                                    && median >= _displayed.Value + 2;

                                if (dockStep || postSettleClimb)
                                {
                                    // Never let a freshly recorded elevated dock voltage overwrite the lower pre-charge baseline
                                    _preChargeBase = Math.Min(_displayed.Value, _stationaryTrough ?? _displayed.Value);
                                    _inferredCharging = true;
                                    _chargeEnteredAt = now;
                                    _chargePeak = median;
                                    _lastClimbAt = now;
                                }
                            }
                        }
                    }
                    else
                    {
                        if (!_recentTrough.HasValue || median < _recentTrough.Value || (now - _troughAt) > TimeSpan.FromMinutes(12))
                        {
                            _recentTrough = median;
                            _troughAt = now;
                        }

                        int baseRef = _recentTrough ?? median;
                        int neededClimb = baseRef >= 97 ? _nearFullClimbDelta : _minClimbDelta;

                        // Sleep-wake / reconnect refreshes already call SyncImmediate before Update().
                        // While awake and online on 2.4G, a >=2% upward jump (including +6~15% 5V USB-C plug-in step)
                        // is genuine live charging — never swallow it with SyncImmediate!
                        if (baseRef <= 97 && median >= baseRef + neededClimb)
                        {
                            _preChargeBase = baseRef;
                            _inferredCharging = true;
                            _chargeEnteredAt = now;
                            _chargePeak = median;
                            _lastClimbAt = now;
                        }
                    }
                }
                else
                {
                    // EXIT RULE 1 (Mouse picked up off magnetic dock!):
                    // Moving the mouse immediately exits inferred magnetic-dock charging with zero delay,
                    // while keeping _displayed completely rock-solid (no 92% -> 100% -> 96% bounce!).
                    if (_isMouse && mouseMovedRecently)
                    {
                        _inferredCharging = false;
                        _lastChargeExitedAt = now;
                        _window.Clear();
                        _stationaryTrough = null;
                        _inHandRawTrough = sample <= _preChargeBase + 1 ? sample : _preChargeBase;
                        _recentTrough = _inHandRawTrough;
                        _troughAt = now;
                        _downConfirmCount = 0;
                        return (_displayed, false);
                    }

                    int evalSample = median;
                    if (evalSample > _chargePeak)
                    {
                        _chargePeak = evalSample;
                        _lastClimbAt = now;
                    }

                    // 5s minimum dwell prevents entry/exit threshold chatter; evaluating median resists single-frame ADC dips
                    bool pastMinDwell = (now - _chargeEnteredAt) >= TimeSpan.FromSeconds(5);

                    bool unconfirmedSmallJump = _isMouse
                        && _preChargeBase < 92
                        && _chargePeak <= _preChargeBase + 2
                        && (now - _chargeEnteredAt) > TimeSpan.FromSeconds(100);

                    int dropFloor = (_isMouse && _chargePeak >= _preChargeBase + 3) ? _preChargeBase + 1 : _preChargeBase;
                    int peakDropMargin = _isMouse ? 5 : 3;
                    bool droppedBackToBase = pastMinDwell
                        && (evalSample <= dropFloor || evalSample <= _chargePeak - peakDropMargin);
                    bool maxChargeDurationExceeded = (now - _chargeEnteredAt) > (_isMouse ? TimeSpan.FromMinutes(120) : TimeSpan.FromMinutes(240));
                    bool stalledLong = (now - _lastClimbAt) > _stallTimeout && evalSample < 98
                        && (evalSample <= _displayed.Value + 3 || maxChargeDurationExceeded);
                    bool fullAndIdleTooLong = evalSample >= 98 && _displayed >= evalSample && (now - _lastClimbAt) > TimeSpan.FromMinutes(3);

                    if (unconfirmedSmallJump || droppedBackToBase || stalledLong || fullAndIdleTooLong)
                    {
                        _inferredCharging = false;
                        _lastChargeExitedAt = now;
                        _stationaryTrough = evalSample;
                        _recentTrough = evalSample;
                        _troughAt = now;
                    }
                }
            }

            bool isCharging = hardwareCharging ?? _inferredCharging;
            int cur = _displayed.Value;

            if (isCharging)
            {
                _downConfirmCount = 0;
                _upSyncConfirmCount = 0;
                if (sample > cur && (now - _lastDisplayStepAt) >= (_isMouse ? TimeSpan.FromSeconds(35) : TimeSpan.FromSeconds(30)))
                {
                    _displayed = Math.Min(100, cur + 1);
                    _lastDisplayStepAt = now;
                }
                return (_displayed, true);
            }

            // Never permanently trap _displayed below true SoC after offline/wall charging!
            // For mouse, only upward-resync while actively moving in hand (cannot be on 5V dock) and after 5s post-dock cooldown,
            // so stationary dock voltage inflation or stale post-pickup SRAM never bypasses charging protection.
            int resyncGap = _isMouse ? 7 : 2;
            int resyncPolls = 4;
            bool canUpwardResync = !_isMouse || (mouseMovedRecently && (now - _lastChargeExitedAt) >= TimeSpan.FromSeconds(5));
            if (canUpwardResync && (median >= cur + resyncGap || (!_isMouse && median >= 99 && cur < median)))
            {
                _upSyncConfirmCount++;
                if (_upSyncConfirmCount >= resyncPolls)
                {
                    return SyncImmediate(median, hardwareCharging, now);
                }
            }
            else
            {
                _upSyncConfirmCount = 0;
            }

            if (median < cur)
            {
                _downConfirmCount++;
                if (median <= cur - 6 && _downConfirmCount >= 4)
                {
                    // Large sustained drop (e.g. lifted off 5V dock / unplugged wall charger / stale inflated cache): snap to real open-circuit voltage
                    return SyncImmediate(median, hardwareCharging, now);
                }
                if (_downConfirmCount >= 4 && (now - _lastDisplayStepAt) >= TimeSpan.FromSeconds(15))
                {
                    _displayed = Math.Max(1, cur - 1);
                    _lastDisplayStepAt = now;
                    _downConfirmCount = 0;
                }
            }
            else
            {
                _downConfirmCount = 0;
            }

            return (_displayed, false);
        }
    }

    [DllImport("hid.dll")]
    private static extern void HidD_GetHidGuid(out Guid hidGuid);

    [DllImport("setupapi.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, IntPtr enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(
        IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid,
        uint memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(
        IntPtr deviceInfoSet, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData,
        IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize,
        out uint requiredSize, IntPtr deviceInfoData);

    [DllImport("setupapi.dll")]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr CreateFile(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition,
        uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("hid.dll")]
    private static extern bool HidD_GetAttributes(IntPtr hidDeviceObject, ref HIDD_ATTRIBUTES attributes);

    [DllImport("hid.dll", CharSet = CharSet.Unicode)]
    private static extern bool HidD_GetProductString(IntPtr hidDeviceObject, StringBuilder buffer, uint bufferLength);

    [DllImport("hid.dll")]
    private static extern bool HidD_GetPreparsedData(IntPtr hidDeviceObject, out IntPtr preparsedData);

    [DllImport("hid.dll")]
    private static extern bool HidD_FreePreparsedData(IntPtr preparsedData);

    [DllImport("hid.dll")]
    private static extern int HidP_GetCaps(IntPtr preparsedData, out HIDP_CAPS capabilities);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_SetFeature(IntPtr hidDeviceObject, byte[] lpReportBuffer, uint reportBufferLength);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetFeature(IntPtr hidDeviceObject, byte[] lpReportBuffer, uint reportBufferLength);

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public uint cbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDD_ATTRIBUTES
    {
        public uint Size;
        public ushort VendorID;
        public ushort ProductID;
        public ushort VersionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDP_CAPS
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
        public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    private sealed record FoundHidEndpoint(string Path, ushort Vid, ushort Pid, string ProductName);

    public (DeviceBatteryInfo Keyboard, DeviceBatteryInfo Mouse) PollDevices()
    {
        lock (_hidLock)
        {
            var now = DateTime.Now;
            var (cursorMoved, cursorIdle) = SampleCursorState(now);
            bool mouseStationary = !cursorMoved && cursorIdle >= TimeSpan.FromSeconds(2.0);
            bool mouseSettled = !cursorMoved && cursorIdle >= TimeSpan.FromSeconds(5.0);

            // Re-scan SetupDi USB HID list every 3s (or if cache is empty) so 500ms polling stays ~0% CPU
            if (_cachedEndpoints.Count == 0 || (now - _lastUsbScanAt) >= TimeSpan.FromSeconds(3.0))
            {
                _cachedEndpoints = FindVendorEndpoints();
                (_cachedWiredKeyboard, _cachedWiredMouse) = DetectWiredVid3151Devices();
                _lastUsbScanAt = now;
            }

            var endpoints = _cachedEndpoints;
            bool hasWiredKeyboard = _cachedWiredKeyboard;
            bool hasWiredMouse = _cachedWiredMouse;

            DeviceBatteryInfo? keyboard = null;
            DeviceBatteryInfo? mouse = null;
            bool anyOpenFailed = false;

            foreach (var ep in endpoints)
            {
                IntPtr handle = OpenDevice(ep.Path);
                if (handle == new IntPtr(-1))
                {
                    anyOpenFailed = true;
                    continue;
                }
                try
                {
                    var parsed = QueryRongyuan0xF7(handle, ep, now, hasWiredKeyboard, hasWiredMouse, cursorMoved, mouseStationary, mouseSettled);
                    if (parsed != null)
                    {
                        if (parsed.Kind == PeripheralKind.Keyboard && keyboard == null)
                            keyboard = parsed;
                        else if (parsed.Kind == PeripheralKind.Mouse && mouse == null)
                            mouse = parsed;
                    }
                }
                finally
                {
                    CloseHandle(handle);
                }
            }

            if (anyOpenFailed)
            {
                _lastUsbScanAt = DateTime.MinValue;
            }

            keyboard ??= new DeviceBatteryInfo(
                PeripheralKind.Keyboard, _lastKeyboardName, VID_YICHIP_RONGYUAN, PID_MONSGEEK_KBD,
                _lastKeyboardPct, false, false, hasWiredKeyboard, now);

            mouse ??= new DeviceBatteryInfo(
                PeripheralKind.Mouse, _lastMouseName, VID_YICHIP_RONGYUAN, PID_AJAZZ_MOUSE,
                _lastMousePct, false, false, hasWiredMouse, now, _lastMouseActiveDpi);

            return (keyboard, mouse);
        }
    }

    public MouseDpiInfo? GetMouseDpiInfo()
    {
        lock (_hidLock)
        {
            var ep = FindVendorEndpoints().FirstOrDefault(e => e.Pid == PID_AJAZZ_MOUSE ||
                e.ProductName.Contains("AJAZZ", StringComparison.OrdinalIgnoreCase) ||
                e.ProductName.Contains("Mouse", StringComparison.OrdinalIgnoreCase));
            if (ep == null) return null;

            IntPtr handle = OpenDevice(ep.Path);
            if (handle == new IntPtr(-1)) return null;

            try
            {
                byte[] cmd = new byte[65];
                cmd[0] = 0x00;
                cmd[1] = 0xD4;
                cmd[8] = unchecked((byte)(0xFF - 0xD4));

                byte[]? resp = SendRelayCommand(handle, target: 5, cmd);
                if (resp == null || resp[1] != 0xD4) return null;

                var stageList = new List<int>();
                for (int s = 0; s < 8; s++)
                {
                    int dpi = resp[9 + s * 2] | (resp[10 + s * 2] << 8);
                    if (dpi >= 100 && dpi <= 30000)
                    {
                        stageList.Add(dpi);
                    }
                }

                if (stageList.Count == 0)
                {
                    stageList.AddRange([400, 800, 1200, 1600, 2400, 3200]);
                }

                int active = Math.Clamp((int)resp[3], 0, stageList.Count - 1);
                _lastMouseActiveDpi = stageList[active];
                return new MouseDpiInfo(active, stageList.ToArray(), resp);
            }
            finally
            {
                CloseHandle(handle);
            }
        }
    }

    public bool SetMouseDpiStage(int stageIndex)
    {
        lock (_hidLock)
        {
            var ep = FindVendorEndpoints().FirstOrDefault(e => e.Pid == PID_AJAZZ_MOUSE ||
                e.ProductName.Contains("AJAZZ", StringComparison.OrdinalIgnoreCase) ||
                e.ProductName.Contains("Mouse", StringComparison.OrdinalIgnoreCase));
            if (ep == null) return false;

            IntPtr handle = OpenDevice(ep.Path);
            if (handle == new IntPtr(-1)) return false;

            try
            {
                // Read current full DPI table via 0xD4 first so we never clobber user's stage values or LED colors
                byte[] getCmd = new byte[65];
                getCmd[1] = 0xD4;
                getCmd[8] = unchecked((byte)(0xFF - 0xD4));
                byte[]? cur = SendRelayCommand(handle, target: 5, getCmd);
                if (cur == null || cur[1] != 0xD4) return false;

                byte[] setCmd = (byte[])cur.Clone();
                setCmd[0] = 0x00;
                setCmd[1] = 0x54;
                setCmd[3] = (byte)Math.Clamp(stageIndex, 0, 7);

                int sum = 0;
                for (int k = 1; k <= 7; k++) sum += setCmd[k];
                setCmd[8] = (byte)((0xFF - (sum & 0xFF)) & 0xFF);

                SendRelayCommand(handle, target: 5, setCmd);
                Thread.Sleep(35);

                // Verify active stage updated
                byte[]? verify = SendRelayCommand(handle, target: 5, getCmd);
                if (verify != null && verify[1] == 0xD4)
                {
                    int idx = verify[3];
                    if (idx >= 0 && idx < 8)
                    {
                        int dpi = verify[9 + idx * 2] | (verify[10 + idx * 2] << 8);
                        if (dpi >= 100 && dpi <= 30000) _lastMouseActiveDpi = dpi;
                    }
                    return verify[3] == setCmd[3];
                }

                return true;
            }
            finally
            {
                CloseHandle(handle);
            }
        }
    }

    public KeyboardLedInfo? GetKeyboardLedInfo()
    {
        lock (_hidLock)
        {
            var ep = FindVendorEndpoints().FirstOrDefault(e => e.Pid == PID_MONSGEEK_KBD ||
                e.ProductName.Contains("MonsGeek", StringComparison.OrdinalIgnoreCase) ||
                e.ProductName.Contains("Keyboard", StringComparison.OrdinalIgnoreCase));
            if (ep == null) return null;

            IntPtr handle = OpenDevice(ep.Path);
            if (handle == new IntPtr(-1)) return null;

            try
            {
                byte[] cmd = new byte[65];
                cmd[1] = 0x87; // GET_LEDPARAM
                cmd[8] = unchecked((byte)(0xFF - 0x87));

                byte[]? resp = SendRelayCommand(handle, target: 10, cmd);
                if (resp == null || resp[1] != 0x87) return null;

                return new KeyboardLedInfo(resp[2], resp[3], resp[4], resp[5], resp[6], resp[7], resp[8]);
            }
            finally
            {
                CloseHandle(handle);
            }
        }
    }

    public bool SetKeyboardLed(byte mode, byte speed, byte brightness, byte flags, byte r, byte g, byte b)
    {
        lock (_hidLock)
        {
            var ep = FindVendorEndpoints().FirstOrDefault(e => e.Pid == PID_MONSGEEK_KBD ||
                e.ProductName.Contains("MonsGeek", StringComparison.OrdinalIgnoreCase) ||
                e.ProductName.Contains("Keyboard", StringComparison.OrdinalIgnoreCase));
            if (ep == null) return false;

            IntPtr handle = OpenDevice(ep.Path);
            if (handle == new IntPtr(-1)) return false;

            try
            {
                bool turnOff = mode == 0 || brightness == 0;
                if (turnOff)
                {
                    // Gen2 magnetic boards (e.g. MonsGeek FUN60 PRO, device 2305_v305) dispatch LED modes through a
                    // 1-based ARM tbb jump table (modes 1..22): mode=0 jumps out without clearing the LED framebuffer!
                    // Driving mode=1 (Static) with brightness=0 and fixed RGB (0x08) = (0,0,0) forces the renderer to
                    // actively zero every pixel in the 6x24 framebuffer within ~7.6ms.
                    byte[] offMain = BuildLedPacket(0x07, mode: 1, speed, brightness: 0, flags: 0x08, r: 0, g: 0, b: 0);
                    SendRelayCommand(handle, target: 10, offMain);

                    // Also turn off side/edge light bars (SET_SLEDPARAM 0x08, where mode 0 = Off) for boards that have them
                    byte[] offSide = BuildLedPacket(0x08, mode: 0, speed, brightness: 0, flags: 0x08, r: 0, g: 0, b: 0);
                    SendRelayCommand(handle, target: 10, offSide);
                    return true;
                }

                // Pure 0xFFFFFF transmits as 0xFAFAFA on RongYuan fixed-RGB protocol
                if ((flags & 0x0F) == 0x08 && r == 0xFF && g == 0xFF && b == 0xFF)
                {
                    r = 0xFA; g = 0xFA; b = 0xFA;
                }

                byte[] cmd = BuildLedPacket(0x07, mode, speed, brightness, flags, r, g, b);
                SendRelayCommand(handle, target: 10, cmd);
                if (mode <= 5)
                {
                    byte sideFlags = mode == 3 ? (byte)0x07 : flags;
                    byte[] sideCmd = BuildLedPacket(0x08, mode, speed, brightness, sideFlags, r, g, b);
                    SendRelayCommand(handle, target: 10, sideCmd);
                }
                return true;
            }
            finally
            {
                CloseHandle(handle);
            }
        }
    }

    private static byte[] BuildLedPacket(byte opcode, byte mode, byte speed, byte brightness, byte flags, byte r, byte g, byte b)
    {
        // RongYuan SET_LEDPARAM (0x07) & SET_SLEDPARAM (0x08) use Bit8 checksum at index 9 = 255 - sum(buf[1..8])
        byte[] cmd = new byte[65];
        cmd[0] = 0x00;
        cmd[1] = opcode;
        cmd[2] = mode;
        cmd[3] = speed;
        cmd[4] = brightness;
        cmd[5] = flags;
        cmd[6] = r;
        cmd[7] = g;
        cmd[8] = b;

        int sum = 0;
        for (int k = 1; k <= 8; k++) sum += cmd[k];
        cmd[9] = (byte)((0xFF - (sum & 0xFF)) & 0xFF);
        return cmd;
    }

    private static byte[]? SendRelayCommand(IntPtr handle, byte target, byte[] cmd)
    {
        byte[] fc = new byte[65];
        fc[1] = 0xFC;
        byte[] drain = new byte[65];
        HidD_SetFeature(handle, fc, 65);
        Thread.Sleep(10);
        HidD_GetFeature(handle, drain, 65);

        byte[] f6 = new byte[65];
        f6[1] = 0xF6;
        f6[2] = target; // 10 = keyboard, 5 = mouse
        if (!HidD_SetFeature(handle, f6, 65)) return null;
        Thread.Sleep(12);

        if (!HidD_SetFeature(handle, cmd, 65)) return null;

        byte[] f7 = new byte[65];
        f7[1] = 0xF7;
        f7[8] = 0x08;
        for (int tries = 0; tries < 9; tries++)
        {
            Thread.Sleep(24);
            HidD_SetFeature(handle, f7, 65);
            Thread.Sleep(10);
            byte[] st = new byte[65];
            if (HidD_GetFeature(handle, st, 65) && st[1] != 0)
                break;
        }

        HidD_SetFeature(handle, fc, 65);
        Thread.Sleep(16);
        byte[] resp = new byte[65];
        return HidD_GetFeature(handle, resp, 65) ? resp : null;
    }

    private List<FoundHidEndpoint> FindVendorEndpoints()
    {
        var result = new List<FoundHidEndpoint>();
        HidD_GetHidGuid(out Guid hidGuid);
        IntPtr deviceInfoSet = SetupDiGetClassDevs(ref hidGuid, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (deviceInfoSet == new IntPtr(-1)) return result;

        try
        {
            var ifData = new SP_DEVICE_INTERFACE_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
            for (uint i = 0; SetupDiEnumDeviceInterfaces(deviceInfoSet, IntPtr.Zero, ref hidGuid, i, ref ifData); i++)
            {
                SetupDiGetDeviceInterfaceDetail(deviceInfoSet, ref ifData, IntPtr.Zero, 0, out uint reqSize, IntPtr.Zero);
                if (reqSize == 0) continue;

                IntPtr detailBuf = Marshal.AllocHGlobal((int)reqSize);
                try
                {
                    Marshal.WriteInt32(detailBuf, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetail(deviceInfoSet, ref ifData, detailBuf, reqSize, out _, IntPtr.Zero))
                        continue;

                    string? path = Marshal.PtrToStringAuto(IntPtr.Add(detailBuf, 4));
                    if (string.IsNullOrWhiteSpace(path) || !path.Contains("vid_3151", StringComparison.OrdinalIgnoreCase))
                        continue;

                    IntPtr handle = OpenDevice(path);
                    if (handle == new IntPtr(-1)) continue;

                    try
                    {
                        var attr = new HIDD_ATTRIBUTES { Size = (uint)Marshal.SizeOf<HIDD_ATTRIBUTES>() };
                        if (!HidD_GetAttributes(handle, ref attr) || attr.VendorID != VID_YICHIP_RONGYUAN)
                            continue;

                        if (!HidD_GetPreparsedData(handle, out IntPtr preparsed))
                            continue;

                        HIDP_CAPS caps;
                        try
                        {
                            HidP_GetCaps(preparsed, out caps);
                        }
                        finally
                        {
                            HidD_FreePreparsedData(preparsed);
                        }

                        if (caps.UsagePage != 0xFFFF || caps.FeatureReportByteLength != 65)
                            continue;

                        var prodSb = new StringBuilder(128);
                        HidD_GetProductString(handle, prodSb, 256);
                        result.Add(new FoundHidEndpoint(path, attr.VendorID, attr.ProductID, prodSb.ToString().Trim()));
                    }
                    finally
                    {
                        CloseHandle(handle);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(detailBuf);
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(deviceInfoSet);
        }

        return result;
    }

    private (bool HasWiredKeyboard, bool HasWiredMouse) DetectWiredVid3151Devices()
    {
        bool wiredKbd = false;
        bool wiredMouse = false;

        HidD_GetHidGuid(out Guid hidGuid);
        IntPtr deviceInfoSet = SetupDiGetClassDevs(ref hidGuid, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (deviceInfoSet == new IntPtr(-1)) return (false, false);

        try
        {
            var ifData = new SP_DEVICE_INTERFACE_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
            for (uint i = 0; SetupDiEnumDeviceInterfaces(deviceInfoSet, IntPtr.Zero, ref hidGuid, i, ref ifData); i++)
            {
                SetupDiGetDeviceInterfaceDetail(deviceInfoSet, ref ifData, IntPtr.Zero, 0, out uint reqSize, IntPtr.Zero);
                if (reqSize == 0) continue;

                IntPtr detailBuf = Marshal.AllocHGlobal((int)reqSize);
                try
                {
                    Marshal.WriteInt32(detailBuf, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetail(deviceInfoSet, ref ifData, detailBuf, reqSize, out _, IntPtr.Zero))
                        continue;

                    string? path = Marshal.PtrToStringAuto(IntPtr.Add(detailBuf, 4));
                    if (string.IsNullOrWhiteSpace(path) || !path.Contains("vid_3151", StringComparison.OrdinalIgnoreCase))
                        continue;

                    // Open with access=0 (metadata-only) so even exclusive Windows keyboard/mouse interfaces succeed
                    IntPtr handle = CreateFile(path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                    if (handle == new IntPtr(-1)) continue;

                    try
                    {
                        var attr = new HIDD_ATTRIBUTES { Size = (uint)Marshal.SizeOf<HIDD_ATTRIBUTES>() };
                        if (!HidD_GetAttributes(handle, ref attr) || attr.VendorID != VID_YICHIP_RONGYUAN)
                            continue;

                        if (KnownDonglePids.Contains(attr.ProductID))
                            continue;

                        var prodSb = new StringBuilder(128);
                        HidD_GetProductString(handle, prodSb, 256);
                        string prod = prodSb.ToString().Trim();

                        // Skip wireless/dongle receivers even if their PID isn't in KnownDonglePids
                        if (prod.Contains("2.4G", StringComparison.OrdinalIgnoreCase)
                            || prod.Contains("Wireless", StringComparison.OrdinalIgnoreCase)
                            || prod.Contains("Dongle", StringComparison.OrdinalIgnoreCase)
                            || prod.Contains("Receiver", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (prod.Contains("AJAZZ", StringComparison.OrdinalIgnoreCase)
                            || prod.Contains("Mouse", StringComparison.OrdinalIgnoreCase))
                        {
                            wiredMouse = true;
                        }
                        else if (prod.Contains("MonsGeek", StringComparison.OrdinalIgnoreCase)
                            || prod.Contains("Akko", StringComparison.OrdinalIgnoreCase)
                            || prod.Contains("Keyboard", StringComparison.OrdinalIgnoreCase))
                        {
                            wiredKbd = true;
                        }
                        else if (HidD_GetPreparsedData(handle, out IntPtr preparsed))
                        {
                            try
                            {
                                HidP_GetCaps(preparsed, out HIDP_CAPS caps);
                                if (caps.UsagePage == 0x0001 && caps.Usage == 0x0006) wiredKbd = true;
                                else if (caps.UsagePage == 0x0001 && caps.Usage == 0x0002) wiredMouse = true;
                            }
                            finally
                            {
                                HidD_FreePreparsedData(preparsed);
                            }
                        }
                    }
                    finally
                    {
                        CloseHandle(handle);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(detailBuf);
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(deviceInfoSet);
        }

        return (wiredKbd, wiredMouse);
    }

    private string? FindKeyboardEp2EventPath()
    {
        HidD_GetHidGuid(out Guid hidGuid);
        IntPtr deviceInfoSet = SetupDiGetClassDevs(ref hidGuid, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (deviceInfoSet == new IntPtr(-1)) return null;

        try
        {
            var ifData = new SP_DEVICE_INTERFACE_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
            for (uint i = 0; SetupDiEnumDeviceInterfaces(deviceInfoSet, IntPtr.Zero, ref hidGuid, i, ref ifData); i++)
            {
                SetupDiGetDeviceInterfaceDetail(deviceInfoSet, ref ifData, IntPtr.Zero, 0, out uint reqSize, IntPtr.Zero);
                if (reqSize == 0) continue;

                IntPtr detailBuf = Marshal.AllocHGlobal((int)reqSize);
                try
                {
                    Marshal.WriteInt32(detailBuf, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetail(deviceInfoSet, ref ifData, detailBuf, reqSize, out _, IntPtr.Zero))
                        continue;

                    string? path = Marshal.PtrToStringAuto(IntPtr.Add(detailBuf, 4));
                    if (string.IsNullOrWhiteSpace(path) || !path.Contains("vid_3151&pid_5026", StringComparison.OrdinalIgnoreCase))
                        continue;

                    IntPtr handle = CreateFile(path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                    if (handle == new IntPtr(-1)) continue;
                    try
                    {
                        if (!HidD_GetPreparsedData(handle, out IntPtr preparsed)) continue;
                        try
                        {
                            HidP_GetCaps(preparsed, out HIDP_CAPS caps);
                            if (caps.UsagePage == 0xFFFF && caps.Usage == 0x0001 && caps.InputReportByteLength >= 6)
                                return path;
                        }
                        finally
                        {
                            HidD_FreePreparsedData(preparsed);
                        }
                    }
                    finally
                    {
                        CloseHandle(handle);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(detailBuf);
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(deviceInfoSet);
        }

        return null;
    }

    private static IntPtr OpenDevice(string path)
    {
        return CreateFile(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
    }

    private DeviceBatteryInfo? QueryRongyuan0xF7(
        IntPtr handle, FoundHidEndpoint ep, DateTime now, bool hasWiredKeyboard, bool hasWiredMouse,
        bool mouseMovedRecently, bool mouseStationary, bool mouseSettled)
    {
        byte[] cmd = new byte[65];
        cmd[0] = 0x00;
        cmd[1] = 0xF7;
        cmd[8] = 0x08;

        if (!HidD_SetFeature(handle, cmd, 65))
            return null;

        Thread.Sleep(20);

        byte[] resp = new byte[65];
        resp[0] = 0x00;
        if (!HidD_GetFeature(handle, resp, 65))
            return null;

        string rawHex = BitConverter.ToString(resp, 0, 10);

        bool explicitKeyboard = ep.Pid == PID_MONSGEEK_KBD
            || ep.ProductName.Contains("MonsGeek", StringComparison.OrdinalIgnoreCase)
            || ep.ProductName.Contains("Keyboard", StringComparison.OrdinalIgnoreCase);

        bool explicitMouse = !explicitKeyboard && (
            ep.Pid == PID_AJAZZ_MOUSE
            || ep.ProductName.Contains("AJAZZ", StringComparison.OrdinalIgnoreCase)
            || ep.ProductName.Contains("Mouse", StringComparison.OrdinalIgnoreCase));

        bool isMouse = explicitMouse || (!explicitKeyboard && resp[2] == 0 && resp[3] > 0 && resp[3] <= 100);
        bool isKeyboard = explicitKeyboard || (!isMouse && resp[2] > 0 && resp[2] <= 100);

        if (!isMouse && !isKeyboard)
            return null;

        if (isKeyboard)
        {
            string displayName = string.IsNullOrWhiteSpace(ep.ProductName) ? "MonsGeek 2.4G 键盘" : ep.ProductName;
            _lastKeyboardName = displayName;

            // Confirmed RongYuan/MonsGeek 0xF7 layout (from Windows iot_driver.exe decompilation):
            // resp[1]=has_resp, resp[2]=battery(0-100), resp[4]=idle(1=sleep,0=active), resp[5]=online(1=connected)
            bool validFrame = resp[1] <= 0x01;
            int rawPct = validFrame ? resp[2] : 0;
            bool online = validFrame && resp[5] == 0x01 && rawPct >= 1 && rawPct <= 100;
            bool sleeping = validFrame && resp[4] == 0x01;
            bool wiredCharging = hasWiredKeyboard || !KnownDonglePids.Contains(ep.Pid);

            bool? hwCharging = wiredCharging ? true : null;
            lock (_ep2Lock)
            {
                if (!wiredCharging && _ep2KbdCharging.HasValue && (now - _ep2KbdUpdatedAt) < TimeSpan.FromMinutes(10))
                {
                    hwCharging = _ep2KbdCharging.Value;
                    if (_ep2KbdLevel.HasValue && (rawPct < 1 || rawPct > 100))
                        rawPct = _ep2KbdLevel.Value;
                }
            }

            if (!online)
            {
                if (!_lastKeyboardPct.HasValue && validFrame && rawPct is >= 1 and <= 100)
                    _lastKeyboardPct = rawPct;
                _wasKbdOnline = false;
                return new DeviceBatteryInfo(PeripheralKind.Keyboard, displayName, ep.Vid, ep.Pid, _lastKeyboardPct, false, true, hwCharging ?? false, now, null, rawHex);
            }

            if (sleeping)
            {
                // Dongle 0xF7 SRAM freezes at pre-sleep percentage while keyboard sleeps; wait for awake RF packet before resyncing
                if (!_lastKeyboardPct.HasValue) _lastKeyboardPct = rawPct;
                _wasKbdSleeping = true;
                return new DeviceBatteryInfo(PeripheralKind.Keyboard, displayName, ep.Vid, ep.Pid, _lastKeyboardPct, false, true, hwCharging ?? false, now, null, rawHex);
            }

            bool verifiedKbdRead = false;
            int? prevKbdRaw = _lastRawKeyboardPct;
            if (prevKbdRaw.HasValue && rawPct == prevKbdRaw.Value)
            {
                verifiedKbdRead = true;
            }
            else
            {
                Thread.Sleep(20);
                if (HidD_SetFeature(handle, cmd, 65))
                {
                    Thread.Sleep(20);
                    byte[] resp2 = new byte[65];
                    if (HidD_GetFeature(handle, resp2, 65) && resp2[1] <= 0x01 && resp2[5] == 0x01 && resp2[4] == 0x00 && resp2[2] >= 1 && resp2[2] <= 100)
                    {
                        if (Math.Abs(resp2[2] - rawPct) <= 1)
                        {
                            verifiedKbdRead = true;
                        }
                        rawPct = resp2[2];
                    }
                }
            }
            _lastRawKeyboardPct = rawPct;

            (int? stabilized, bool isCharging) result;
            if (!_wasKbdOnline || _wasKbdSleeping)
            {
                // Keyboard just woke from sleep or reconnected on 2.4G -> sync immediately to fresh RF battery!
                result = _kbdStabilizer.SyncImmediate(rawPct, hwCharging, now);
            }
            else
            {
                result = _kbdStabilizer.Update(rawPct, hwCharging, now, verifiedKbdRead);
            }

            _wasKbdOnline = true;
            _wasKbdSleeping = false;
            if (result.stabilized.HasValue) _lastKeyboardPct = result.stabilized;

            return new DeviceBatteryInfo(PeripheralKind.Keyboard, displayName, ep.Vid, ep.Pid, result.stabilized, true, true, result.isCharging, now, null, rawHex);
        }
        else
        {
            string displayName = string.IsNullOrWhiteSpace(ep.ProductName) ? "AJAZZ 2.4G 鼠标" : ep.ProductName;
            _lastMouseName = displayName;

            // Strict 0xF7 sanity check: resp[1] must be 0x00/0x01, resp[2]==0, resp[4]==1
            bool validFrame = resp[1] <= 0x01 && resp[2] == 0x00;
            int rawPct = validFrame ? resp[3] : 0;
            bool online = validFrame && resp[4] == 0x01 && rawPct >= 1 && rawPct <= 100;
            // Note: AJAZZ 3151:402D leaves resp[5]=0x00 and resp[6]=0x01 statically in both charging & unplugged states;
            // rely strictly on wired USB detection + sustained genuine charge-climb detection (zero false positives!)
            bool wiredCharging = hasWiredMouse || !KnownDonglePids.Contains(ep.Pid);
            bool? hwCharging = wiredCharging ? true : null;

            bool verifiedDoubleRead = false;
            int? prevRaw = _lastRawMousePct;
            if (online)
            {
                if (prevRaw.HasValue && rawPct == prevRaw.Value)
                {
                    // Consecutive 500ms 0xF7 reads already agree -> verified steady reading so fast dock snap works
                    // even when the 5V voltage jump happened during the initial <2s cursor settle window
                    verifiedDoubleRead = true;
                }
                else
                {
                    Thread.Sleep(20);
                    if (HidD_SetFeature(handle, cmd, 65))
                    {
                        Thread.Sleep(20);
                        byte[] resp2 = new byte[65];
                        if (HidD_GetFeature(handle, resp2, 65) && resp2[1] <= 0x01 && resp2[2] == 0x00 && resp2[4] == 0x01 && resp2[3] >= 1 && resp2[3] <= 100)
                        {
                            if (Math.Abs(resp2[3] - rawPct) <= 1)
                            {
                                verifiedDoubleRead = true;
                            }
                            rawPct = resp2[3];
                        }
                    }
                }
                _lastRawMousePct = rawPct;
            }

            var (stabilized, isCharging) = online
                ? _mouseStabilizer.Update(rawPct, hwCharging, now, verifiedDoubleRead, mouseMovedRecently, mouseStationary, mouseSettled)
                : (_lastMousePct, hwCharging ?? false);
            if (stabilized.HasValue) _lastMousePct = stabilized;

            return new DeviceBatteryInfo(PeripheralKind.Mouse, displayName, ep.Vid, ep.Pid, stabilized, online, true, isCharging, now, _lastMouseActiveDpi, rawHex);
        }
    }

    public static void RunSelfCheck()
    {
        static void Check(bool cond, string msg) { if (!cond) throw new InvalidOperationException("SelfCheck failed: " + msg); }
        var t0 = DateTime.Now;

        // 1) 100% full mouse: 8K moving sag (98-99%) -> desk idle rebound (100%) must NEVER infer charging
        var s = new BatteryStabilizer(true, 5, 3, 2, TimeSpan.FromMinutes(6), 4);
        s.Update(100, null, t0, true, false, false, false);
        s.Update(98, null, t0.AddSeconds(1), true, true, false, false);
        s.Update(99, null, t0.AddSeconds(2), true, true, false, false);
        foreach (int dt in new[] { 3, 5, 6, 10, 60 })
            Check(!s.Update(100, null, t0.AddSeconds(dt), true, false, dt >= 5, dt >= 7).IsCharging, $"100% rebound dt={dt}");

        // 2) 85% mouse: 8K moving sag (82%) -> desk idle rebound (86%) must NEVER infer charging
        s.Reset();
        s.Update(85, null, t0, true, false, false, false);
        s.Update(82, null, t0.AddSeconds(1), true, true, false, false);
        foreach (int dt in new[] { 4, 6, 8, 25 })
            Check(!s.Update(86, null, t0.AddSeconds(dt), true, false, true, dt >= 6).IsCharging, $"85% rebound dt={dt}");

        // 3) 85% mouse placed on 5V magnetic dock -> jumps to 91% (+6%) while stationary -> enters charging, exits on pickup
        s.Reset();
        s.Update(85, null, t0, true, false, false, false);
        var dock = s.Update(91, null, t0.AddSeconds(4), true, false, true, false);
        Check(dock.IsCharging && dock.Percentage == 85, "85->91 magnetic dock snap");
        Check(!s.Update(86, null, t0.AddSeconds(10), true, true, false, false).IsCharging, "pickup exit");

        // 4) 96% mouse placed on 5V magnetic dock -> jumps to 100% (+4%) -> enters charging, finishes after 3m full
        s.Reset();
        s.Update(96, null, t0, true, false, false, false);
        Check(s.Update(100, null, t0.AddSeconds(4), true, false, true, false).IsCharging, "96->100 magnetic dock snap");

        // 5) 80% mouse on slow charger: settles at 81%, then climbs to 84% while settled -> enters charging
        s.Reset();
        s.Update(80, null, t0, true, false, false, false);
        for (int i = 0; i < 5; i++) s.Update(81, null, t0.AddSeconds(6 + i), false, false, true, true);
        (int? Percentage, bool IsCharging) slow = default;
        for (int i = 0; i < 5; i++) slow = s.Update(84, null, t0.AddSeconds(30 + i), false, false, true, true);
        Check(slow.IsCharging, "81->84 post-settle climb");

        // 6) 10% mouse placed on 5V dock -> jumps to 55% via mouseSettled dockStep (no prior _stationaryTrough)
        //    must stay stably charging across repeated polls and past the 6m stall timeout while _displayed catches up
        s.Reset();
        s.Update(10, null, t0, true, false, false, false);
        for (int sec = 6; sec <= 420; sec++)
        {
            var r = s.Update(55, null, t0.AddSeconds(sec), false, false, true, true);
            if (sec >= 12) Check(r.IsCharging, $"10->55 dock steady charging sec={sec}");
        }
        Check(!s.Update(25, null, t0.AddSeconds(425), true, true, false, false).IsCharging, "10->55 pickup exit");

        // 7) Single-frame ADC dip during charging must not exit charging (median + 5s dwell); sustained drop exits cleanly
        s.Reset();
        s.Update(10, null, t0, true, false, false, false);
        Check(s.Update(55, null, t0.AddSeconds(4), true, false, true, false).IsCharging, "dip test dock entry");
        for (int i = 5; i <= 15; i++)
            Check(s.Update(55, null, t0.AddSeconds(i), false, false, true, true).IsCharging, $"dip test steady sec={i}");
        Check(s.Update(48, null, t0.AddSeconds(16), true, false, true, true).IsCharging, "single-frame dip ignored");
        Check(s.Update(55, null, t0.AddSeconds(17), true, false, true, true).IsCharging, "recovers after dip");
        (int? Percentage, bool IsCharging) sustainedDrop = default;
        for (int i = 18; i <= 24; i++)
            sustainedDrop = s.Update(48, null, t0.AddSeconds(i), true, false, true, true);
        Check(!sustainedDrop.IsCharging, "sustained -7% drop exits charging");

        // 8) Restart while already on dock with seeded 11% cache must hold 11% and enter charging (never jump to 55%)
        s.Reset();
        s.SeedInitialDisplayed(11, t0);
        for (int sec = 0; sec <= 20; sec++)
        {
            var r = s.Update(55, null, t0.AddSeconds(sec), sec == 0, false, sec >= 3, sec >= 5);
            Check(r.Percentage <= 12, $"seeded dock restart no jump sec={sec} pct={r.Percentage}");
            if (sec >= 8) Check(r.IsCharging, $"seeded dock restart charging sec={sec}");
        }

        // 9) Undocked inflated 73% -> real 15% drops quickly instead of taking 15 minutes at 1%/15s
        s.Reset();
        s.SeedInitialDisplayed(73, t0);
        (int? Percentage, bool IsCharging) undock = default;
        for (int sec = 0; sec <= 12; sec++)
            undock = s.Update(15, null, t0.AddSeconds(sec), sec == 0, true, false, false);
        Check(undock.Percentage == 15 && !undock.IsCharging, $"fast undock drop pct={undock.Percentage}");

        // 10) Post-dock pickup: 5s cooldown blocks stale 55% SRAM while moving; sustained real 45% in hand resyncs after cooldown
        s.Reset();
        s.Update(10, null, t0, true, false, false, false);
        Check(s.Update(55, null, t0.AddSeconds(4), true, false, true, false).IsCharging, "cooldown test dock entry");
        Check(!s.Update(55, null, t0.AddSeconds(10), true, true, false, false).IsCharging, "cooldown test pickup");
        for (int sec = 11; sec <= 14; sec++)
            Check(s.Update(55, null, t0.AddSeconds(sec), true, true, false, false).Percentage == 10, $"cooldown blocks stale SRAM sec={sec}");
        (int? Percentage, bool IsCharging) inHand = default;
        for (int sec = 16; sec <= 26; sec++)
            inHand = s.Update(45, null, t0.AddSeconds(sec), false, true, false, false);
        Check(inHand.Percentage == 45 && !inHand.IsCharging, $"in-hand post-charge resync pct={inHand.Percentage}");

        // 11) Dock jump occurring at t=0.5s (before mouseStationary) must trigger fast snap as soon as mouseStationary hits at t=2s
        s.Reset();
        s.Update(80, null, t0, true, true, false, false);
        Check(!s.Update(86, null, t0.AddSeconds(0.5), true, false, false, false).IsCharging, "early jump waits for stationary");
        Check(!s.Update(86, null, t0.AddSeconds(1.5), true, false, false, false).IsCharging, "still waiting at 1.5s");
        Check(s.Update(86, null, t0.AddSeconds(2.0), true, false, true, false).IsCharging, "fast snap triggers at 2s on steady verified read");

        // 12) High-SoC CV phase: 92% -> 95% (+3%) snaps into charging; 92% moving sag (90%) -> desk idle (93%) does NOT
        s.Reset();
        s.Update(92, null, t0, true, false, false, false);
        s.Update(90, null, t0.AddSeconds(1), true, true, false, false);
        foreach (int dt in new[] { 2, 4, 6, 10 })
            Check(!s.Update(93, null, t0.AddSeconds(dt), true, false, dt >= 2, dt >= 5).IsCharging, $"92% desk rebound dt={dt}");
        Check(s.Update(95, null, t0.AddSeconds(12), true, false, true, true).IsCharging, "92->95 high-SoC dock snap");

        // 13) Zero-initial-jump dock at 90%: settles at 90%, climbs 91% -> 92% -> enters charging at +2% and tolerates 92->91 ADC jitter
        s.Reset();
        s.Update(90, null, t0, true, false, false, false);
        for (int sec = 5; sec <= 10; sec++)
            Check(!s.Update(90, null, t0.AddSeconds(sec), true, false, true, true).IsCharging, $"90% flat sec={sec}");
        for (int sec = 45; sec <= 50; sec++)
            Check(!s.Update(91, null, t0.AddSeconds(sec), true, false, true, true).IsCharging, $"90->91 +1% not yet charging sec={sec}");
        (int? Percentage, bool IsCharging) cvClimb = default;
        for (int sec = 90; sec <= 95; sec++)
            cvClimb = s.Update(92, null, t0.AddSeconds(sec), true, false, true, true);
        Check(cvClimb.IsCharging, "90->92 post-settle +2% climb enters charging");
        Check(s.Update(91, null, t0.AddSeconds(105), true, false, true, true).IsCharging, "92->91 boundary jitter stays charging");
        for (int sec = 106; sec <= 145; sec += 5)
            Check(s.Update(92, null, t0.AddSeconds(sec), true, false, true, true).IsCharging, $"90->92 holds until 93% sec={sec}");
        Check(s.Update(93, null, t0.AddSeconds(150), true, false, true, true).IsCharging, "reaches 93% smoothly");

        // 14) 98% -> 100% post-settle climb enters charging (was blocked above 97%)
        s.Reset();
        s.Update(98, null, t0, true, false, false, false);
        for (int sec = 5; sec <= 10; sec++)
            Check(!s.Update(98, null, t0.AddSeconds(sec), true, false, true, true).IsCharging, $"98% flat sec={sec}");
        (int? Percentage, bool IsCharging) nearFull = default;
        for (int sec = 50; sec <= 55; sec++)
            nearFull = s.Update(100, null, t0.AddSeconds(sec), true, false, true, true);
        Check(nearFull.IsCharging, "98->100 post-settle climb enters charging");

        // 15) Awake 2.4G keyboard plugged into 5V charger: 75% -> 86% (+11%) must enter charging immediately (NOT SyncImmediate!),
        //     stay charging across 10m CV plateau, and exit cleanly when unplugged (86% -> 76%)
        var k = new BatteryStabilizer(false, 3, 2, 2, TimeSpan.FromMinutes(15), 2);
        k.SyncImmediate(75, null, t0);
        k.Update(75, null, t0.AddSeconds(1), true);
        k.Update(86, null, t0.AddSeconds(2), true);
        var kPlug = k.Update(86, null, t0.AddSeconds(2.5), true);
        Check(kPlug.IsCharging && kPlug.Percentage == 75, $"kbd 75->86 plug-in charging pct={kPlug.Percentage}");
        for (int min = 1; min <= 10; min++)
            Check(k.Update(86, null, t0.AddMinutes(min), true).IsCharging, $"kbd steady CV charging min={min}");
        k.Update(76, null, t0.AddMinutes(11), true);
        var kUnplug = k.Update(76, null, t0.AddMinutes(11).AddSeconds(0.5), true);
        Check(!kUnplug.IsCharging, "kbd unplug exits charging");

        // 16) Awake keyboard 97% -> 100% plug-in enters charging (was blocked by median < 99)
        k.Reset();
        k.SyncImmediate(97, null, t0);
        k.Update(100, null, t0.AddSeconds(1), true);
        Check(k.Update(100, null, t0.AddSeconds(1.5), true).IsCharging, "kbd 97->100 plug-in charging");

        // 17) Keyboard 99% -> 100% and 75% -> 76% (+1% jitter) must NEVER false-trigger charging
        k.Reset();
        k.SyncImmediate(99, null, t0);
        for (int i = 1; i <= 5; i++)
            Check(!k.Update(100, null, t0.AddSeconds(i), true).IsCharging, $"kbd 99->100 jitter i={i}");
        k.Reset();
        k.SyncImmediate(75, null, t0);
        for (int i = 1; i <= 5; i++)
            Check(!k.Update(76, null, t0.AddSeconds(i), true).IsCharging, $"kbd 75->76 jitter i={i}");

        // 18) Keyboard unplugged after partial charge (displayed 90%, peak 95% -> drops to 84%): exits charging & fast-recovers to 84%
        k.Reset();
        k.SyncImmediate(85, null, t0);
        k.Update(95, null, t0.AddSeconds(1), true);
        Check(k.Update(95, null, t0.AddSeconds(2), true).IsCharging, "kbd 85->95 charging");
        for (int s1 = 1; s1 <= 6; s1++)
            k.Update(95, null, t0.AddSeconds(35 * s1), true); // _displayed steps up to ~90%
        (int? Percentage, bool IsCharging) kDrop = default;
        for (int i = 0; i < 8; i++)
            kDrop = k.Update(84, null, t0.AddSeconds(220 + i), true);
        Check(!kDrop.IsCharging && kDrop.Percentage == 84, $"kbd unplug fast recovery pct={kDrop.Percentage} chg={kDrop.IsCharging}");
    }
}
