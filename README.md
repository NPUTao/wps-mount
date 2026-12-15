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
- 🧰 **升级脚本**：`upgrade.ps1` 一键 编译 → 部署 → 重启（部署到运行目录，编译失败自动中止）
- 🧹 **缓存管理**：上传暂存/回收站占用常驻显示、可配置存放目录、一键清理
- 🔧 **可调参数**：限速、目录缓存 TTL、下载停滞超时、删除超时等全部进设置页

## 快速开始

**方式一（推荐，无需编译）**：从 [Releases](https://github.com/NPUTao/wps-mount/releases) 下载安装包：

- **`WpsMount-v2.2.2-Setup.exe`（传统安装向导）**：双击 → 下一步 → 下一步 → 完成。自动安装到 `Program Files\WpsMount`，可选桌面快捷方式、开机自动挂载；内置 WinFsp 检测（未装会引导到官方下载页）
- **`WpsMount-v2.2.2-win-x64.zip`（绿色版）**：解压即用

安装完成后运行 `WpsMount.exe`，首次自动弹浏览器登录 WPS。

### v2.2.1 / v2.2.2 修复

- **登录无反应**：登录成功后 Cookie 未持久化（`SaveAuth` 从未被调用）已修复；配置/日志改存可写目录（exe 目录不可写时自动迁移到 `%APPDATA%\WpsMount`，解决安装到 Program Files 后普通用户无权限导致 UI 全部无响应）；浏览器探测扩展注册表 App Paths 与用户级 Edge；登录结果主页弹窗可见反馈
- **第三方下载器兼容**（QQ/奶牛快传等直接下载到云盘不再报错）：
  - 同一路径多句柄共享同一数据流，写入串行化，最后句柄关闭才提交上传
  - **写完可读回校验**：本地暂存流改为 ReadWrite 打开（此前 Write-only，下载器写后读回 hash/大小必失败——批量下载失败的直接原因之一）
  - **并发解析合并（singleflight）**：下载器并发创建几十个文件时 groups/目录列表只发一次云端请求，不再触发 WPS 限流导致整批失败
  - **回调异常兜底**：Create/Open/GetSecurityByName 等网络异常不再裸抛（WinFsp 内部错误且无日志），统一返回可重试错误码并记日志，失败原因可见
  - 写中途再次打开文件可见；预分配（SetAllocationInfo）不再伪造 EOF

**方式二（源码运行）**：
1. 安装 [VS 2022 Build Tools](https://visualstudio.microsoft.com/zh-hans/downloads/)（需含 MSBuild——WinUI PRI 任务依赖）与 [WinFsp](https://winfsp.dev/)（本地磁盘模式需要）
2. `powershell -File desktop\build.ps1` 编译到 `desktop\dist-net\`，运行 `dist-net\WpsMount.exe`

**使用**：主页点【💻 一键挂载】（WinFsp 本地磁盘模式无需先启动服务；网络盘模式需先【▶ 启动服务】。挂载需管理员权限，自动弹 UAC）→ 资源管理器像本地盘一样使用。更细的挂载管理：【挂载管理】页 → 目录树点选目录 →【加入挂载清单】→【💾 保存挂载清单】→ 断开重挂生效。

## 构建

```powershell
cd desktop
powershell -File build.ps1            # MSBuild 编译 WinUI 前端 → dist-net\
powershell -File make-setup.ps1       # 生成绿色版 zip → release\
powershell -File build-installer.ps1  # Inno Setup 打包传统安装向导 → release\WpsMount-v*-Setup.exe
powershell -File upgrade.ps1          # 编译 → 部署到运行目录 → 重启（-RunDir 指定目录）
```

- 依赖：VS 2022 Build Tools（含 MSBuild）+ .NET 8 SDK；打包安装器另需 [Inno Setup 6](https://jrsoftware.org/isinfo.php)

## 目录结构

| 路径 | 说明 |
|---|---|
| `desktop/` | **C# 桌面版（主版本）**：WinUI 3 前端 + WinFsp 挂载 + WebDAV 服务 |
| `desktop/Wui/` | WinUI 3 前端：主页 / 挂载管理 / 运行日志 / 设置 + 托盘常驻 |
| `desktop/Wps.cs` | WPS 逆向接口客户端（登录/列表/上传/下载/删除） |
| `desktop/FspFs.cs` | WinFsp 文件系统（Read 预读缓冲、墓碑、回收站、后台上传） |
| `desktop/Dav.cs` | 内置 WebDAV 服务（网络盘模式 / RaiDrive） |
| `desktop/setup.iss` | Inno Setup 6 传统安装向导脚本（含简体中文语言包 `Languages/`） |

## 开源组件使用

| 组件 | 许可证 | 用途 |
|---|---|---|
| [Windows App SDK](https://github.com/microsoft/WindowsAppSDK) | MIT | WinUI 3 UI 框架 |
| [winfsp.net](https://github.com/winfsp/winfsp) | GPLv3 (WinFsp) / MIT (.NET 封装) | Windows 用户态文件系统（本地磁盘挂载） |
| [H.NotifyIcon](https://github.com/HavenDV/H.NotifyIcon) | MIT | 托盘图标 |
| [Inno Setup](https://github.com/jrsoftware/issrc) | Inno Setup License | 安装向导（仅构建时使用，不随程序分发） |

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

**Features**: multi-drive & folder-level mounting from a visual tree · streaming playback · anti-hang design (stall timeouts, background delete queue, tombstones) · memory-friendly (buffers freed on close, working-set trim on tray) · tray-resident · bilingual UI (中文/English) · classic setup wizard & portable zip · configurable cache dir & speed limits.

**Disclaimer**: This is NOT an official WPS product and has no affiliation with Kingsoft. For personal study and technical research only — no commercial use. All operations go through your own account at your own risk; the author is not liable for any loss. Using this project means you accept these terms.

---

## License

MIT © the WpsMount contributors. WinFsp is GPLv3 — see its own license.
