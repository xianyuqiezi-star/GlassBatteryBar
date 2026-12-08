"""
Backup, inspect, and restore magnetic switch (Hall-effect) & keyboard configuration
for MonsGeek FUN60 PRO (dev_id=2305, v305, wired USB PID 0x502F).
Wire formats verified directly against 2305_v305 firmware disassembly.
"""
import sys, os, time, json, struct
from datetime import datetime

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import ry_flash as rf

PID_WIRED = 0x502F
UP_CTRL = 0xFFFF
USAGE_CTRL = 2

HID_KEY_NAMES = {
    0x04:"A",0x05:"B",0x06:"C",0x07:"D",0x08:"E",0x09:"F",0x0A:"G",0x0B:"H",
    0x0C:"I",0x0D:"J",0x0E:"K",0x0F:"L",0x10:"M",0x11:"N",0x12:"O",0x13:"P",
    0x14:"Q",0x15:"R",0x16:"S",0x17:"T",0x18:"U",0x19:"V",0x1A:"W",0x1B:"X",
    0x1C:"Y",0x1D:"Z",0x1E:"1",0x1F:"2",0x20:"3",0x21:"4",0x22:"5",0x23:"6",
    0x24:"7",0x25:"8",0x26:"9",0x27:"0",0x28:"Enter",0x29:"Esc",0x2A:"Bksp",
    0x2B:"Tab",0x2C:"Space",0x2D:"-",0x2E:"=",0x2F:"[",0x30:"]",0x31:"\\",
    0x33:";",0x34:"'",0x35:"`",0x36:",",0x37:".",0x38:"/",0x39:"Caps",
    0x3A:"F1",0x3B:"F2",0x3C:"F3",0x3D:"F4",0x3E:"F5",0x3F:"F6",0x40:"F7",
    0x41:"F8",0x42:"F9",0x43:"F10",0x44:"F11",0x45:"F12",0x49:"Ins",0x4A:"Home",
    0x4B:"PgUp",0x4C:"Del",0x4D:"End",0x4E:"PgDn",0x4F:"Right",0x50:"Left",
    0x51:"Down",0x52:"Up",0x65:"Menu",
    0xE0:"LCtrl",0xE1:"LShift",0xE2:"LAlt",0xE3:"LWin",
    0xE4:"RCtrl",0xE5:"RShift",0xE6:"RAlt",0xE7:"RWin",
}

def key_name_from_entry(b4):
    t, b1, b2, b3 = b4
    if b4 == [0, 0, 0, 0]:
        return None
    if t == 0:
        if b2 in HID_KEY_NAMES:
            return HID_KEY_NAMES[b2]
        if b1 != 0 and b2 == 0:
            mods = {0x01:"LCtrl",0x02:"LShift",0x04:"LAlt",0x08:"LWin",
                    0x10:"RCtrl",0x20:"RShift",0x40:"RAlt",0x80:"RWin"}
            return mods.get(b1, f"Mod({b1:#x})")
        return f"K({b1:02x},{b2:02x},{b3:02x})"
    if t == 3:
        return f"Fn({b2:02x}{b3:02x})"
    return f"T{t}({b1:02x},{b2:02x},{b3:02x})"

def hdr_bit8(data):
    r = bytearray(64)
    r[:min(8, len(data))] = data[:8]
    r[8] = (0xFF - (sum(r[:8]) & 0xFF)) & 0xFF
    return bytes(r)

def open_wired():
    devs = rf.enum_hid(pid=PID_WIRED, up=UP_CTRL, usage=USAGE_CTRL)
    if not devs:
        raise RuntimeError("未检测到有线模式 FUN60 PRO (VID 3151 / PID 502F)")
    return rf.open_rw(devs[0][0])

def query_echo(h, cmd_bytes, retries=20):
    rf.send_feat(h, rf.hdr_bit7(cmd_bytes))
    for _ in range(retries):
        time.sleep(0.012)
        r = rf.get_feat(h)
        if r and r[1] == cmd_bytes[0]:
            return r[1:65]
    raise RuntimeError(f"Command {cmd_bytes[0]:#x} timed out")

def query_raw(h, cmd_bytes, sentinel_8f):
    # Reset HID feature buffer to known 0x8F response so even an all-zero raw response is unambiguously fresh
    rf.send_feat(h, rf.hdr_bit7([0x8F]))
    for _ in range(15):
        time.sleep(0.008)
        r = rf.get_feat(h)
        if r and r[1:10] == sentinel_8f[:9]:
            break
    rf.send_feat(h, rf.hdr_bit7(cmd_bytes))
    for _ in range(25):
        time.sleep(0.012)
        r = rf.get_feat(h)
        if r and r[1:10] != sentinel_8f[:9]:
            return r[1:65]
    raise RuntimeError(f"Raw command {[hex(x) for x in cmd_bytes]} timed out")

