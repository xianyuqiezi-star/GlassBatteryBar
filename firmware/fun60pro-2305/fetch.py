"""
Fetch stock firmware package for MonsGeek FUN60 PRO (dev_id=2305) directly from the
official Rongyuan cloud firmware endpoint and decompress to firmware_deflated.bin.
"""
import sys, os, json, zipfile, zlib, hashlib, urllib.request

EXPECTED_V305_SHA256 = "ffc35f29786448c90c3df92b9a658c76bb08e1b54fbd52134760829f2256944f"


def main():
    out_dir = sys.argv[1] if len(sys.argv) > 1 else os.path.join(os.path.dirname(os.path.abspath(__file__)), "build")
    os.makedirs(out_dir, exist_ok=True)

    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    payload = json.dumps({"dev_id": 2305}).encode()
    headers = {"Content-Type": "application/json", "User-Agent": "GlassBatteryBar-FWTool"}

    try:
        req = urllib.request.Request("https://api2.rongyuan.tech:3816/api/v2/get_fw_version", data=payload, headers=headers)
        with opener.open(req, timeout=15) as r:
            meta = json.loads(r.read().decode())
        scheme = "https"
    except Exception as e:
        print("HTTPS failed, falling back to HTTP:", e)
        req = urllib.request.Request("http://api2.rongyuan.tech:3816/api/v2/get_fw_version", data=payload, headers=headers)
        with opener.open(req, timeout=15) as r:
            meta = json.loads(r.read().decode())
        scheme = "http"

    print("META:", json.dumps(meta, ensure_ascii=False, indent=2))
    data = meta.get("data") or {}
    fp = data.get("file_path")
    if not fp:
        raise RuntimeError("No file_path returned by firmware API")

    dl_url = f"{scheme}://api2.rongyuan.tech:3816/download/" + fp.lstrip("/")
    print("DOWNLOADING:", dl_url)
    with opener.open(dl_url, timeout=20) as r:
        blob = r.read()

    raw_path = os.path.join(out_dir, "package.blob")
    with open(raw_path, "wb") as f:
        f.write(blob)
    print(f"Downloaded {len(blob)} bytes -> {raw_path}")

    if blob[:2] == b"PK":
        with zipfile.ZipFile(raw_path) as zf:
            for info in zf.infolist():
                b = zf.read(info.filename)
                p = os.path.join(out_dir, os.path.basename(info.filename))
                with open(p, "wb") as f:
                    f.write(b)
                print(f"  ZIP member: {info.filename} ({len(b)} B) sha256={hashlib.sha256(b).hexdigest()}")
    else:
        dec = zlib.decompress(blob, -15)
        p = os.path.join(out_dir, "firmware_deflated.bin")
        with open(p, "wb") as f:
            f.write(dec)
        sha = hashlib.sha256(dec).hexdigest()
        print(f"Extracted {len(dec)} bytes -> {p}")
        print(f"SHA256: {sha}")
        if sha != EXPECTED_V305_SHA256:
            print("WARNING: Stock firmware SHA256 does NOT match verified v305; do NOT run build_patch.py on an unverified version!")


if __name__ == "__main__":
    main()
