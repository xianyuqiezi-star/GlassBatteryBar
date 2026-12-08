"""
Safe RY5088 (AT32F405) USB HID-DFU flasher & stock-recovery tool for MonsGeek FUN60 PRO (dev_id=2305).
Matches dot-agi/ry5088-flasher proto.rs + device.rs wire format byte-for-byte.
"""
import sys, os, time, struct, ctypes
from ctypes import wintypes

VID = 0x3151
PID_NORMAL = 0x502F
PID_BOOT = 0x502A
UP_NORMAL = 0xFFFF
UP_BOOT = 0xFF01
CHIP_ID = b"AT32F405 8KMKB"
APP_MAX = 70 * 2048  # 0x08005000..0x08027FFF (143,360 bytes)

# Win32 bindings
hid = ctypes.WinDLL("hid.dll", use_last_error=True)
setupapi = ctypes.WinDLL("setupapi.dll", use_last_error=True)
kernel32 = ctypes.WinDLL("kernel32.dll", use_last_error=True)

class GUID(ctypes.Structure):
    _fields_ = [("Data1", wintypes.DWORD), ("Data2", wintypes.WORD),
                ("Data3", wintypes.WORD), ("Data4", ctypes.c_ubyte * 8)]

class SP_DEVICE_INTERFACE_DATA(ctypes.Structure):
    _fields_ = [("cbSize", wintypes.DWORD), ("InterfaceClassGuid", GUID),
                ("Flags", wintypes.DWORD), ("Reserved", ctypes.c_void_p)]

class HIDD_ATTRIBUTES(ctypes.Structure):
    _fields_ = [("Size", wintypes.DWORD), ("VendorID", wintypes.USHORT),
                ("ProductID", wintypes.USHORT), ("VersionNumber", wintypes.USHORT)]

class HIDP_CAPS(ctypes.Structure):
    _fields_ = [
        ("Usage", wintypes.USHORT), ("UsagePage", wintypes.USHORT),
        ("InputReportByteLength", wintypes.USHORT), ("OutputReportByteLength", wintypes.USHORT),
        ("FeatureReportByteLength", wintypes.USHORT), ("Reserved", wintypes.USHORT * 17),
        ("NumberLinkCollectionNodes", wintypes.USHORT), ("NumberInputButtonCaps", wintypes.USHORT),
        ("NumberInputValueCaps", wintypes.USHORT), ("NumberInputDataIndices", wintypes.USHORT),
        ("NumberOutputButtonCaps", wintypes.USHORT), ("NumberOutputValueCaps", wintypes.USHORT),
        ("NumberOutputDataIndices", wintypes.USHORT), ("NumberFeatureButtonCaps", wintypes.USHORT),
        ("NumberFeatureValueCaps", wintypes.USHORT), ("NumberFeatureDataIndices", wintypes.USHORT),
    ]

setupapi.SetupDiGetClassDevsW.restype = ctypes.c_void_p
setupapi.SetupDiGetClassDevsW.argtypes = [ctypes.POINTER(GUID), wintypes.LPCWSTR, wintypes.HWND, wintypes.DWORD]
setupapi.SetupDiEnumDeviceInterfaces.argtypes = [ctypes.c_void_p, ctypes.c_void_p, ctypes.POINTER(GUID), wintypes.DWORD, ctypes.POINTER(SP_DEVICE_INTERFACE_DATA)]
setupapi.SetupDiGetDeviceInterfaceDetailW.argtypes = [ctypes.c_void_p, ctypes.POINTER(SP_DEVICE_INTERFACE_DATA), ctypes.c_void_p, wintypes.DWORD, ctypes.POINTER(wintypes.DWORD), ctypes.c_void_p]
setupapi.SetupDiDestroyDeviceInfoList.argtypes = [ctypes.c_void_p]
kernel32.CreateFileW.restype = ctypes.c_void_p
kernel32.CreateFileW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD, ctypes.c_void_p, wintypes.DWORD, wintypes.DWORD, ctypes.c_void_p]
kernel32.CloseHandle.argtypes = [ctypes.c_void_p]
hid.HidD_GetHidGuid.argtypes = [ctypes.POINTER(GUID)]
hid.HidD_GetAttributes.argtypes = [ctypes.c_void_p, ctypes.POINTER(HIDD_ATTRIBUTES)]
hid.HidD_GetPreparsedData.argtypes = [ctypes.c_void_p, ctypes.POINTER(ctypes.c_void_p)]
hid.HidD_FreePreparsedData.argtypes = [ctypes.c_void_p]
hid.HidP_GetCaps.argtypes = [ctypes.c_void_p, ctypes.POINTER(HIDP_CAPS)]
hid.HidD_SetFeature.argtypes = [ctypes.c_void_p, ctypes.c_void_p, wintypes.DWORD]
hid.HidD_GetFeature.argtypes = [ctypes.c_void_p, ctypes.c_void_p, wintypes.DWORD]

