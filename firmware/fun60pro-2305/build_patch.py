"""
Build the verified EP2 real-time charging hook firmware patch for MonsGeek FUN60 PRO
(dev_id=2305, stock firmware v305, AT32F405).

Zero third-party dependencies required (capstone is optional for disassembly output).
Refuses to patch unless input firmware_deflated.bin matches the exact verified v305 SHA256.
"""
import sys, os, struct, hashlib

try:
    from capstone import Cs, CS_ARCH_ARM, CS_MODE_THUMB
    _MD = Cs(CS_ARCH_ARM, CS_MODE_THUMB)
    _MD.skipdata = True
except ImportError:
    _MD = None

BASE = 0x08000000
PATCH_ADDR = 0x08020A00
EXPECTED_STOCK_SHA256 = "ffc35f29786448c90c3df92b9a658c76bb08e1b54fbd52134760829f2256944f"
EXPECTED_PATCHED_SHA256 = "351acc99426445b79bdb570589731bf6009d06e7c247b6196367a1e3cd88df85"
EXPECTED_PATCHED_SUM24 = 0x98CEF8


def encode_bl(src_addr, dst_addr):
    diff = dst_addr - (src_addr + 4)
    assert diff % 2 == 0 and -0x1000000 <= diff <= 0xFFFFFE, f"BL out of range: {diff}"
    imm = (diff >> 1) & 0xFFFFFF
    S = (imm >> 23) & 1
    I1 = (imm >> 22) & 1
    I2 = (imm >> 21) & 1
    J1 = (~(I1 ^ S)) & 1
    J2 = (~(I2 ^ S)) & 1
    imm10 = (imm >> 11) & 0x3FF
    imm11 = imm & 0x7FF
    hw1 = 0xF000 | (S << 10) | imm10
    hw2 = 0xD000 | (J1 << 13) | (J2 << 11) | imm11
    return struct.pack("<HH", hw1, hw2)


def h16(val):
    return struct.pack("<H", val)


def b_cond(src, dst, cond):
    diff = dst - (src + 4)
    assert diff % 2 == 0 and -256 <= diff <= 254, f"Bcond out of range: {diff}"
    return h16(0xD000 | (cond << 8) | ((diff >> 1) & 0xFF))


def b_uncond(src, dst):
    diff = dst - (src + 4)
    assert diff % 2 == 0 and -2048 <= diff <= 2046, f"B out of range: {diff}"
    return h16(0xE000 | ((diff >> 1) & 0x7FF))


def ldr_lit(src, rt, pool_addr):
    pc_aligned = (src + 4) & ~3
    diff = pool_addr - pc_aligned
    assert diff >= 0 and diff % 4 == 0 and diff <= 1020, f"LDR lit out of range: {diff}"
    return h16(0x4800 | (rt << 8) | (diff >> 2))


