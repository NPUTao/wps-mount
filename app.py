# -*- coding: utf-8 -*-
"""WPS 网盘挂载 —— 单一入口。

双击 exe（不带参数）进入交互式菜单：
    · 第一次启动自动弹出浏览器登录并写入 Cookie
    · 之后可 启动/停止 服务、重新登录、退出登录、自检、改挂载密码、映射盘符

也支持命令行子命令（高级）：
    WpsMount.exe serve | check | login | logout | set-password
    WpsMount.exe login --personal      # 个人版
    WpsMount.exe --config D:\\x\\config.toml
"""

from __future__ import annotations

import getpass
import os
import re
import sys
import threading
import time

try:
    import tomllib  # Python 3.11+
except ModuleNotFoundError:  # pragma: no cover
    try:
        import tomli as tomllib  # type: ignore
    except ModuleNotFoundError:
        sys.exit("需要 Python 3.11+（内置 tomllib），或安装 tomli：pip install tomli")

from wsgidav.wsgidav_app import WsgiDAVApp

from config_template import DEFAULT_CONFIG_TEMPLATE as _DEFAULT_CONFIG_TEMPLATE
from wps_client import WpsClient, WpsError
from wps_provider import WpsProvider

VERSION = "1.1"
DEFAULT_PASSWORD = "change-me-please"

# 冻结成 exe 后，配置文件应位于 exe 同目录；源码运行时位于脚本同目录。
if getattr(sys, "frozen", False):
    BASE_DIR = os.path.dirname(os.path.abspath(sys.executable))
else:
    BASE_DIR = os.path.dirname(os.path.abspath(__file__))
DEFAULT_CONFIG = os.path.join(BASE_DIR, "config.toml")


def _setup_console() -> None:
    """让 Windows 控制台正确显示中文/符号，避免 GBK 编码导致打印崩溃。"""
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
# 配置读写
# --------------------------------------------------------------------------- #
def load_config(path: str = DEFAULT_CONFIG, create: bool = True) -> dict:
    if not os.path.isfile(path):
        if not create:
            sys.exit(f"找不到配置文件：{path}")
        with open(path, "w", encoding="utf-8") as f:
            f.write(_DEFAULT_CONFIG_TEMPLATE)
        print(f"ℹ️ 已生成默认配置：{path}")
    with open(path, "rb") as f:
        raw = f.read()
    if raw[:3] == b"\xef\xbb\xbf":  # 兼容记事本另存的 UTF-8 BOM
        raw = raw[3:]
    return tomllib.loads(raw.decode("utf-8"))


def _replace_config_key(text: str, key: str, value_line: str, section: str | None = None) -> str:
    """在 TOML 文本里替换某个键的值行（保留注释）。"""
    pattern = re.compile(r"(?m)^\s*" + re.escape(key) + r"\s*=.*$")
    if pattern.search(text):
        return pattern.sub(lambda m: value_line, text, count=1)
    anchor = re.search(r"(?m)^\s*\[" + re.escape(section or "") + r"\]\s*$", text) if section else None
    if anchor:
        return text[: anchor.end()] + "\n" + value_line + text[anchor.end():]
    if section:
        return text.rstrip() + "\n\n[" + section + "]\n" + value_line + "\n"
    return text + "\n" + value_line + "\n"


def _toml_escape(value: str) -> str:
    return '"' + value.replace("\\", "\\\\").replace('"', '\\"') + '"'


def save_auth(path: str, cookie: str, user_agent: str = None, company_id: int = 0) -> None:
    with open(path, "r", encoding="utf-8") as f:
        text = f.read()
    if cookie is not None:
        text = _replace_config_key(text, "cookie", f"cookie = {_toml_escape(cookie)}", "auth")
    if user_agent is not None:
        text = _replace_config_key(text, "user_agent", f"user_agent = {_toml_escape(user_agent)}", "auth")
    if company_id is not None:
        text = _replace_config_key(text, "company_id", f"company_id = {int(company_id)}", "auth")
    with open(path, "w", encoding="utf-8") as f:
        f.write(text)


def has_login(cfg: dict) -> bool:
    return bool((cfg.get("auth", {}) or {}).get("cookie", "").strip())


# --------------------------------------------------------------------------- #
# 客户端 / WebDAV 配置
# --------------------------------------------------------------------------- #
def build_client(cfg: dict) -> WpsClient:
    auth = cfg.get("auth", {})
    behavior = cfg.get("behavior", {})
    return WpsClient(
        cookie=auth.get("cookie", ""),
        user_agent=auth.get("user_agent", ""),
        mode=auth.get("mode", "business"),
        company_id=int(auth.get("company_id", 0) or 0),
        timeout=int(behavior.get("http_timeout", 60) or 60),
    )