INVALID_HANDLE = ctypes.c_void_p(-1).value

def enum_hid(pid=None, up=None, usage=None):
    g = GUID()
    hid.HidD_GetHidGuid(ctypes.byref(g))
    hset = setupapi.SetupDiGetClassDevsW(ctypes.byref(g), None, None, 0x12)
    if hset == INVALID_HANDLE:
        return []
    found = []
    try:
        idx = 0
        while True:
            ifd = SP_DEVICE_INTERFACE_DATA()
            ifd.cbSize = ctypes.sizeof(SP_DEVICE_INTERFACE_DATA)
            if not setupapi.SetupDiEnumDeviceInterfaces(hset, None, ctypes.byref(g), idx, ctypes.byref(ifd)):
                break
            idx += 1
            req = wintypes.DWORD(0)
            setupapi.SetupDiGetDeviceInterfaceDetailW(hset, ctypes.byref(ifd), None, 0, ctypes.byref(req), None)
            if req.value == 0:
                continue
            buf = ctypes.create_string_buffer(req.value)
            struct.pack_into("<I", buf, 0, 8 if ctypes.sizeof(ctypes.c_void_p) == 8 else 6)
            if not setupapi.SetupDiGetDeviceInterfaceDetailW(hset, ctypes.byref(ifd), buf, req.value, ctypes.byref(req), None):
                continue
            path = ctypes.wstring_at(ctypes.addressof(buf) + 4)
            if "vid_3151" not in path.lower():
                continue
            h = kernel32.CreateFileW(path, 0, 3, None, 3, 0, None)
            if h == INVALID_HANDLE:
                continue
            try:
                attr = HIDD_ATTRIBUTES(Size=ctypes.sizeof(HIDD_ATTRIBUTES))
                if not hid.HidD_GetAttributes(h, ctypes.byref(attr)) or attr.VendorID != VID:
                    continue
                pp = ctypes.c_void_p()
                if not hid.HidD_GetPreparsedData(h, ctypes.byref(pp)):
                    continue
                caps = HIDP_CAPS()
                hid.HidP_GetCaps(pp, ctypes.byref(caps))
                hid.HidD_FreePreparsedData(pp)
                if pid is not None and attr.ProductID != pid:
                    continue
                if up is not None and caps.UsagePage != up:
                    continue
                if usage is not None and caps.Usage != usage:
                    continue
                found.append((path, attr.ProductID, caps.UsagePage, caps.Usage, caps.FeatureReportByteLength))
            finally:
                kernel32.CloseHandle(h)
    finally:
        setupapi.SetupDiDestroyDeviceInfoList(hset)
    return found

def open_rw(path):
    h = kernel32.CreateFileW(path, 0xC0000000, 3, None, 3, 0, None)
    if h == INVALID_HANDLE:
        raise OSError(f"CreateFile failed err={ctypes.get_last_error()} path={path}")
    return h

def send_feat(h, payload64):
    assert len(payload64) == 64
    buf = ctypes.create_string_buffer(b"\x00" + bytes(payload64), 65)
    if not hid.HidD_SetFeature(h, buf, 65):
        raise OSError(f"HidD_SetFeature failed err={ctypes.get_last_error()}")

def get_feat(h):
    buf = ctypes.create_string_buffer(65)
    buf[0] = b"\x00"
    if not hid.HidD_GetFeature(h, buf, 65):
        return None
    return bytes(buf.raw)