def build_hook():
    labels = {}
    pool_vals = [
        ("P_PEND",   0x2000001C),  # uint8_t HID pending bitmask (bit 0x10 = EP2 busy)
        ("P_HWCHG",  0x20000138),  # uint32_t hw charging state (1=charging, 0=full, 0xFF=unplugged)
        ("P_STATE",  0x2000C100),  # 8-byte unused SRAM struct: [0]=magic(0xA5), [1]=last_flags, [2..3]=u16 hb_cnt
        ("P_GSTATE", 0x2000049C),  # stock g_state: [+0x1A]=mode(6=USB), [+0x22]=conn(1=online), [+0x38]=battery_pct
    ]

    def assemble():
        buf = bytearray()
        def cur(): return PATCH_ADDR + len(buf)
        def L(name): labels[name] = cur()
        def getL(name): return labels.get(name, ((cur() + 4) & ~3) + 4)

        # Prologue: push {r4, r5, r6, lr} (8-byte aligned SP)
        buf += h16(0xB570)
        # Call original charger_and_bat_led_monitor (0x08014970)
        buf += encode_bl(cur(), 0x08014970)

        # Skip if EP2 TX pending bit (0x10) is busy (retry next 10ms tick)
        buf += ldr_lit(cur(), 0, getL("P_PEND"))
        buf += h16(0x7800)                           # ldrb r0, [r0, #0]
        buf += h16(0x2110)                           # movs r1, #0x10
        buf += h16(0x4208)                           # tst r0, r1
        buf += b_cond(cur(), getL("DONE"), 1)        # bne DONE

        # Check connection active: g_state[0x1A] == 6 (USB) || g_state[0x22] == 1 (RF online)
        buf += ldr_lit(cur(), 5, getL("P_GSTATE"))
        buf += h16(0x7EAB)                           # ldrb r3, [r5, #0x1A]
        buf += h16(0x2B06)                           # cmp r3, #6
        buf += b_cond(cur(), getL("CONN_OK"), 0)     # beq CONN_OK
        buf += h16(0x2322)                           # movs r3, #0x22
        buf += h16(0x5CEB)                           # ldrb r3, [r5, r3]
        buf += h16(0x2B01)                           # cmp r3, #1
        buf += b_cond(cur(), getL("DONE"), 1)        # bne DONE

        L("CONN_OK")
        # Map *(uint32_t*)0x20000138 -> r4 (flags): 1->0x03 (charging), 0->0x01 (full+plugged), else->0x00 (unplugged)
        buf += ldr_lit(cur(), 0, getL("P_HWCHG"))
        buf += h16(0x6800)                           # ldr r0, [r0, #0]
        buf += h16(0x2400)                           # movs r4, #0
        buf += h16(0x2801)                           # cmp r0, #1
        buf += b_cond(cur(), getL("CHK_FULL"), 1)    # bne CHK_FULL
        buf += h16(0x2403)                           # movs r4, #3
        buf += b_uncond(cur(), getL("GOT_FLAGS"))

        L("CHK_FULL")
        buf += h16(0x2800)                           # cmp r0, #0
        buf += b_cond(cur(), getL("GOT_FLAGS"), 1)   # bne GOT_FLAGS
        buf += h16(0x2401)                           # movs r4, #1

        L("GOT_FLAGS")
        # Load SRAM struct r6 = 0x2000C100; init if magic != 0xA5
        buf += ldr_lit(cur(), 6, getL("P_STATE"))
        buf += h16(0x7830)                           # ldrb r0, [r6, #0]
        buf += h16(0x28A5)                           # cmp r0, #0xA5
        buf += b_cond(cur(), getL("INIT_OK"), 0)     # beq INIT_OK
        buf += h16(0x20A5)                           # movs r0, #0xA5
        buf += h16(0x7030)                           # strb r0, [r6, #0]
        buf += h16(0x20EE)                           # movs r0, #0xEE (force send on boot)
        buf += h16(0x7070)                           # strb r0, [r6, #1]
        buf += h16(0x2000)                           # movs r0, #0
        buf += h16(0x8070)                           # strh r0, [r6, #2]

        L("INIT_OK")
        buf += h16(0x7870)                           # ldrb r0, [r6, #1] (prev flags)
        buf += h16(0x42A0)                           # cmp r0, r4
        buf += b_cond(cur(), getL("SAME_STATE"), 0)  # beq SAME_STATE

        # Edge changed -> save & send immediately
        buf += h16(0x7074)                           # strb r4, [r6, #1]
        buf += h16(0x2000)                           # movs r0, #0
        buf += h16(0x8070)                           # strh r0, [r6, #2]
        buf += b_uncond(cur(), getL("DO_SEND"))

        L("SAME_STATE")
        # Stay 100% silent when unplugged (zero battery drain)
        buf += h16(0x2C00)                           # cmp r4, #0
        buf += b_cond(cur(), getL("DONE"), 0)        # beq DONE
        # Plugged in (external 5V): heartbeat every 400 ticks (~4s)
        buf += h16(0x8870)                           # ldrh r0, [r6, #2]
        buf += h16(0x3001)                           # adds r0, #1
        buf += h16(0x21C8)                           # movs r1, #200
        buf += h16(0x0049)                           # lsls r1, r1, #1 (= 400)
        buf += h16(0x4288)                           # cmp r0, r1
        buf += b_cond(cur(), getL("HB_FIRE"), 2)     # bhs HB_FIRE
        buf += h16(0x8070)                           # strh r0, [r6, #2]
        buf += b_uncond(cur(), getL("DONE"))

        L("HB_FIRE")
        buf += h16(0x2000)                           # movs r0, #0
        buf += h16(0x8070)                           # strh r0, [r6, #2]

        L("DO_SEND")
        # Call stock send_ep2_event_4(r0=0x88, r1=0xCA, r2=g_state[0x38], r3=flags) @ 0x080118F4
        buf += h16(0x2088)                           # movs r0, #0x88
        buf += h16(0x21CA)                           # movs r1, #0xCA
        buf += h16(0x2238)                           # movs r2, #0x38
        buf += h16(0x5CAA)                           # ldrb r2, [r5, r2]
        buf += h16(0x0023)                           # movs r3, r4
        buf += encode_bl(cur(), 0x080118F4)

        L("DONE")
        buf += h16(0xBD70)                           # pop {r4, r5, r6, pc}

        while len(buf) % 4 != 0:
            buf += h16(0xBF00)                       # nop
        for pname, pval in pool_vals:
            L(pname)
            buf += struct.pack("<I", pval)
        return bytes(buf)

    assemble()
    return assemble(), labels, pool_vals