def _root_group(cfg: dict) -> str:
    return str((cfg.get("mount", {}) or {}).get("root_group", "") or "")


def build_wsgidav_config(cfg: dict, provider: WpsProvider) -> dict:
    server = cfg.get("server", {})
    webdav = cfg.get("webdav", {})
    username = webdav.get("username") or "wps"
    password = webdav.get("password") or ""
    if not password or password == DEFAULT_PASSWORD:
        print("⚠️ 提示：[webdav].password 仍是默认值，建议在菜单里[6]设置一个自己的密码。")
    return {
        "host": server.get("host", "127.0.0.1"),
        "port": int(server.get("port", 8705)),
        "provider_mapping": {"/": provider},
        "simple_dc": {"user_mapping": {"*": {username: {"password": password}}}},
        "http_authenticator": {"accept_basic": True, "accept_digest": True, "default_to_digest": False},
        "lock_storage": True,
        "property_manager": None,
        "verbose": 2,
        "dir_browser": {"enable": True, "directory_slash": True},
        "logging": {"enable": True},
    }


def _make_app(cfg: dict) -> WsgiDAVApp:
    provider = WpsProvider(
        build_client(cfg),
        cache_ttl=int(cfg.get("behavior", {}).get("cache_ttl", 20) or 20),
        root_group=_root_group(cfg),
    )
    return WsgiDAVApp(build_wsgidav_config(cfg, provider))


# --------------------------------------------------------------------------- #
# 后台服务控制器
# --------------------------------------------------------------------------- #
class ServerController:
    def __init__(self):
        self.server = None
        self.thread = None
        self.host = None
        self.port = None

    @property
    def running(self) -> bool:
        return self.thread is not None and self.thread.is_alive()

    def start(self, cfg: dict) -> str:
        if self.running:
            return self._url()
        from cheroot import wsgi

        app = _make_app(cfg)
        server_cfg = cfg.get("server", {})
        self.host = server_cfg.get("host", "127.0.0.1")
        self.port = int(server_cfg.get("port", 8705))
        threads = int(server_cfg.get("num_threads", 16) or 16)
        self.server = wsgi.Server(
            (self.host, self.port), app, numthreads=threads, server_name="wps-webdav", timeout=120
        )
        self.thread = threading.Thread(target=self.server.start, name="wps-webdav", daemon=True)
        self.thread.start()
        return self._url()

    def stop(self) -> None:
        if self.server is not None:
            try:
                self.server.stop()
            except Exception:
                pass
        self.server = None
        self.thread = None

    def _url(self) -> str:
        return f"http://{self.host}:{self.port}/"


# --------------------------------------------------------------------------- #
# 动作：自检 / 登录 / 退出登录 / 改密码 / 挂载
# --------------------------------------------------------------------------- #
def run_check(cfg: dict) -> int:
    client = build_client(cfg)
    if not client.cookie:
        print("❌ 尚未登录（[auth].cookie 为空）。请先选择菜单[3]登录。")
        return 2
    try:
        info = client.check_login()
        print("✅ 登录态正常")
        print(f"   账号 userid = {info.get('userid')}   企业 companyid = {client.company_id}")
        groups = client.list_groups()
        print(f"✅ 发现 {len(groups)} 个文档库/驱动盘：")
        for g in groups:
            try:
                entries = client.list_dir(g.group_id, 0)
                dirs = sum(1 for e in entries if e.is_dir)
                print(f"   - [{g.group_id}] {g.name}  （{dirs} 目录 / {len(entries) - dirs} 文件）")
            except WpsError as exc:
                print(f"   - [{g.group_id}] {g.name}  （读取失败：{exc}）")
        return 0
    except WpsError as exc:
        print(f"❌ 自检失败：{exc}")
        print("   常见原因：Cookie 过期 / 复制不完整。请重新登录。")
        return 1


def do_login(config_path: str, personal: bool = False) -> int:
    from login_wizard import run_login_wizard

    mode = "personal" if personal else None
    return run_login_wizard(config_path, mode=mode)


def do_logout(config_path: str) -> int:
    cfg = load_config(config_path)
    if not has_login(cfg):
        print("当前未登录，无需退出。")
        return 0
    save_auth(config_path, cookie="", company_id=0)
    print("✅ 已退出登录（已清除 Cookie）。下次使用需重新登录。")
    return 0