def hdr_bit7(data):
    r = bytearray(64)
    r[:min(7, len(data))] = data[:7]
    r[7] = (0xFF - (sum(r[:7]) & 0xFF)) & 0xFF
    return bytes(r)

def validate_slice(img):
    if len(img) > APP_MAX:
        raise ValueError(f"Image too large: {len(img)} > {APP_MAX}")
    if img[:len(CHIP_ID)] != CHIP_ID:
        raise ValueError(f"Invalid chip-ID header: {img[:16]!r}")
    sp, rv = struct.unpack_from("<II", img, 0x200)
    if not (0x20000000 <= sp <= 0x20020000):
        raise ValueError(f"Invalid initial SP: 0x{sp:08X}")
    if (rv & 1) != 1 or not (0x08005200 <= (rv & ~1) < 0x08028000):
        raise ValueError(f"Invalid reset vector: 0x{rv:08X}")
    pad = (64 - (len(img) % 64)) % 64
    padded = img + (b"\xFF" * pad)
    sum24 = sum(padded) & 0xFFFFFF
    return padded, len(padded) // 64, sum24

def read_infor_normal():
    devs = enum_hid(pid=PID_NORMAL, up=UP_NORMAL, usage=2)
    if not devs:
        return None
    h = open_rw(devs[0][0])
    try:
        send_feat(h, hdr_bit7(b"\x8F"))
        time.sleep(0.05)
        r = get_feat(h)
        if not r:
            return None
        p = r[1:] if r[0] == 0 and r[1] == 0x8F else r
        if p[0] != 0x8F:
            return None
        dev_id = p[1] | (p[2] << 8)
        ver = f"v{p[8]}{p[7]:02d}"
        return (devs[0][0], dev_id, ver, p[:12].hex())
    finally:
        kernel32.CloseHandle(h)

def cmd_detect():
    all_devs = enum_hid()
    print(f"Found {len(all_devs)} VID=3151 HID interfaces:")
    for path, pid, up, u, fl in all_devs:
        if pid in (PID_NORMAL, PID_BOOT):
            print(f"  PID=0x{pid:04X} UP=0x{up:04X} U=0x{u:04X} Feat={fl}")
    info = read_infor_normal()
    if info:
        print(f"NORMAL KEYBOARD (3151:{PID_NORMAL:04X}): dev_id={info[1]} ver={info[2]} raw={info[3]}")
    boot = enum_hid(pid=PID_BOOT, up=UP_BOOT)
    if boot:
        print(f"BOOTLOADER MODE (3151:502A): READY ({boot[0][0]})")
    if not info and not boot:
        print(f"NO wired keyboard (3151:{PID_NORMAL:04X}) or bootloader (3151:502A) detected. Plug keyboard in via USB-C cable (wired mode).")