def main():
    out_dir = sys.argv[1] if len(sys.argv) > 1 else os.path.join(os.path.dirname(os.path.abspath(__file__)), "build")
    stock_full_path = os.path.join(out_dir, "firmware_deflated.bin")
    if not os.path.isfile(stock_full_path):
        raise FileNotFoundError(f"Missing {stock_full_path}; run fetch.py first.")

    full_stock = open(stock_full_path, "rb").read()
    stock_sha = hashlib.sha256(full_stock).hexdigest()
    if stock_sha != EXPECTED_STOCK_SHA256:
        raise RuntimeError(
            f"SAFETY ABORT: firmware_deflated.bin SHA256 mismatch!\n"
            f"  Expected (2305 v305): {EXPECTED_STOCK_SHA256}\n"
            f"  Actual              : {stock_sha}"
        )

    # Verify BL encoder against stock instruction at 0x08014D22 (bl #0x8014970 = ff f7 25 fe)
    assert encode_bl(0x08014D22, 0x08014970) == full_stock[0x14D22:0x14D26], "BL encoder self-test failed!"

    patch_bytes, labels, pool_vals = build_hook()
    if _MD is not None:
        print(f"=== PATCH AT 0x{PATCH_ADDR:08X} ({len(patch_bytes)} bytes) ===")
        code_end = labels[pool_vals[0][0]] - PATCH_ADDR
        for ins in _MD.disasm(patch_bytes[:code_end], PATCH_ADDR):
            print(f"  0x{ins.address:08X}: {ins.bytes.hex():8s} {ins.mnemonic:8s} {ins.op_str}")

    stock_app = bytearray(full_stock[0x5000:])
    while len(stock_app) % 64 != 0:
        stock_app.append(0xFF)

    patched_app = bytearray(full_stock[0x5000:])
    patch_rel = PATCH_ADDR - 0x08005000
    assert patch_rel >= len(patched_app), "PATCH_ADDR overlaps stock app!"
    patched_app.extend(b"\xFF" * (patch_rel - len(patched_app)))
    patched_app.extend(patch_bytes)
    while len(patched_app) % 64 != 0:
        patched_app.append(0xFF)
    assert len(patched_app) <= 70 * 2048, f"Image too large: {len(patched_app)}"

    # (a) Redirect main() call 0x08014D22: bl #0x8014970 -> bl #0x8020A00
    off_hook = 0x08014D22 - 0x08005000
    assert patched_app[off_hook:off_hook + 4] == bytes.fromhex("fff725fe")
    patched_app[off_hook:off_hook + 4] = encode_bl(0x08014D22, PATCH_ADDR)

    # (b) Shorten battery_level_monitor 0xF7 plug/unplug debounce (10/20/10 -> 3/2/3)
    for addr, old_b, new_b in [
        (0x080153B2, 0x0A, 0x03),
        (0x08015406, 0x14, 0x02),
        (0x08015442, 0x0A, 0x03),
    ]:
        rel = addr - 0x08005000
        assert patched_app[rel] == old_b, f"Mismatch at 0x{addr:08X}"
        patched_app[rel] = new_b

    assert bytes(patched_app[:16]) == b"AT32F405 8KMKB  "
    assert patched_app[0x200:0x240] == stock_app[0x200:0x240]

    patched_sum24 = sum(patched_app) & 0xFFFFFF
    patched_sha = hashlib.sha256(patched_app).hexdigest()
    assert patched_sum24 == EXPECTED_PATCHED_SUM24, f"Unexpected sum24: 0x{patched_sum24:06X}"
    assert patched_sha == EXPECTED_PATCHED_SHA256, f"Unexpected patched SHA256: {patched_sha}"

    stock_path = os.path.join(out_dir, "app_stock_2305_v305.bin")
    patch_path = os.path.join(out_dir, "app_patched_2305_v305_ep2chg.bin")
    open(stock_path, "wb").write(stock_app)
    open(patch_path, "wb").write(patched_app)

    print("=== IMAGES READY (SELF-CHECK PASS) ===")
    print(f"  STOCK  : {stock_path} ({len(stock_app)} B, {len(stock_app)//64} chunks, sum24=0x{sum(stock_app)&0xFFFFFF:06X}, sha256={hashlib.sha256(stock_app).hexdigest()[:16]})")
    print(f"  PATCHED: {patch_path} ({len(patched_app)} B, {len(patched_app)//64} chunks, sum24=0x{patched_sum24:06X}, sha256={patched_sha[:16]})")


if __name__ == "__main__":
    main()