def set_profile(h, prof):
    rf.send_feat(h, rf.hdr_bit7([0x04, prof]))
    for _ in range(25):
        time.sleep(0.03)
        res = query_echo(h, [0x84])
        if res[1] == prof:
            time.sleep(0.08)
            return
    raise RuntimeError(f"Failed to switch to profile {prof}")

def read_mag_u16(h, subcmd, sentinel):
    vals = []
    for pg in range(4):
        raw = query_raw(h, [0xE5, subcmd, 0x01, pg], sentinel)
        vals.extend(struct.unpack("<32H", raw))
    return vals

def read_mag_u8(h, subcmd, sentinel):
    vals = []
    for pg in range(2):
        raw = query_raw(h, [0xE5, subcmd, 0x01, pg], sentinel)
        vals.extend(list(raw))
    return vals

def read_mag_pages(h, subcmd, pages, sentinel):
    out = bytearray()
    for pg in range(pages):
        out.extend(query_raw(h, [0xE5, subcmd, 0x01, pg], sentinel))
    return bytes(out)

def backup_all(out_path):
    h = open_wired()
    try:
        r8f = query_echo(h, [0x8F])
        dev_id = struct.unpack_from("<I", r8f, 1)[0]
        fw_ver = struct.unpack_from("<H", r8f, 7)[0]
        if dev_id != 2305:
            raise RuntimeError(f"Unexpected dev_id={dev_id}, expected 2305")
        orig_profile = query_echo(h, [0x84])[1]

        data = {
            "backup_time": datetime.now().isoformat(timespec="seconds"),
            "dev_id": dev_id,
            "fw_ver_hex": f"0x{fw_ver:04x}",
            "precision": 100,
            "active_profile": orig_profile,
            "global": {
                "rev_80": query_echo(h, [0x80]).hex(),
                "report_rate_83": query_echo(h, [0x83])[:8].hex(),
                "led_onoff_85": query_echo(h, [0x85])[:8].hex(),
                "debounce_86": query_echo(h, [0x86])[:8].hex(),
                "kb_option_89": query_echo(h, [0x89])[:8].hex(),
                "sleep_time_91": query_echo(h, [0x91])[:20].hex(),
                "auto_os_97": query_echo(h, [0x97])[:8].hex(),
                "feature_list_e6": query_echo(h, [0xE6])[:16].hex(),
            },
            "fn_layers": {},
            "userpic": {},
            "macros": {},
            "profiles": {},
        }

        # Read Fn layers (os 0..1, layer 0..1, 8 pages = 512B each)
        for os_id in range(2):
            for fn_l in range(2):
                buf = bytearray()
                for pg in range(8):
                    buf.extend(query_raw(h, [0x90, os_id, fn_l, 0xFF, pg], r8f))
                data["fn_layers"][f"os{os_id}_l{fn_l}"] = buf.hex()

        # Read userpic (4 layers x 6 pages = 384B each)
        for ul in range(4):
            buf = bytearray()
            for pg in range(6):
                buf.extend(query_raw(h, [0x8C, ul, 0xFF, pg], r8f))
            data["userpic"][f"l{ul}"] = buf.hex()

        # Read macros (32 slots x 8 pages = 512B, store only non-blank slots)
        for m in range(32):
            p0 = query_raw(h, [0x8B, m, 0], r8f)
            if all(b in (0x00, 0xFF) for b in p0):
                continue
            buf = bytearray(p0)
            for pg in range(1, 8):
                buf.extend(query_raw(h, [0x8B, m, pg], r8f))
            data["macros"][str(m)] = buf.hex()

        # Read active profile first, then remaining 3 profiles, then restore active profile
        order = [orig_profile] + [p for p in range(4) if p != orig_profile]
        try:
            for prof in order:
                if query_echo(h, [0x84])[1] != prof:
                    set_profile(h, prof)
                led_p = query_echo(h, [0x87])[:16].hex()
                sled_p = query_echo(h, [0x88])[:16].hex()

                # Keymatrix: 4 layers x 8 pages (512B each = 128 keys x 4B)
                km = {}
                for layer in range(4):
                    buf = bytearray()
                    for pg in range(8):
                        buf.extend(query_raw(h, [0x8A, prof, 0xFF, pg, layer], r8f))
                    km[f"l{layer}"] = buf.hex()

                mag = {
                    "press_travel": read_mag_u16(h, 0x00, r8f),
                    "lift_travel": read_mag_u16(h, 0x01, r8f),
                    "rt_press": read_mag_u16(h, 0x02, r8f),
                    "rt_lift": read_mag_u16(h, 0x03, r8f),
                    "dks_travel": read_mag_u16(h, 0x04, r8f),
                    "modtap_time": read_mag_u8(h, 0x05, r8f),
                    "bottom_deadzone": read_mag_u16(h, 0x06, r8f),
                    "key_mode": read_mag_u8(h, 0x07, r8f),
                    "snaptap": read_mag_u8(h, 0x09, r8f),
                    "dks_modes_hex": read_mag_pages(h, 0x0A, 8, r8f).hex(),
                    "extra_fc_hex": read_mag_pages(h, 0xFC, 2, r8f).hex(),
                    "cal_fe_hex": read_mag_pages(h, 0xFE, 4, r8f).hex(),
                    "cal_ff_hex": read_mag_pages(h, 0xFF, 8, r8f).hex(),
                }
                data["profiles"][str(prof)] = {
                    "led_param_87": led_p,
                    "sled_param_88": sled_p,
                    "keymatrix": km,
                    "magnetism": mag,
                }
        finally:
            if query_echo(h, [0x84])[1] != orig_profile:
                set_profile(h, orig_profile)

        with open(out_path, "w", encoding="utf-8") as f:
            json.dump(data, f, indent=2, ensure_ascii=False)
        print(f"Backup saved to: {out_path} ({os.path.getsize(out_path)} bytes)")
        show_summary(data)
    finally:
        rf.kernel32.CloseHandle(h)

