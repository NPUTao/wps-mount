using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.IO;
using System.Text;
using WpsMount;

namespace WpsMount.Wui.Pages
{
    /// <summary>运行日志页：打开时加载 log.txt 尾部历史 + 订阅后端日志，400ms 批量刷 UI（大量上传/下载时不打爆 UI 线程）。</summary>
    public sealed partial class LogPage : Page
    {
        private readonly StringBuilder _buf = new();
        private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(400) };
        private bool _subscribed;
        private bool _historyLoaded;

        public LogPage()
        {
            InitializeComponent();
            _tick.Tick += (_, _) => Flush();
            Loaded += (_, _) =>
            {
                if (!_subscribed)
                {
                    Backend.Log += OnLog;
                    _subscribed = true;
                }
                if (!_historyLoaded)
                {
                    _historyLoaded = true;
                    LoadHistory();
                }
                _tick.Start();
            };
            Unloaded += (_, _) => _tick.Stop();
        }

        /// <summary>加载 log.txt 尾部 200 行历史（页面只显示打开之后的日志会让人误以为没生效）。</summary>
        private void LoadHistory()
        {
            try
            {
                if (!File.Exists(Paths.LogFile)) return;
                var lines = File.ReadAllLines(Paths.LogFile);
                if (lines.Length == 0) return;
                var tail = lines.Length > 200 ? lines[^200..] : lines;
                LogBox.Text = "……（仅显示最近 200 行，完整内容见 log.txt）……" + Environment.NewLine +
                              string.Join(Environment.NewLine, tail) + Environment.NewLine;
                LogBox.SelectionStart = LogBox.Text.Length;
            }
            catch { }
        }

        private void OnLog(string line)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                lock (_buf) _buf.AppendLine(line);
            });
        }

        private void Flush()
        {
            string chunk;
            lock (_buf)
            {
                if (_buf.Length == 0) return;
                chunk = _buf.ToString();
                _buf.Clear();
            }
            LogBox.Text += chunk;
            if (LogBox.Text.Length > 262144)
                LogBox.Text = "……（已裁剪早期日志，完整内容见 log.txt）……" + Environment.NewLine +
                              LogBox.Text[(LogBox.Text.Length / 2)..];
            LogBox.SelectionStart = LogBox.Text.Length;
        }
    }
}
