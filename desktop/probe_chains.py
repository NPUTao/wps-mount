# -*- coding: utf-8 -*-
# 早上实测：1/4/8/16 链并行速度，找最优链数
import re, json, time, threading, urllib.request

cfg = open(r"F:\WPS Colde Bridge\dist\config.toml", encoding="utf-8").read()
cookie = re.search(r'^\s*cookie\s*=\s*"([^"]*)"', cfg, re.M).group(1)
ua = re.search(r'^\s*user_agent\s*=\s*"([^"]*)"', cfg, re.M).group(1)
hdr = {"Cookie": cookie, "User-Agent": ua, "Referer": "https://365.kdocs.cn/",
       "Origin": "https://365.kdocs.cn", "Accept": "application/json, text/plain, */*"}

def get_url():
    req = urllib.request.Request(
        "https://365.kdocs.cn/3rd/drive/api/v5/groups/3220524993/files/595766566393/download?support_checksums=sha1",
        headers=hdr)
    d = json.loads(urllib.request.urlopen(req, timeout=30).read().decode("utf-8"))
    return d.get("url") or d.get("data", {}).get("url")

def fetch(url, start, length, out):
    req = urllib.request.Request(url, headers={"User-Agent": ua, "Referer": "https://365.kdocs.cn/"})
    req.add_header("Range", f"bytes={start}-{start+length-1}")
    n = 0
    with urllib.request.urlopen(req, timeout=60) as r:
        while True:
            b = r.read(1 << 20)
            if not b: break
            n += len(b)
    out.append(n)

CHUNK = 4 << 20  # 每链 4MB
for chains in (1, 4, 8, 16):
    urls = [get_url() for _ in range(chains)]
    outs = [[] for _ in range(chains)]
    t0 = time.time()
    ts = [threading.Thread(target=fetch, args=(urls[i], (i*CHUNK) % (1 << 30), CHUNK, outs[i])) for i in range(chains)]
    [t.start() for t in ts]; [t.join() for t in ts]
    dt = time.time() - t0
    total = sum(sum(o) for o in outs)
    print(f"{chains:2d} 链并行 {total/1048576:5.1f}MB: {total/1048576/dt:6.2f} MB/s")
