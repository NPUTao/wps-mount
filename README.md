# WpsMount — 把 WPS 云盘变成本地磁盘

<p>
<b>中文</b> ·
<a href="#english-intro">English</a>
</p>

把 **WPS 365 云盘（校园企业版/教育版）** 挂载成 Windows 本地磁盘：像 C:/D: 一样在资源管理器里直接读写网盘文件，**按需流式读写、不占用本地空间**。支持 WinFsp「本地磁盘」模式（体验与 C: 盘一致）与 WebDAV 网络盘模式（免驱动）。

> ⚠️ 本项目依赖 WPS 网页端使用的**非官方逆向接口**。WPS 改版可能导致失效；Cookie 过期需重新登录。请遵守你所在学校/企业的使用条款，重要数据请勿只存于此。

---

## 特性

- 🖥 **本地磁盘体验**：基于 WinFsp，挂载后与 C: 盘同款图标/操作，Explorer 直接拖拽上传、双击播放
- 🗂 **多盘 + 目录级挂载**：可视化目录树点选任意云端目录（组/子目录）挂载为独立盘符，名称即卷标；支持 `+` 并列多根
- 🎬 **流式播放**：视频等大文件仅内存预读缓冲（16MB），不落盘；拖进度条不卡
- 🛡 **防卡死设计**：下载停滞超时、后台删除队列（带超时）、墓碑防"复活"、上传/下载状态日志可见
- 🧠 **内存友好**：文件关闭即释放预读缓冲；隐藏到托盘时修剪工作集；日志框自动裁剪
- 🫥 **托盘常驻**：点 ✕ 最小化到托盘后台运行（挂载不中断），单击恢复，右键菜单退出
- 🌐 **中英双语**：设置页一键切换，即时生效
- 🚀 **一键升级**：检查更新含 NuGet 组件 + 逆向接口探活；一键升级全部组件 → 编译 → 部署 → 重启
- 🧹 **缓存管理**：上传暂存/回收站占用常驻显示、可配置存放目录、一键清理
- 🔧 **可调参数**：限速、目录缓存 TTL、下载停滞超时、删除超时等全部进设置页

## 快速开始

**方式一（推荐，无需编译）**：从 [Releases](https://github.com/NPUTao/wps-mount/releases) 下载 `WpsMount-v1.0.0-Setup.zip` → 解压 → 双击 `install.bat`：
- 自动复制程序到 `Program Files\WpsMount`
- 自动检测 WinFsp 驱动（未装会询问是否打开官网下载）
- 可选创建桌面快捷方式
- 安装完成后运行 `WpsMount.exe`，首次自动弹浏览器登录 WPS

**方式二（源码运行）**：
1. 安装 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) 和 [WinFsp](https://winfsp.dev/)（本地磁盘模式需要）
2. 运行 `desktop\WpsMount.exe`（或 `powershell -File desktop\build.ps1` 自行编译到 dist-net\）

**使用**：主页点【▶ 启动服务】→【💻 一键挂载】（挂载需管理员权限，自动弹 UAC）→ 资源管理器像本地盘一样使用。更细的挂载管理：左侧【挂载管理】页 → 目录树点选目录 →【➕ 挂载此目录】→ 保存 → 断开重挂生效。

## 构建

```powershell
cd desktop
powershell -File build.ps1        # 编译发布到 dist-net\
powershell -File upgrade.ps1       # 一键升级全部 NuGet 组件 → 编译 → 部署 → 重启
```

- 依赖 SDK：.NET 8 (net8.0, win-x64)
- 自测：`dist-net\WpsMount.exe selftest`（33 项协议/挂载测试）

## 目录结构

| 路径 | 说明 |
|---|---|
| `desktop/` | **C# 桌面版（主版本）**：Avalonia UI + WinFsp 挂载 + WebDAV 服务 |
| `desktop/Wps.cs` | WPS 逆向接口客户端（登录/列表/上传/下载/删除） |
| `desktop/FspFs.cs` | WinFsp 文件系统（Read 预读缓冲、墓碑、回收站、后台上传） |
| `desktop/Dav.cs` | 内置 WebDAV 服务（网络盘模式 / RaiDrive） |
| 根目录 `*.py` | 早期 Python 版（保留作参考） |

## 开源组件使用

| 组件 | 许可证 | 用途 |
|---|---|---|
| [Avalonia](https://github.com/AvaloniaUI/Avalonia) (11/12) | MIT | 跨平台 UI 框架（含 Fluent 主题、Inter 字体 SIL OFL） |
| [winfsp.net](https://github.com/winfsp/winfsp) | GPLv3 (WinFsp) / MIT (.NET 封装) | Windows 用户态文件系统（本地磁盘挂载） |
| [SkiaSharp](https://github.com/mono/SkiaSharp) | MIT | 渲染与托盘图标绘制 |

本项目自身以 MIT 许可证发布（见 [LICENSE](LICENSE)）。感谢以上项目。

## 免责声明

- 本项目**非 WPS 官方产品**，与金山办公无任何关联；使用的是网页端逆向接口，**随时可能因 WPS 改版而失效**。
- 仅供个人学习与技术研究，**禁止用于任何商业用途或违规用途**；请遵守你所在学校/企业的相关规定。
- 通过本工具对网盘内容的一切操作（上传/删除/修改）均由你本人完成，**数据风险自担**；重要数据请自行备份。
- 作者不对因使用本工具导致的任何直接或间接损失（包括但不限于账号限制、数据丢失）承担责任。
- 下载/使用即视为你已阅读并同意以上条款；否则请立即停止使用并删除。

---

## English Intro

Mount your **WPS 365 cloud drive (education/business edition)** as a native Windows local disk — read/write files directly in Explorer, streamed on demand with zero local space. WinFsp-based local-disk mode (feels exactly like C:) with a WebDAV fallback.

> ⚠️ Relies on **unofficial reverse-engineered web APIs** of WPS Office. May break when WPS updates; cookies expire and need re-login. Comply with your school/company terms. Do not treat it as your only copy of important data.

**Features**: multi-drive & folder-level mounting from a visual tree · streaming playback · anti-hang design (stall timeouts, background delete queue, tombstones) · memory-friendly (buffers freed on close, working-set trim on tray) · tray-resident · bilingual UI (中文/English) · one-click component upgrade · configurable cache dir & speed limits.

**Disclaimer**: This is NOT an official WPS product and has no affiliation with Kingsoft. For personal study and technical research only — no commercial use. All operations go through your own account at your own risk; the author is not liable for any loss. Using this project means you accept these terms.

---

## License

MIT © the WpsMount contributors. WinFsp is GPLv3 — see its own license.
