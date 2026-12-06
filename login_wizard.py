# -*- coding: utf-8 -*-
"""一键登录向导：自动打开系统 Edge/Chrome 登录页，登录后自动提取 Cookie 与 User-Agent 写入配置。

实现方式：不依赖 Selenium / 浏览器驱动，而是用 Chromium 系的
Remote Debugging Protocol（CDP）直连浏览器，读取 Cookie 与 UA。
优点：无需下载匹配版本的 driver，打包体积小，随系统浏览器版本自动适配。

用法：
    python login_wizard.py [--config config.toml] [--personal] [--timeout 600]
    python login_wizard.py --self-test     # 无头自检 CDP 通路（不登录）
"""

from __future__ import annotations

import argparse
import json
import os
import re
import shutil
import socket
import subprocess
import sys
import tempfile
import time
import urllib.request

from config_template import DEFAULT_CONFIG_TEMPLATE

LOGIN_URLS = {
    "business": "https://365.kdocs.cn/",
    "personal": "https://www.kdocs.cn/",
}

BROWSER_CANDIDATES = [
    r"%ProgramFiles(x86)%\Microsoft\Edge\Application\msedge.exe",
    r"%ProgramFiles%\Microsoft\Edge\Application\msedge.exe",
    r"%ProgramFiles%\Google\Chrome\Application\chrome.exe",
    r"%ProgramFiles(x86)%\Google\Chrome\Application\chrome.exe",
    r"%LocalAppData%\Google\Chrome\Application\chrome.exe",
]

COOKIE_NAME_HINTS = ("wps_sid", "kso_sid", "wps_sid_2", "kso_sid_2")


def _setup_console() -> None:
    try:
        if os.name == "nt":
            os.system("chcp 65001 >nul 2>nul")
    except Exception:
        pass
    for stream in (sys.stdout, sys.stderr):
        try:
            stream.reconfigure(encoding="utf-8", errors="replace")
        except Exception:
            pass


# --------------------------------------------------------------------------- #
# 浏览器定位 / 启动
# --------------------------------------------------------------------------- #
def find_browser(explicit: str | None = None) -> str | None:
    if explicit and os.path.isfile(explicit):
        return explicit
    for pattern in BROWSER_CANDIDATES:
        path = os.path.expandvars(pattern)
        if os.path.isfile(path):
            return path
    return None


def _free_port() -> int:
    s = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    try:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]
    finally:
        s.close()


def _http_get_json(url: str, timeout: float = 2.0):
    req = urllib.request.Request(url, headers={"User-Agent": "wpsdav-login"})
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        return json.loads(resp.read().decode("utf-8", "replace"))


def _wait_devtools(port: int, timeout: float = 40.0) -> dict:
    deadline = time.time() + timeout
    last = None
    while time.time() < deadline:
        try:
            info = _http_get_json(f"http://127.0.0.1:{port}/json/version", timeout=2.0)
            if info.get("webSocketDebuggerUrl"):
                return info
        except Exception as exc:  # noqa: BLE001
            last = exc
        time.sleep(0.4)
    raise RuntimeError(f"浏览器调试端口未就绪：{last}")


class BrowserSession:
    """启动一个带远程调试端口的独立浏览器实例（独立 user-data-dir）。"""

    def __init__(self, exe: str, url: str, headless: bool = False, extra_args=None):
        self.exe = exe
        self.url = url
        self.headless = headless
        self.extra_args = list(extra_args or [])
        self.port = _free_port()
        self.profile = tempfile.mkdtemp(prefix="wpsdav-login-")
        self.proc: subprocess.Popen | None = None
        self.version_info: dict = {}

    def __enter__(self):
        args = [
            self.exe,
            f"--remote-debugging-port={self.port}",
            f"--user-data-dir={self.profile}",
            "--remote-allow-origins=*",
            "--no-first-run",
            "--no-default-browser-check",
            "--disable-features=Translate,msEdgeSplitScreen",
        ]
        if self.headless:
            args.append("--headless=new")
            args.append("--disable-gpu")
        args.extend(self.extra_args)
        args.append(self.url)
        self.proc = subprocess.Popen(
            args,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0) if self.headless else 0,
        )
        try:
            self.version_info = _wait_devtools(self.port, timeout=45)
        except Exception:
            self.close()
            raise
        return self

    def __exit__(self, *exc):
        self.close()
        return False

    def close(self):
        if self.proc is not None and self.proc.poll() is None:
            try:
                subprocess.run(
                    ["taskkill", "/PID", str(self.proc.pid), "/T", "/F"],
                    stdout=subprocess.DEVNULL,
                    stderr=subprocess.DEVNULL,
                    timeout=10,
                )
            except Exception:
                try:
                    self.proc.terminate()
                except Exception:
                    pass
        self.proc = None
        for _ in range(3):
            try:
                shutil.rmtree(self.profile, ignore_errors=False)
                break
            except Exception:
                time.sleep(0.4)
        else:
            shutil.rmtree(self.profile, ignore_errors=True)