def cmd_flash(bin_path, expected_dev_id=2305):
    raw = open(bin_path, "rb").read()
    padded, chunks, sum24 = validate_slice(raw)
    print(f"Validated image: {bin_path} ({len(padded)} B, {chunks} chunks, sum24=0x{sum24:06X})")

    boot = enum_hid(pid=PID_BOOT, up=UP_BOOT)
    if not boot:
        info = read_infor_normal()
        if not info:
            raise RuntimeError(f"No wired keyboard (3151:{PID_NORMAL:04X}) or bootloader (3151:502A) found!")
        path, dev_id, ver, _ = info
        print(f"Detected normal keyboard: dev_id={dev_id} ver={ver}")
        if dev_id != expected_dev_id:
            raise RuntimeError(f"SAFETY ABORT: expected dev_id={expected_dev_id}, got {dev_id}!")
        print("Entering bootloader (ISP_PREPARE + ENTER_BOOTLOADER)...")
        h = open_rw(path)
        try:
            send_feat(h, hdr_bit7(b"\xC5\x3A"))
            time.sleep(0.10)
            try:
                send_feat(h, hdr_bit7(b"\x7F\x55\xAA\x55\xAA"))
            except OSError:
                pass  # expected on immediate USB reset
        finally:
            kernel32.CloseHandle(h)

        t0 = time.time()
        while time.time() - t0 < 20.0:
            time.sleep(0.5)
            boot = enum_hid(pid=PID_BOOT, up=UP_BOOT)
            if boot:
                break
        if not boot:
            raise RuntimeError("Did not re-enumerate to bootloader (3151:502A) within 20s!")
        print(f"Bootloader 3151:502A ready after {time.time()-t0:.1f}s!")

    time.sleep(0.3)
    hb = open_rw(boot[0][0])
    try:
        start_f = bytearray(64)
        start_f[0] = 0xBA; start_f[1] = 0xC0
        start_f[2] = chunks & 0xFF; start_f[3] = (chunks >> 8) & 0xFF
        sz = len(padded)
        start_f[4] = sz & 0xFF; start_f[5] = (sz >> 8) & 0xFF; start_f[6] = (sz >> 16) & 0xFF
        print("Sending FW_TRANSFER_START...")
        send_feat(hb, bytes(start_f))
        for _ in range(40):
            time.sleep(0.05)
            st_ack = get_feat(hb)
            if st_ack:
                sp = st_ack[1:] if st_ack[0] == 0 and st_ack[1] == 0xAB else st_ack
                if sp[0] == 0xAB and sp[1] == 0xC0:
                    print(f"Bootloader START ACK: {sp[:8].hex()}")
                    break

        t0 = time.time()
        for i in range(chunks):
            ch = padded[i*64:(i+1)*64]
            send_feat(hb, ch)
            if (i + 1) % 300 == 0 or i + 1 == chunks:
                print(f"  Programmed {i+1}/{chunks} chunks ({(i+1)*100//chunks}%)")
            time.sleep(0.002)
        time.sleep(0.05)

        comp_f = bytearray(64)
        comp_f[0] = 0xBA; comp_f[1] = 0xC2
        comp_f[2] = chunks & 0xFF; comp_f[3] = (chunks >> 8) & 0xFF
        comp_f[4] = sum24 & 0xFF; comp_f[5] = (sum24 >> 8) & 0xFF; comp_f[6] = (sum24 >> 16) & 0xFF
        print(f"Sending FW_TRANSFER_COMPLETE (sum24=0x{sum24:06X}, elapsed={time.time()-t0:.1f}s)...")
        send_feat(hb, bytes(comp_f))
        time.sleep(0.08)
        ack = get_feat(hb)
        if ack:
            p = ack[1:] if ack[0] == 0 and ack[1] == 0xAB else ack
            print(f"Bootloader ACK: {p[:10].hex()} (status=0x{p[4]:02X})")
            if p[0] == 0xAB and p[4] == 0xAA:
                raise RuntimeError("Bootloader returned FAIL (0xAA) — device remains safely in bootloader; retry flash!")
        else:
            print("Bootloader reset immediately after COMPLETE (normal on success)!")
    finally:
        kernel32.CloseHandle(hb)

    print(f"Waiting for keyboard to reboot into normal mode (3151:{PID_NORMAL:04X})...")
    t0 = time.time()
    while time.time() - t0 < 20.0:
        time.sleep(0.5)
        info = read_infor_normal()
        if info:
            print(f"SUCCESS! Keyboard rebooted in {time.time()-t0:.1f}s: dev_id={info[1]} ver={info[2]}")
            return
    raise RuntimeError(f"Keyboard did not re-enumerate to 3151:{PID_NORMAL:04X} within 20s!")

if __name__ == "__main__":
    if len(sys.argv) < 2 or sys.argv[1] == "--detect":
        cmd_detect()
    elif sys.argv[1] == "--verify":
        for p in sys.argv[2:]:
            padded, cc, s24 = validate_slice(open(p, "rb").read())
            print(f"VERIFY OK: {os.path.basename(p)} len={len(padded)} chunks={cc} sum24=0x{s24:06X}")
    elif sys.argv[1] == "--flash" and len(sys.argv) == 3:
        cmd_flash(sys.argv[2])
    else:
        print("Usage: ry_flash.py [--detect | --verify <bin>... | --flash <bin>]")
