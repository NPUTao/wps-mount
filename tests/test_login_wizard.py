import os
import sys
import tempfile
import time
import unittest

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))

import login_wizard as lw


class TestCookieHelpers(unittest.TestCase):
    def test_build_cookie_header_filters_and_dedup(self):
        now = time.time()
        cookies = [
            {"name": "wps_sid", "value": "AAA", "domain": ".kdocs.cn", "expires": now + 1000},
            {"name": "wps_sid", "value": "AAA2", "domain": ".kdocs.cn", "expires": now + 1000},  # 重复名
            {"name": "other", "value": "x", "domain": ".example.com", "expires": now + 1000},  # 过滤域
            {"name": "old", "value": "y", "domain": ".kdocs.cn", "expires": now - 1000},  # 过期
            {"name": "kso_sid", "value": "BBB", "domain": ".wps.cn", "expires": 0},
        ]
        header = lw.build_cookie_header(cookies)
        self.assertIn("wps_sid=AAA", header)
        self.assertNotIn("AAA2", header)  # 去重后保留首个
        self.assertNotIn("other=x", header)
        self.assertNotIn("old=y", header)
        self.assertIn("kso_sid=BBB", header)

    def test_detect_logged_in(self):
        self.assertFalse(lw.detect_logged_in([{"name": "foo", "value": "1"}]))
        self.assertTrue(lw.detect_logged_in([{"name": "wps_sid", "value": "x"}]))
        self.assertTrue(lw.detect_logged_in([{"name": "kso_sid", "value": "x"}]))
        self.assertFalse(lw.detect_logged_in([{"name": "wps_sid", "value": ""}]))

    def test_toml_escape(self):
        s = lw._toml_escape('a"b\\c')
        self.assertEqual(s, '"a\\"b\\\\c"')


class TestUpdateConfig(unittest.TestCase):
    def test_update_existing(self):
        with tempfile.TemporaryDirectory() as d:
            path = os.path.join(d, "config.toml")
            with open(path, "w", encoding="utf-8") as f:
                f.write(lw.DEFAULT_CONFIG_TEMPLATE)
            lw.update_config_auth(path, 'wps_sid=AA; kso_sid=BB', "UA/1.0 (x)", 12345)
            import tomllib

            with open(path, "rb") as f:
                cfg = tomllib.load(f)
            self.assertEqual(cfg["auth"]["cookie"], "wps_sid=AA; kso_sid=BB")
            self.assertEqual(cfg["auth"]["user_agent"], "UA/1.0 (x)")
            self.assertEqual(cfg["auth"]["company_id"], 12345)
            # 其它配置未被破坏
            self.assertEqual(cfg["webdav"]["username"], "wps")

    def test_creates_when_missing(self):
        with tempfile.TemporaryDirectory() as d:
            path = os.path.join(d, "sub", "config.toml")
            os.makedirs(os.path.dirname(path))
            lw.update_config_auth(path, "c=1", "ua")
            self.assertTrue(os.path.isfile(path))


class TestFindBrowser(unittest.TestCase):
    def test_find_browser_returns_path(self):
        exe = lw.find_browser()
        # 本机检测到 Edge；若在无浏览器的 CI 环境则应返回 None
        if exe is not None:
            self.assertTrue(os.path.isfile(exe))


if __name__ == "__main__":
    unittest.main()