# --------------------------------------------------------------------------- #
# 极简 CDP 客户端
# --------------------------------------------------------------------------- #
class CDP:
    def __init__(self, ws_url: str, timeout: float = 30.0):
        from websocket import create_connection  # websocket-client

        self._ws = create_connection(
            ws_url, timeout=timeout, suppress_origin=True, max_size=None, enable_multithread=True
        )
        self._id = 0

    def call(self, method: str, params: dict | None = None, timeout: float | None = None):
        self._id += 1
        mid = self._id
        self._ws.send(json.dumps({"id": mid, "method": method, "params": params or {}}))
        if timeout is not None:
            self._ws.settimeout(timeout)
        while True:
            raw = self._ws.recv()
            if not raw:
                raise RuntimeError("CDP 连接已关闭")
            msg = json.loads(raw)
            if msg.get("id") == mid:
                if "error" in msg:
                    raise RuntimeError(f"CDP {method} 失败: {msg['error']}")
                return msg.get("result", {})

    def close(self):
        try:
            self._ws.close()
        except Exception:
            pass


def _page_ws_url(port: int) -> str | None:
    try:
        targets = _http_get_json(f"http://127.0.0.1:{port}/json", timeout=2.0)
    except Exception:
        return None
    for t in targets:
        if t.get("type") == "page" and t.get("webSocketDebuggerUrl"):
            return t["webSocketDebuggerUrl"]
    return None


def get_all_cookies(port: int, version_info: dict) -> list[dict]:
    """优先用浏览器级 Storage.getCookies，失败回退到页级 Network.getAllCookies。"""
    browser_ws = version_info.get("webSocketDebuggerUrl")
    if browser_ws:
        cdp = CDP(browser_ws)
        try:
            result = cdp.call("Storage.getCookies")
            cookies = result.get("cookies")
            if cookies is not None:
                return cookies
        except Exception:
            pass
        finally:
            cdp.close()
    # 回退：页 target
    page_ws = _page_ws_url(port)
    if page_ws:
        cdp = CDP(page_ws)
        try:
            cdp.call("Network.enable")
            result = cdp.call("Network.getAllCookies")
            return result.get("cookies", [])
        finally:
            cdp.close()
    return []


def get_user_agent(port: int, version_info: dict) -> str:
    ua = version_info.get("User-Agent")
    if ua:
        return ua
    browser_ws = version_info.get("webSocketDebuggerUrl")
    if browser_ws:
        cdp = CDP(browser_ws)
        try:
            ver = cdp.call("Browser.getVersion")
            return ver.get("userAgent", "")
        except Exception:
            pass
        finally:
            cdp.close()
    return ""


def detect_logged_in(cookies: list[dict]) -> bool:
    names = {c.get("name", "") for c in cookies if c.get("value")}
    return any(n in names for n in COOKIE_NAME_HINTS)


def build_cookie_header(cookies: list[dict]) -> str:
    parts = []
    seen = set()
    for c in cookies:
        domain = c.get("domain", "") or ""
        if "kdocs.cn" not in domain and "wps.cn" not in domain:
            continue
        name = c.get("name", "")
        value = c.get("value", "")
        if not name or name in seen:
            continue
        # 过滤明显已过期的
        expires = c.get("expires")
        if isinstance(expires, (int, float)) and 0 < expires < time.time():
            continue
        seen.add(name)
        parts.append(f"{name}={value}")
    return "; ".join(parts)


# --------------------------------------------------------------------------- #
# 写回配置
# --------------------------------------------------------------------------- #
def _toml_escape(value: str) -> str:
    return '"' + value.replace("\\", "\\\\").replace('"', '\\"') + '"'


def update_config_auth(path: str, cookie: str, user_agent: str, company_id: int = 0) -> None:
    if not os.path.isfile(path):
        with open(path, "w", encoding="utf-8") as f:
            f.write(DEFAULT_CONFIG_TEMPLATE)
    with open(path, "r", encoding="utf-8") as f:
        text = f.read()

    def replace_key(src: str, key: str, value_line: str) -> str:
        pattern = re.compile(r"(?m)^\s*" + re.escape(key) + r"\s*=.*$")
        if pattern.search(src):
            return pattern.sub(lambda m: value_line, src, count=1)
        # 缺失则插入到 [auth] 段标题之后
        auth_hdr = re.search(r"(?m)^\s*\[auth\]\s*$", src)
        if auth_hdr:
            insert_at = auth_hdr.end()
            return src[:insert_at] + "\n" + value_line + src[insert_at:]
        return src + "\n" + value_line + "\n"

    text = replace_key(text, "cookie", f"cookie = {_toml_escape(cookie)}")
    text = replace_key(text, "user_agent", f"user_agent = {_toml_escape(user_agent)}")
    if company_id:
        text = replace_key(text, "company_id", f"company_id = {int(company_id)}")
    with open(path, "w", encoding="utf-8") as f:
        f.write(text)


# --------------------------------------------------------------------------- #
# 主流程
# --------------------------------------------------------------------------- #
def _load_toml(path: str) -> dict:
    import tomllib

    with open(path, "rb") as f:
        raw = f.read()
    if raw[:3] == b"\xef\xbb\xbf":
        raw = raw[3:]
    return tomllib.loads(raw.decode("utf-8"))


