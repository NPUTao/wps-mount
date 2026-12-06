# -*- coding: utf-8 -*-
"""共享的默认配置模板（app.py 与 login_wizard.py 共用）。"""

DEFAULT_CONFIG_TEMPLATE = """\
# WPS 网盘挂载 —— 配置文件（首次运行自动生成，请按需填写）
[server]
host = "127.0.0.1"
port = 8705
num_threads = 16

[webdav]
username = "wps"
password = "change-me-please"

[auth]
mode = "business"
cookie = ""
user_agent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36"
company_id = 0

[behavior]
cache_ttl = 20
http_timeout = 60

[mount]
# 挂载到盘符根目录时，直接显示哪个网盘：
#   ""  = 自动（优先「我的云文档」，否则第一个网盘）——推荐，根目录可写
#   "*" = 汇总目录（列出所有网盘，根目录不可写）
#   也可以填网盘名字或 id
root_group = ""
"""
