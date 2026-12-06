"""端到端冒烟测试：用假 WPS 后端 + 真 wsgidav/cheroot 验证 WebDAV 全链路。

不参与自动 discover（文件名不以 test 开头），手动运行：
    python smoke_webdav.py
"""
import io
import sys
import threading
import time

import requests
from cheroot import wsgi
from wsgidav.wsgidav_app import WsgiDAVApp

from wps_client import FileInfo, Group
from wps_provider import WpsProvider

PORT = 8799
USER, PASSWORD = "u", "p"


class FakeClient:
    def __init__(self):
        self._next = 1000
        self.contents = {11: b"hello", 20: b"world!!"}
        self.data = {
            (1, 0): [
                FileInfo(1, 0, 10, "sub", 0, "folder"),
                FileInfo(1, 0, 11, "hello.txt", 5, "file"),
            ],
            (1, 10): [FileInfo(1, 10, 20, "b.txt", 7, "file")],
            (2, 0): [],
        }

    def list_groups(self):
        return [Group(1, "Docs")]

    def list_dir(self, g, p):
        return list(self.data.get((g, p), []))

    def _new_id(self):
        self._next += 1
        return self._next

    def open_download(self, g, f):
        return io.BytesIO(self.contents[f])

    def hash_stream(self, fileobj):
        import hashlib

        h1 = hashlib.sha1()
        h256 = hashlib.sha256()
        h5 = hashlib.md5()
        n = 0
        while True:
            b = fileobj.read(8192)
            if not b:
                break
            n += len(b)
            h1.update(b)
            h256.update(b)
            h5.update(b)
        return type(
            "H",
            (),
            {"sha1": h1.hexdigest(), "sha256": h256.hexdigest(), "md5": h5.hexdigest(), "size": n},
        )()

    def upload_fileobj(self, g, p, name, fileobj, hashes, overwrite_file_id=None):
        fid = overwrite_file_id or self._new_id()
        content = fileobj.read()
        self.contents[fid] = content
        entries = [e for e in self.data.get((g, p), []) if e.name != name]
        entries.append(FileInfo(g, p, fid, name, len(content), "file"))
        self.data[(g, p)] = entries
        return {"id": fid}

    def mkdir(self, g, p, n):
        fid = self._new_id()
        self.data.setdefault((g, p), []).append(FileInfo(g, p, fid, n, 0, "folder"))
        self.data.setdefault((g, fid), [])
        return fid

    def delete(self, g, f):
        for key in list(self.data):
            self.data[key] = [e for e in self.data[key] if e.id != f]

    def rename(self, g, f, n):
        for key in self.data:
            for e in self.data[key]:
                if e.id == f:
                    e.name = n

    def move(self, sg, f, tg, tp):
        pass

    def copy(self, sg, f, tg, tp):
        pass


def build_app():
    provider = WpsProvider(FakeClient(), cache_ttl=0, root_group="*")
    config = {
        "host": "127.0.0.1",
        "port": PORT,
        "provider_mapping": {"/": provider},
        "simple_dc": {"user_mapping": {"*": {USER: {"password": PASSWORD}}}},
        "http_authenticator": {"accept_basic": True, "accept_digest": False, "default_to_digest": False},
        "lock_storage": True,
        "property_manager": None,
        "verbose": 0,
        "dir_browser": {"enable": True},
        "logging": {"enable": False},
    }
    return WsgiDAVApp(config)


def main():
    app = build_app()
    server = wsgi.Server(("127.0.0.1", PORT), app, numthreads=8, server_name="smoke")
    t = threading.Thread(target=server.start, daemon=True)
    t.start()
    time.sleep(1.5)
    base = f"http://127.0.0.1:{PORT}"
    auth = (USER, PASSWORD)
    results = []

    def check(name, cond, extra=""):
        results.append((name, cond))
        print(("PASS" if cond else "FAIL"), name, extra)

    try:
        r = requests.get(base + "/Docs/hello.txt", timeout=5)
        check("unauth->401", r.status_code == 401, r.status_code)

        r = requests.request("PROPFIND", base + "/", auth=auth, headers={"Depth": "1"}, timeout=5)
        check("PROPFIND / -> 207", r.status_code == 207, r.status_code)
        check("PROPFIND lists Docs", "Docs" in r.text)

        r = requests.request("PROPFIND", base + "/Docs/", auth=auth, headers={"Depth": "1"}, timeout=5)
        check("PROPFIND /Docs -> 207", r.status_code == 207, r.status_code)
        check("lists hello.txt", "hello.txt" in r.text)
        check("lists sub", "sub" in r.text)

        r = requests.get(base + "/Docs/hello.txt", auth=auth, timeout=5)
        check("GET hello.txt body", r.status_code == 200 and r.content == b"hello", r.content)

        r = requests.get(base + "/Docs/sub/b.txt", auth=auth, timeout=5)
        check("GET nested b.txt", r.status_code == 200 and r.content == b"world!!", r.content)

        r = requests.put(base + "/Docs/new.txt", data=b"abcdef", auth=auth, timeout=5)
        check("PUT new -> 201/204", r.status_code in (201, 204), r.status_code)
        r = requests.get(base + "/Docs/new.txt", auth=auth, timeout=5)
        check("GET new.txt after PUT", r.status_code == 200 and r.content == b"abcdef", r.content)

        # MOVE = 重命名（同目录改名），验证修复：改名后文件仍在、旧名消失
        r = requests.request(
            "MOVE", base + "/Docs/new.txt",
            headers={"Destination": base + "/Docs/new2.txt"}, auth=auth, timeout=5,
        )
        check("MOVE rename -> 2xx", r.status_code in (201, 204), r.status_code)
        r = requests.get(base + "/Docs/new2.txt", auth=auth, timeout=5)
        check("GET renamed new2.txt", r.status_code == 200 and r.content == b"abcdef", r.content)
        r = requests.get(base + "/Docs/new.txt", auth=auth, timeout=5)
        check("old name gone -> 404", r.status_code == 404, r.status_code)

        r = requests.request("MKCOL", base + "/Docs/newdir", auth=auth, timeout=5)
        check("MKCOL -> 201", r.status_code == 201, r.status_code)
        r = requests.request("PROPFIND", base + "/Docs/newdir/", auth=auth, headers={"Depth": "0"}, timeout=5)
        check("PROPFIND newdir -> 207", r.status_code == 207, r.status_code)

        r = requests.delete(base + "/Docs/hello.txt", auth=auth, timeout=5)
        check("DELETE -> 204", r.status_code == 204, r.status_code)
        r = requests.get(base + "/Docs/hello.txt", auth=auth, timeout=5)
        check("GET deleted -> 404", r.status_code == 404, r.status_code)
    finally:
        server.stop()

    failed = [x for x in results if not x[1]]
    print("\n结果：", "全部通过" if not failed else f"{len(failed)} 项失败")
    return 0 if not failed else 1


if __name__ == "__main__":
    raise SystemExit(main())