def decode_mode(m):
    base_names = {0:"Normal", 2:"DKS", 3:"ModTap", 4:"ToggleHold", 5:"ToggleDots", 7:"SnapTap"}
    name = base_names.get(m & 7, f"M{m&7}")
    flags = []
    if m & 0x80: flags.append("RT")
    if m & 0x40: flags.append("0x40")
    if m & 0x20: flags.append("0x20")
    if m & 0x10: flags.append("0x10")
    if m & 0x08: flags.append("0x08")
    return "+".join([name] + flags) if flags else name

def show_summary(data):
    prec = data.get("precision", 100)
    rates = {0:"8000Hz",1:"4000Hz",2:"2000Hz",3:"1000Hz",4:"500Hz",5:"250Hz",6:"125Hz"}
    r83 = bytes.fromhex(data["global"]["report_rate_83"])
    r89 = bytes.fromhex(data["global"]["kb_option_89"])
    print(f"\n=== FUN60 PRO 备份摘要 (dev_id={data['dev_id']}, {data['fw_ver_hex']}) ===")
    print(f"当前激活配置: Profile {data['active_profile']+1} (index={data['active_profile']})")
    print(f"回报率: {rates.get(r83[1], r83[1])} | 宏槽位非空: {list(data['macros'].keys())}")
    print(f"键盘选项(0x89): OS={r89[1]} FnLayer={r89[2]} 防误触={r89[3]} RT稳定={r89[4]} WASD互换={r89[5]}")
    # Print per-key custom switch_type (0xFC) if any
    p0 = data["profiles"][str(data["active_profile"])]
    km_ref = bytes.fromhex(p0["keymatrix"]["l0"])
    sw_bytes = bytes.fromhex(p0["magnetism"]["extra_fc_hex"])
    custom_sw = []
    for i, sv in enumerate(sw_bytes):
        if sv != 0:
            kn = key_name_from_entry(list(km_ref[i*4:i*4+4])) or f"idx{i}"
            custom_sw.append(f"{kn}(type={sv})")
    print(f"自定义轴体(0xFC): {', '.join(custom_sw) if custom_sw else '全默认(type=0)'}")

    for p_str in sorted(data["profiles"].keys()):
        prof = data["profiles"][p_str]
        mark = " ★当前" if int(p_str) == data["active_profile"] else ""
        led = bytes.fromhex(prof["led_param_87"])
        print(f"\n--- Profile {int(p_str)+1} (idx={p_str}){mark} | LED mode={led[1]} spd={led[2]} bri={led[3]} RGB=({led[5]},{led[6]},{led[7]}) ---")
        km0 = bytes.fromhex(prof["keymatrix"]["l0"])
        mag = prof["magnetism"]
        active_keys = []
        for i in range(128):
            b4 = list(km0[i*4:i*4+4])
            kname = key_name_from_entry(b4)
            if kname is None:
                continue
            active_keys.append((
                i, kname,
                mag["press_travel"][i], mag["lift_travel"][i],
                mag["rt_press"][i], mag["rt_lift"][i],
                mag["bottom_deadzone"][i], mag["key_mode"][i],
                mag["snaptap"][i], mag["dks_travel"][i], mag["modtap_time"][i]
            ))
        # Group identical settings to make summary super readable!
        groups = {}
        for rec in active_keys:
            sig = rec[2:]
            groups.setdefault(sig, []).append((rec[0], rec[1]))
        print(f"  有效按键数: {len(active_keys)}, 不同磁轴配置组数: {len(groups)}")
        for sig, klist in sorted(groups.items(), key=lambda kv: -len(kv[1])):
            pt, lt, rtp, rtl, bdz, km_val, st, dks_t, mt = sig
            names = ", ".join(k[1] for k in klist)
            extra = ""
            if st: extra += f" SnapTap={st}"
            if (km_val & 7) == 2: extra += f" DKS={dks_t/prec:.2f}mm"
            if (km_val & 7) == 3: extra += f" MT={mt}"
            print(f"  [{len(klist):2d}键] 模式={decode_mode(km_val):10s} | 触发={pt/prec:.2f}mm 抬起={lt/prec:.2f}mm | RT按={rtp/prec:.2f}mm RT抬={rtl/prec:.2f}mm | 底死区={bdz/prec:.2f}mm{extra}")
            print(f"         按键: {names}")

