import io
import os
import sys
import unittest

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))

import wps_client as wc


class TestHashStream(unittest.TestCase):
    def test_hashes(self):
        data = b"hello world"
        h = wc.WpsClient.hash_stream(io.BytesIO(data))
        import hashlib

        self.assertEqual(h.size, len(data))
        self.assertEqual(h.sha1, hashlib.sha1(data).hexdigest())
        self.assertEqual(h.sha256, hashlib.sha256(data).hexdigest())
        self.assertEqual(h.md5, hashlib.md5(data).hexdigest())


class TestListDir(unittest.TestCase):
    def test_pagination(self):
        pages = {
            0: {"result": "ok", "files": [{"id": 1, "fname": "a", "ftype": "folder", "fsize": 0}], "next_offset": 2},
            2: {"result": "ok", "files": [{"id": 2, "fname": "b.txt", "ftype": "file", "fsize": 5}], "next_offset": -1},
        }
        c = wc.WpsClient(cookie="x")
        c._get_json = lambda url, params=None: pages[params["offset"]]
        files = c.list_dir(7, 0)
        self.assertEqual(len(files), 2)
        self.assertTrue(files[0].is_dir)
        self.assertEqual(files[1].name, "b.txt")
        self.assertEqual(files[1].size, 5)


class TestUploadSequence(unittest.TestCase):
    def test_three_step(self):
        c = wc.WpsClient(cookie="x")
        calls = []

        def fake_request_json(method, url, body, retry_duplicate=False):
            calls.append((method, url, body))
            if url.endswith("/api/v5/files/upload/create_update"):
                return (
                    {
                        "url": "https://store.example/put",
                        "method": "PUT",
                        "store": "ks3",
                        "request": {"headers": {"Content-Type": "application/octet-stream"}, "formData": {}},
                        "response": {"expect_code": [200], "args_etag": "header.ETag", "args_key": "body.key"},
                    },
                    200,
                )
            if url.endswith("/api/v5/files/file"):
                return ({"id": 123, "result": "ok"}, 200)
            return ({}, 200)

        class FakeResp:
            status_code = 200
            headers = {"ETag": '"abc"'}

            def json(self):
                return {"key": "storekey123", "sha1": "a" * 40}

            @property
            def content(self):
                return b'{"key":"storekey123"}'

            def close(self):
                pass

        orig = wc.requests.request
        wc.requests.request = lambda *a, **k: FakeResp()
        c._request_json = fake_request_json
        try:
            data = b"hello world"
            hashes = c.hash_stream(io.BytesIO(data))
            result = c.upload_fileobj(1, 0, "a.txt", io.BytesIO(data), hashes)
        finally:
            wc.requests.request = orig

        self.assertEqual(result["id"], 123)
        commit = [x for x in calls if x[1].endswith("/api/v5/files/file")]
        self.assertEqual(len(commit), 1)
        body = commit[0][2]
        self.assertEqual(body["key"], "storekey123")
        self.assertEqual(body["size"], len(data))
        self.assertEqual(body["name"], "a.txt")


class TestUrlConstruction(unittest.TestCase):
    def test_business_urls(self):
        c = wc.WpsClient(cookie="x", mode="business")
        self.assertTrue(c._drive_url("/api/v5/files/folder").startswith("https://365.kdocs.cn/3rd/drive/"))
        p = wc.WpsClient(cookie="x", mode="personal")
        self.assertTrue(p._drive_url("/api/v5/files/folder").startswith("https://drive.kdocs.cn/"))


if __name__ == "__main__":
    unittest.main()
