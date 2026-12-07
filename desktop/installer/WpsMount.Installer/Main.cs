using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace WpsMountSetup
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new InstallForm());
        }
    }

    internal sealed class InstallForm : Form
    {
        private readonly TextBox _dir = new TextBox();
        private readonly CheckBox _desktop = new CheckBox();
        private readonly CheckBox _autostart = new CheckBox();
        private readonly Label _winfsp = new Label();
        private readonly Button _install = new Button();
        private readonly TextBox _log = new TextBox();

        public InstallForm()
        {
            Text = "WPS 网盘挂载 安装向导 v2.1.0";
            Size = new Size(580, 430);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;

            var title = new Label
            {
                Text = "WPS 网盘挂载  安装向导",
                Font = new Font("Microsoft YaHei UI", 14, FontStyle.Bold),
                Location = new Point(24, 18), AutoSize = true
            };
            var hint = new Label
            {
                Text = "把 WPS 云盘挂载为本地磁盘：像 C: 盘一样在资源管理器里读写网盘文件。",
                ForeColor = Color.Gray, Location = new Point(26, 52), AutoSize = true
            };
            var lDir = new Label { Text = "安装位置：", Location = new Point(24, 84), AutoSize = true };
            _dir.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WpsMount");
            _dir.Location = new Point(108, 80);
            _dir.Width = 430;
            _desktop.Text = "创建桌面快捷方式";
            _desktop.Checked = true;
            _desktop.Location = new Point(24, 114); _desktop.AutoSize = true;
            _autostart.Text = "开机自动启动并挂载云盘";
            _autostart.Location = new Point(24, 140); _autostart.AutoSize = true;
            _winfsp.Location = new Point(24, 170); _winfsp.AutoSize = true;
            _install.Text = "开始安装";
            _install.Location = new Point(24, 202);
            _install.Size = new Size(130, 36);
            _log.Location = new Point(24, 248);
            _log.Size = new Size(514, 130);
            _log.ReadOnly = true;
            _log.Multiline = true;
            _log.ScrollBars = ScrollBars.Vertical;
            _log.Font = new Font("Consolas", 9);
            _log.BackColor = Color.FromArgb(246, 248, 250);

            Controls.AddRange(new Control[] { title, hint, lDir, _dir, _desktop, _autostart, _winfsp, _install, _log });
            AcceptButton = _install;

            Load += (s, e) =>
            {
                var ok = WinFspInstalled();
                _winfsp.Text = ok
                    ? "✔  已检测到 WinFsp 驱动（本地磁盘模式可用）"
                    : "⚠  未检测到 WinFsp 驱动——本地磁盘模式需要它（不装也能用，会退回网络盘模式）";
                _winfsp.ForeColor = ok ? Color.Green : Color.DarkOrange;
            };
            _install.Click += (s, e) => _ = InstallAsync();
        }

        private void Log(string m) { _log.AppendText(m + Environment.NewLine); }

        private static bool WinFspInstalled()
        {
            foreach (var key in new[] { @"SOFTWARE\WOW6432Node\WinFsp", @"SOFTWARE\WinFsp" })
            {
                try { using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(key)) { if (k != null) return true; } }
                catch { }
            }
            return false;
        }

        private async Task InstallAsync()
        {
            _install.Enabled = false;
            try
            {
                var dir = _dir.Text.Trim();
                if (string.IsNullOrWhiteSpace(dir)) { MessageBox.Show(this, "请填写安装位置", "提示"); return; }
                Directory.CreateDirectory(dir);
                Log("[1/3] 正在解压程序文件……");
                var asm = Assembly.GetExecutingAssembly();
                await Task.Run(() =>
                {
                    using (var stream = asm.GetManifestResourceStream("WpsMountSetup.payload.zip"))
                    using (var za = new ZipArchive(stream))
                    {
                        foreach (var entry in za.Entries)
                        {
                            if (string.IsNullOrEmpty(entry.Name)) continue; // 目录项
                            var target = Path.Combine(dir, entry.FullName.Replace('/', Path.DirectorySeparatorChar));
                            Directory.CreateDirectory(Path.GetDirectoryName(target) ?? dir);
                            entry.ExtractToFile(target, true);
                        }
                    }
                });
                Log("    ✔ 程序文件已安装到 " + dir);

                Log("[2/3] 创建快捷方式……");
                var exe = Path.Combine(dir, "WpsMount.exe");
                if (_desktop.Checked)
                {
                    CreateShortcut(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "WPS 网盘挂载", exe, "");
                    Log("    ✔ 已创建桌面快捷方式");
                }
                if (_autostart.Checked)
                {
                    var startup = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
                    CreateShortcut(startup, "WPS 网盘挂载", exe, "autostart");
                    Log("    ✔ 已设置开机自启（自动挂载全部盘）");
                }

                Log("[3/3] WinFsp 驱动检查……");
                if (!WinFspInstalled())
                {
                    Log("    ⚠ 未检测到 WinFsp 驱动（本地磁盘挂载模式需要）");
                    var r = MessageBox.Show(this,
                        "未检测到 WinFsp 驱动。\n\n本地磁盘挂载模式需要它（装一次即可）。\n不安装也能用：程序会自动退回网络盘模式。\n\n现在打开 WinFsp 官网下载吗？",
                        "WinFsp 驱动", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                    if (r == DialogResult.Yes) Process.Start("https://winfsp.dev/rel/");
                }
                else Log("    ✔ WinFsp 驱动已就绪");

                Log("✔ 安装完成！运行 WpsMount.exe，首次会自动打开浏览器登录 WPS。");
                MessageBox.Show(this, "安装完成！\n\n运行 WpsMount.exe，首次会自动打开浏览器登录 WPS。\n\n提示：往挂载盘里新建文件时，请使用【挂载管理】页配置的具体目录（盘根的聚合视图是只读的）。",
                    "完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                Log("❌ 安装失败：" + ex.Message);
                MessageBox.Show(this, "安装失败：" + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally { _install.Enabled = true; }
        }

        private static void CreateShortcut(string folder, string name, string target, string arguments)
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            dynamic shell = Activator.CreateInstance(shellType);
            dynamic lnk = shell.CreateShortcut(Path.Combine(folder, name + ".lnk"));
            lnk.TargetPath = target;
            lnk.WorkingDirectory = Path.GetDirectoryName(target);
            lnk.Arguments = arguments;
            lnk.Save();
        }
    }
}