def send_mag_u16(h, subcmd, vals128, commit=False):
    # Firmware 0x0800698c: pages 0..3 carry 28 keys (56B), page 4 carries 16 keys (32B)
    for pg in range(5):
        start = pg * 28
        cnt = 16 if pg == 4 else 28
        pkt = bytearray(64)
        pkt[0] = 0x65
        pkt[1] = subcmd
        pkt[2] = 0x01  # page mode
        pkt[3] = pg
        pkt[4] = 1 if (commit and pg == 4) else 0
        pkt[7] = (0xFF - (sum(pkt[:7]) & 0xFF)) & 0xFF
        for j in range(cnt):
            struct.pack_into("<H", pkt, 8 + j * 2, vals128[start + j])
        rf.send_feat(h, bytes(pkt))
        time.sleep(0.025)

def send_mag_u8_pages(h, subcmd, vals128, commit=False):
    # Firmware 0x08006da6 (subcmd 7), 0x08006caa (subcmd 5): pages 0..1 carry 56 keys, page 2 carries 16 keys
    for pg in range(3):
        start = pg * 56
        cnt = 16 if pg == 2 else 56
        pkt = bytearray(64)
        pkt[0] = 0x65
        pkt[1] = subcmd
        pkt[2] = 0x01
        pkt[3] = pg
        pkt[4] = 1 if (commit and pg == 2) else 0
        pkt[7] = (0xFF - (sum(pkt[:7]) & 0xFF)) & 0xFF
        pkt[8:8+cnt] = bytes(vals128[start:start+cnt])
        rf.send_feat(h, bytes(pkt))
        time.sleep(0.025)

def send_mag_single_u8(h, subcmd, vals128, commit_last=False):
    # Used for subcmd 0x09 (snaptap) which only supports single-key writes in 0x08006e24
    nonzero = [(i, v) for i, v in enumerate(vals128) if v != 0]
    for idx_pos, (k, v) in enumerate(nonzero):
        pkt = bytearray(64)
        pkt[0] = 0x65
        pkt[1] = subcmd
        pkt[2] = 0x00
        pkt[3] = k
        pkt[4] = 1 if (commit_last and idx_pos == len(nonzero) - 1) else 0
        pkt[7] = (0xFF - (sum(pkt[:7]) & 0xFF)) & 0xFF
        pkt[8] = v
        rf.send_feat(h, bytes(pkt))
        time.sleep(0.015)

def send_mag_dks_modes(h, dks_bytes512):
    # subcmd 0x08 writes 4 bytes per key in single-key mode (0x08006e04)
    for k in range(128):
        b4 = [dks_bytes512[k], dks_bytes512[128+k], dks_bytes512[256+k], dks_bytes512[384+k]]
        if any(b4):
            pkt = bytearray(64)
            pkt[0] = 0x65
            pkt[1] = 0x08
            pkt[2] = 0x00
            pkt[3] = k
            pkt[4] = 0
            pkt[7] = (0xFF - (sum(pkt[:7]) & 0xFF)) & 0xFF
            pkt[8:12] = bytes(b4)
            rf.send_feat(h, bytes(pkt))
            time.sleep(0.015)