def do_set_password(config_path: str) -> int:
    print("设置挂载密码（用于 RaiDrive / 系统映射时登录本服务，不是 WPS 密码）。")
    pw = getpass.getpass("请输入新密码: ")
    if not pw:
        print("密码为空，已取消。")
        return 1
    pw2 = getpass.getpass("请再次输入确认: ")
    if pw != pw2:
        print("两次输入不一致，已取消。")
        return 1
    with open(config_path, "r", encoding="utf-8") as f:
        text = f.read()
    text = _replace_config_key(text, "password", f"password = {_toml_escape(pw)}", "webdav")
    with open(config_path, "w", encoding="utf-8") as f:
        f.write(text)
    print("✅ 挂载密码已更新。")
    return 0


def _is_admin() -> bool:
    try:
        import ctypes

        return bool(ctypes.windll.shell32.IsUserAnAdmin())
    except Exception:
        return False


def do_mount(config_path: str, drive: str = "Z") -> int:
    import subprocess

    cfg = load_config(config_path)
    host = cfg.get("server", {}).get("host", "127.0.0.1")
    port = int(cfg.get("server", {}).get("port", 8705))
    user = cfg.get("webdav", {}).get("username", "wps")
    pw = cfg.get("webdav", {}).get("password", "")
    url = f"http://{host}:{port}/"

    if not _is_admin():
        print("⚠️ 映射系统盘符需要管理员权限。")
        print("   请关闭本程序，右键 WpsMount.exe『以管理员身份运行』后再选此项；")
        print(f"   或安装 RaiDrive，添加 WebDAV：地址 {host}  端口 {port}  路径 /  账号 {user}")
        return 1

    reg = "HKLM\\SYSTEM\\CurrentControlSet\\Services\\WebClient\\Parameters"
    subprocess.run(["reg", "add", reg, "/v", "BasicAuthLevel", "/t", "REG_DWORD", "/d", "2", "/f"],
                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    subprocess.run(["reg", "add", reg, "/v", "FileSizeLimitInBytes", "/t", "REG_DWORD", "/d", "4294967295", "/f"],
                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    subprocess.run(["sc", "stop", "WebClient"], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    subprocess.run(["sc", "start", "WebClient"], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    time.sleep(2)  # 等 WebClient 服务就绪
    subprocess.run(["net", "use", f"{drive}:", "/delete", "/y"], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    # /persistent:yes 让 Windows 记住映射，开机后自动重连（配合[10]后台自启服务）
    rc = subprocess.run(["net", "use", f"{drive}:", url, f"/user:{user}", pw, "/persistent:yes"]).returncode
    if rc == 0:
        print(f"✅ 已挂载为 {drive}: 盘（{url}），并已设为持久映射。")
        print("   只要本服务在运行（含[10]后台自启），开机后会自动重连这个盘。")
        return 0
    print("❌ 映射失败。可改用 RaiDrive 挂载。")
    return 1


def do_choose_group(config_path: str) -> int:
    cfg = load_config(config_path)
    if not has_login(cfg):
        print("❌ 尚未登录，请先选择 [3] 登录。")
        return 2
    client = build_client(cfg)
    try:
        groups = client.list_groups()
    except Exception as exc:  # noqa: BLE001
        print(f"❌ 读取网盘列表失败：{exc}")
        return 1
    if not groups:
        print("未发现任何网盘。")
        return 1

    cur = _root_group(cfg)
    print("可用网盘：")
    for i, g in enumerate(groups, 1):
        mark = "   <== 当前" if (cur and (cur == g.name or cur == str(g.group_id))) else ""
        print(f"  [{i}] {g.name}  (id={g.group_id}){mark}")
    print("  [0] 汇总目录（显示所有网盘，仅用于浏览；根目录不能直接写入）")
    try:
        s = input("请选择要作为盘符根目录的网盘序号: ").strip()
    except (EOFError, KeyboardInterrupt):
        return 1
    if s == "0":
        value, desc = "*", "汇总目录"
    else:
        try:
            g = groups[int(s) - 1]
        except (ValueError, IndexError):
            print("无效的序号。")
            return 1
        value, desc = g.name, g.name

    with open(config_path, "r", encoding="utf-8") as f:
        text = f.read()
    text = _replace_config_key(text, "root_group", f"root_group = {_toml_escape(value)}", "mount")
    with open(config_path, "w", encoding="utf-8") as f:
        f.write(text)
    print(f"✅ 已设置根目录为：{desc}")
    print("   请先选择 [2] 停止服务，再选择 [1] 启动服务，新的设置才会生效。")
    return 0


# --------------------------------------------------------------------------- #
# 开机自启（登录后在后台静默运行 serve，无窗口）
# --------------------------------------------------------------------------- #
def _startup_dir() -> str:
    appdata = os.environ.get("APPDATA", "")
    return os.path.join(appdata, "Microsoft", "Windows", "Start Menu", "Programs", "Startup")


def _startup_vbs() -> str:
    return os.path.join(_startup_dir(), "WpsMountAutoStart.vbs")


def _serve_command() -> str:
    if getattr(sys, "frozen", False):
        return '"%s" serve' % sys.executable
    return '"%s" "%s" serve' % (sys.executable, os.path.join(BASE_DIR, "app.py"))


def is_autostart_installed() -> bool:
    return os.path.isfile(_startup_vbs())


def install_autostart() -> str:
    cmd = _serve_command().replace('"', '""')
    lines = [
        'Set sh = CreateObject("WScript.Shell")',
        'sh.CurrentDirectory = "%s"' % BASE_DIR,
        'sh.Run "%s", 0, False' % cmd,
    ]
    path = _startup_vbs()
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="mbcs") as f:
        f.write("\r\n".join(lines) + "\r\n")
    return path


def uninstall_autostart() -> bool:
    path = _startup_vbs()
    if os.path.isfile(path):
        os.remove(path)
        return True
    return False


def toggle_autostart() -> None:
    if is_autostart_installed():
        uninstall_autostart()
        print("✅ 已关闭开机自启。")
    else:
        try:
            path = install_autostart()
            print("✅ 已开启开机自启：下次登录 Windows 后会在后台静默运行服务（无窗口）。")
            print(f"   启动项文件：{path}")
            print("   提示：请在 RaiDrive 里勾选『开机启动 / Start with Windows』，")
            print("         这样开机后会自动把 Z: 挂回来，基本等同 OneDrive 效果。")
        except Exception as exc:  # noqa: BLE001
            print(f"❌ 设置开机自启失败：{exc}")


def open_config_folder() -> None:
    try:
        if sys.platform.startswith("win"):
            os.startfile(BASE_DIR)  # noqa: S606
        else:
            print(f"配置目录：{BASE_DIR}")
    except Exception as exc:
        print(f"打开目录失败：{exc}（目录：{BASE_DIR}）")


# --------------------------------------------------------------------------- #
# 命令行 serve（阻塞）
# --------------------------------------------------------------------------- #
def serve(cfg: dict) -> int:
    from cheroot import wsgi

    provider = WpsProvider(
        build_client(cfg),
        cache_ttl=int(cfg.get("behavior", {}).get("cache_ttl", 20) or 20),
        root_group=_root_group(cfg),
    )
    app = WsgiDAVApp(build_wsgidav_config(cfg, provider))
    host = cfg.get("server", {}).get("host", "127.0.0.1")
    port = int(cfg.get("server", {}).get("port", 8705))
    threads = int(cfg.get("server", {}).get("num_threads", 16) or 16)
    server = wsgi.Server((host, port), app, numthreads=threads, server_name="wps-webdav", timeout=120)
    print(f"WPS 网盘 WebDAV 已启动： http://{host}:{port}/    （Ctrl+C 停止）")
    try:
        server.start()
    except KeyboardInterrupt:
        print("\n正在停止……")
        server.stop()
    return 0


# --------------------------------------------------------------------------- #
# 交互式菜单（单入口）
# --------------------------------------------------------------------------- #
def _status_line(cfg: dict, ctrl: ServerController) -> str:
    login = "已登录" if has_login(cfg) else "未登录"
    svc = f"运行中 {ctrl._url()}" if ctrl.running else "已停止"
    return f"登录状态：{login}    │    服务：{svc}"


def interactive(config_path: str = DEFAULT_CONFIG, personal: bool = False) -> int:
    _setup_console()
    print("=" * 60)
    print(f"  WPS 网盘挂载工具  v{VERSION}   单一入口")
    print("=" * 60)

    cfg = load_config(config_path, create=True)

    # 第一次启动：未登录则自动进入登录
    if not has_login(cfg):
        print("\n👋 首次使用：需要登录你的 WPS 账号。")
        print("   即将打开浏览器，请在弹出的窗口里完成登录……\n")
        do_login(config_path, personal=personal)
        cfg = load_config(config_path, create=True)

    ctrl = ServerController()
    try:
        while True:
            cfg = load_config(config_path, create=True)
            print("\n" + "-" * 60)
            print("  " + _status_line(cfg, ctrl))
            print("-" * 60)
            print("  [1] 启动服务       （挂载盘符前必须启动）")
            print("  [2] 停止服务")
            print("  [3] 重新登录       （Cookie 过期时用）")
            print("  [4] 退出登录       （清除本机保存的凭证）")
            print("  [5] 自检           （检查登录是否有效）")
            print("  [6] 设置挂载密码   （RaiDrive/映射时使用）")
            print("  [7] 挂载为 Z 盘     （需管理员；或改用 RaiDrive）")
            print("  [8] 打开配置文件夹")
            print("  [9] 选择挂载的网盘   （默认：我的云文档；根目录可写）")
            print(f"  [10] 开机自启（后台） （当前：{'已开启' if is_autostart_installed() else '未开启'}）")
            print("  [0] 退出程序")
            try:
                choice = input("\n请输入序号后回车: ").strip()
            except (EOFError, KeyboardInterrupt):
                print()
                break

            if choice == "1":
                if not has_login(cfg):
                    print("❌ 尚未登录，请先选择 [3] 登录。")
                    continue
                try:
                    url = ctrl.start(cfg)
                    print(f"✅ 服务已启动：{url}")
                    print("   保持本窗口打开即服务不中断；可去『此电脑』/RaiDrive 挂载。")
                except Exception as exc:  # noqa: BLE001
                    print(f"❌ 启动失败：{exc}")
            elif choice == "2":
                ctrl.stop()
                print("✅ 服务已停止。")
            elif choice == "3":
                do_login(config_path, personal=personal)
            elif choice == "4":
                ctrl.stop()
                do_logout(config_path)
            elif choice == "5":
                run_check(cfg)
            elif choice == "6":
                do_set_password(config_path)
            elif choice == "7":
                if not ctrl.running:
                    print("⚠️ 请先选择 [1] 启动服务，再进行挂载。")
                do_mount(config_path)
            elif choice == "8":
                open_config_folder()
            elif choice == "9":
                do_choose_group(config_path)
            elif choice == "10":
                toggle_autostart()
            elif choice == "0":
                break
            else:
                print("无效的序号，请重新输入。")
    finally:
        ctrl.stop()
    print("\n👋 已退出。服务已停止。")
    return 0


# --------------------------------------------------------------------------- #
# 入口
# --------------------------------------------------------------------------- #
_USAGE = """WPS 网盘挂载工具

双击直接运行（无参数）= 打开交互式菜单（推荐）。

命令行用法：
  WpsMount.exe                 打开交互式菜单
  WpsMount.exe serve           直接启动 WebDAV 服务（前台阻塞）
  WpsMount.exe check           自检
  WpsMount.exe login           打开浏览器登录并写入配置
  WpsMount.exe logout          退出登录（清除凭证）
  WpsMount.exe set-password    设置挂载密码
  WpsMount.exe login --personal   个人版
  通用：--config <路径>  指定配置文件
"""


def main(argv=None) -> int:
    _setup_console()
    argv = list(sys.argv[1:] if argv is None else argv)

    # 提取 --config / --personal
    config_path = DEFAULT_CONFIG
    personal = False
    rest = []
    i = 0
    while i < len(argv):
        a = argv[i]
        if a == "--config" and i + 1 < len(argv):
            config_path = argv[i + 1]
            i += 2
            continue
        if a == "--personal":
            personal = True
            i += 1
            continue
        rest.append(a)
        i += 1

    cmd = rest[0] if rest else None
    # 兼容旧写法
    alias = {"--check": "check", "--login": "login", "--help": "help", "-h": "help"}

    if cmd is None or cmd in ("menu", "interactive"):
        return interactive(config_path, personal)
    if cmd == "login" or cmd == "--login":
        return do_login(config_path, personal)
    if cmd == "logout" or cmd == "--logout":
        return do_logout(config_path)
    if cmd == "check" or cmd == "--check":
        return run_check(load_config(config_path))
    if cmd == "serve":
        return serve(load_config(config_path))
    if cmd == "set-password":
        return do_set_password(config_path)
    if cmd == "mount":
        return do_mount(config_path)
    if cmd in ("help", "--help", "-h"):
        print(_USAGE)
        return 0
    if cmd == "--login-selftest":
        from login_wizard import self_test

        return self_test()

    print(f"未知命令：{cmd}\n")
    print(_USAGE)
    return 1


if __name__ == "__main__":
    raise SystemExit(main())