def _read_mode(config_path: str) -> str:
    try:
        return _load_toml(config_path).get("auth", {}).get("mode", "business")
    except Exception:
        return "business"


def run_login_wizard(
    config_path: str,
    mode: str | None = None,
    headless: bool = False,
    timeout: int = 600,
    poll: float = 2.0,
    browser_path: str | None = None,
) -> int:
    mode = mode or _read_mode(config_path)
    if mode not in LOGIN_URLS:
        mode = "business"
    username = ""
    try:
        username = _load_toml(config_path).get("webdav", {}).get("username", "")
    except Exception:
        pass

    exe = find_browser(browser_path)
    if not exe:
        print("❌ 未找到 Edge 或 Chrome 浏览器，无法自动登录。", file=sys.stderr)
        print("   请先安装 Microsoft Edge，或手动填写 config.toml 的 Cookie。", file=sys.stderr)
        return 2

    url = LOGIN_URLS[mode]
    print("=" * 66)
    print("  一键登录向导")
    print(f"  浏览器：{exe}")
    print(f"  将打开：{url}")
    print("  请在弹出的浏览器窗口里完成登录（扫码 / 账号密码 / 学校 SSO）。")
    print("  登录成功后会自动读取 Cookie 和 User-Agent，无需手动复制。")
    print("=" * 66)

    try:
        with BrowserSession(exe, url, headless=headless) as session:
            deadline = time.time() + max(30, timeout)
            last_note = 0.0
            while time.time() < deadline:
                cookies = get_all_cookies(session.port, session.version_info)
                if detect_logged_in(cookies):
                    ua = get_user_agent(session.port, session.version_info)
                    cookie_header = build_cookie_header(cookies)
                    if not cookie_header:
                        print("⚠️ 检测到登录，但未能组装 Cookie，请稍后重试。", file=sys.stderr)
                        return 1
                    company_id = 0
                    # 用抓到的凭据调用 islogin 校验并拿企业 ID
                    try:
                        from wps_client import WpsClient

                        wc = WpsClient(cookie=cookie_header, user_agent=ua, mode=mode)
                        info = wc.check_login()
                        company_id = wc.company_id or 0
                        print(f"✅ 登录校验通过：userid={info.get('userid')}，companyid={company_id}")
                    except Exception as exc:  # noqa: BLE001
                        print(f"⚠️ 已获取 Cookie，但 islogin 校验未通过：{exc}", file=sys.stderr)
                        print("   （可能浏览器 UA 与接口不一致，仍会先写入，请随后运行 --check 验证）")
                    update_config_auth(config_path, cookie_header, ua, company_id)
                    print("\n🎉 已自动写入配置：", config_path)
                    print("   接下来运行： WpsMount.exe --check    （或 .\\run.ps1 check）")
                    return 0
                if time.time() - last_note > 15:
                    print("  …等待登录中（在浏览器里完成登录后会自动继续）")
                    last_note = time.time()
                time.sleep(poll)
            print("\n⏰ 等待登录超时。请重试，或手动填写 Cookie。", file=sys.stderr)
            return 1
    except Exception as exc:  # noqa: BLE001
        print(f"❌ 自动登录失败：{exc}", file=sys.stderr)
        print("   可改用手动方式：浏览器 F12 复制 Cookie 与 User-Agent 填入 config.toml。", file=sys.stderr)
        return 1


def self_test() -> int:
    """无头自检：启动 Edge、连通 CDP、读取 UA 与 Cookie 数量，然后关闭。"""
    _setup_console()
    exe = find_browser()
    if not exe:
        print("SELFTEST_FAIL: 未找到 Edge/Chrome", file=sys.stderr)
        return 2
    try:
        with BrowserSession(exe, "https://365.kdocs.cn/", headless=True) as session:
            version = session.version_info
            ua = get_user_agent(session.port, version)
            cookies = get_all_cookies(session.port, version)
            print(f"SELFTEST_OK browser={os.path.basename(exe)}")
            print(f"SELFTEST_UA={ua[:80]}")
            print(f"SELFTEST_COOKIES={len(cookies)}")
            return 0
    except Exception as exc:  # noqa: BLE001
        print(f"SELFTEST_FAIL: {exc}", file=sys.stderr)
        return 3


def main(argv=None) -> int:
    _setup_console()
    parser = argparse.ArgumentParser(description="WPS 一键登录向导")
    parser.add_argument("--config", default=os.path.join(os.path.dirname(os.path.abspath(__file__)), "config.toml"))
    parser.add_argument("--personal", action="store_true", help="个人版（kdocs.cn）")
    parser.add_argument("--timeout", type=int, default=600, help="等待登录的秒数")
    parser.add_argument("--browser", default=None, help="指定浏览器 exe 路径")
    parser.add_argument("--self-test", action="store_true", help="无头自检 CDP 通路")
    args = parser.parse_args(argv)

    if args.self_test:
        return self_test()
    return run_login_wizard(
        args.config,
        mode="personal" if args.personal else None,
        timeout=args.timeout,
        browser_path=args.browser,
    )


if __name__ == "__main__":
    raise SystemExit(main())