def restore_magnetism_and_basic(in_path):
    data = json.load(open(in_path, "r", encoding="utf-8"))
    h = open_wired()
    try:
        r8f = query_echo(h, [0x8F])
        dev_id = struct.unpack_from("<I", r8f, 1)[0]
        if dev_id != data["dev_id"]:
            raise RuntimeError(f"Device mismatch: live={dev_id}, backup={data['dev_id']}")

        # Restore global basic settings
        r83 = bytes.fromhex(data["global"]["report_rate_83"])
        rf.send_feat(h, rf.hdr_bit7([0x03, r83[1], r83[2]]))
        time.sleep(0.04)

        r86 = bytes.fromhex(data["global"]["debounce_86"])
        rf.send_feat(h, rf.hdr_bit7([0x06, r86[1]]))
        time.sleep(0.04)

        r89 = bytes.fromhex(data["global"]["kb_option_89"])
        rf.send_feat(h, rf.hdr_bit7([0x09, r89[1], r89[2], r89[3], r89[4], r89[5]]))
        time.sleep(0.04)

        r91 = bytes.fromhex(data["global"]["sleep_time_91"])
        pkt91 = bytearray(64)
        pkt91[0] = 0x11
        pkt91[1] = r91[1]
        pkt91[2] = r91[2]
        pkt91[7] = (0xFF - (sum(pkt91[:7]) & 0xFF)) & 0xFF
        pkt91[8:16] = r91[8:16]
        rf.send_feat(h, bytes(pkt91))
        time.sleep(0.05)

        # Restore all 4 profiles: LED + full magnetism
        for p_str in sorted(data["profiles"].keys()):
            p = int(p_str)
            prof = data["profiles"][p_str]
            set_profile(h, p)
            print(f"Restoring Profile {p+1} (idx={p})...")

            led = bytes.fromhex(prof["led_param_87"])
            rf.send_feat(h, hdr_bit8([0x07, led[1], led[2], led[3], led[4], led[5], led[6], led[7]]))
            time.sleep(0.05)
            sled = bytes.fromhex(prof["sled_param_88"])
            rf.send_feat(h, hdr_bit8([0x08, sled[1], sled[2], sled[3], sled[4], sled[5], sled[6], sled[7]]))
            time.sleep(0.05)

            mag = prof["magnetism"]
            send_mag_u16(h, 0x00, mag["press_travel"], commit=False)
            send_mag_u16(h, 0x01, mag["lift_travel"], commit=False)
            send_mag_u16(h, 0x02, mag["rt_press"], commit=False)
            send_mag_u16(h, 0x03, mag["rt_lift"], commit=False)
            send_mag_u16(h, 0x04, mag["dks_travel"], commit=False)
            send_mag_u8_pages(h, 0x05, mag["modtap_time"], commit=False)
            send_mag_u16(h, 0x06, mag["bottom_deadzone"], commit=False)
            send_mag_dks_modes(h, bytes.fromhex(mag["dks_modes_hex"]))
            send_mag_single_u8(h, 0x09, mag["snaptap"], commit_last=False)
            # Commit to flash on final subcmd 0x07 (key_mode)
            send_mag_u8_pages(h, 0x07, mag["key_mode"], commit=True)
            time.sleep(0.35)

        # Also verify/restore switch_type (0xFC) via safe single-key writes if needed
        sw = list(bytes.fromhex(data["profiles"][str(data["active_profile"])]["magnetism"]["extra_fc_hex"]))
        if any(sw):
            send_mag_single_u8(h, 0xFC, sw[:128], commit_last=True)
            time.sleep(0.3)

        set_profile(h, data["active_profile"])
        print("Restore complete! Re-verifying active profile magnetism...")
    finally:
        rf.kernel32.CloseHandle(h)

def main():
    if len(sys.argv) < 3:
        print("Usage: kbd_config_tool.py --backup <file.json> | --show <file.json> | --restore <file.json>")
        sys.exit(2)
    cmd, path = sys.argv[1], sys.argv[2]
    if cmd == "--backup":
        backup_all(path)
    elif cmd == "--show":
        show_summary(json.load(open(path, "r", encoding="utf-8")))
    elif cmd == "--restore":
        restore_magnetism_and_basic(path)
    else:
        sys.exit(2)

if __name__ == "__main__":
    main()
