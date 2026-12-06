# -*- mode: python ; coding: utf-8 -*-
"""PyInstaller 打包配置：把 WPS WebDAV 后端打成单文件 exe。

用法（由 build.ps1 调用）：
    python -m PyInstaller --noconfirm --clean wps-mount.spec
"""
from PyInstaller.utils.hooks import collect_all

datas = []
binaries = []
hiddenimports = []

# wsgidav 的目录浏览页面、cheroot 的部分子模块等不是通过普通 import 静态可见，
# 用 collect_all 把它们的数据文件与隐藏导入一并收进来。
for package in ("wsgidav", "cheroot", "websocket"):
    pkg_datas, pkg_binaries, pkg_hiddenimports = collect_all(package)
    datas += pkg_datas
    binaries += pkg_binaries
    hiddenimports += pkg_hiddenimports

a = Analysis(
    ["app.py"],
    pathex=[],
    binaries=binaries,
    datas=datas,
    hiddenimports=hiddenimports,
    hookspath=[],
    hooksconfig={},
    runtime_hooks=[],
    excludes=[],
    noarchive=False,
    optimize=0,
)

pyz = PYZ(a.pure)

exe = EXE(
    pyz,
    a.scripts,
    a.binaries,
    a.datas,
    [],
    name="WpsMount",
    debug=False,
    bootloader_ignore_signals=False,
    strip=False,
    upx=False,
    console=True,
    disable_windowed_traceback=False,
    argv_emulation=False,
    target_arch=None,
    codesign_identity=None,
    entitlements_file=None,
)
