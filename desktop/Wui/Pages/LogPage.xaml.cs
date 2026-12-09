using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Text;

namespace WpsMount.Wui.Pages
{
    /// <summary>运行日志页：订阅后端日志，400ms 批量刷 UI（大量上传/下载时不打爆 UI 线程）。</summary>
    public sealed partial class LogPage : Page
    {
        private readonly StringBuilder _buf = new();
        private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(400) };
        private bool _subscribed;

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
                _tick.Start();
            };
            Unloaded += (_, _) => _tick.Stop();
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
