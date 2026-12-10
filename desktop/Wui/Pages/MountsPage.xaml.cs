using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using WpsMount;

namespace WpsMount.Wui.Pages
{
    /// <summary>目录树节点数据（Path 为可直接用作挂载根的完整 spec）。顶层类：XAML x:DataType 不支持嵌套类型。</summary>
    public sealed class MountTreeNode
    {
        public string Name { get; set; } = "";
        public string Path { get; set; } = "";
        public long GroupId { get; set; }
        public long FolderId { get; set; }   // 0 = 组根
        public bool Loaded { get; set; }     // 子级是否已加载（懒加载）
        public override string ToString() => Name;
    }

    /// <summary>挂载管理页：左云端目录树（懒加载）→ 中加入清单 → 右清单行编辑保存。逻辑从旧 Avalonia MainWindow 移植。</summary>
    public sealed partial class MountsPage : Page
    {
        public MountsPage()
        {
            InitializeComponent();
            Loaded += (_, _) => { BuildMountRows(); _ = RefreshMountTreeAsync(); };
        }

        // ---------------- 左：目录树 ----------------

        private async Task RefreshMountTreeAsync()
        {
            if (string.IsNullOrWhiteSpace(Backend.Config.Cookie))
            { TxtTreeSel.Text = "尚未登录，请先在主页登录。"; return; }
            TxtTreeSel.Text = "正在加载目录树……";
            try
            {
                Backend.EnsureBackend();
                var groups = await Backend.Client!.ListGroupsAsync();
                TreeMounts.RootNodes.Clear();
                foreach (var g in groups)
                {
                    var data = new MountTreeNode { Name = g.Name, Path = g.Name, GroupId = g.GroupId, FolderId = 0 };
                    var node = new TreeViewNode { Content = data, IsExpanded = false };
                    node.Children.Add(new TreeViewNode { Content = new MountTreeNode { Name = "…" } });
                    TreeMounts.RootNodes.Add(node);
                    _ = LoadNodeChildrenAsync(node); // 预载二级目录：展开组即可见子目录
                }
                TxtTreeSel.Text = "目录树已加载（点 ▶ 展开子目录；选中后可挂载/新建）";
            }
            catch (Exception ex) { TxtTreeSel.Text = "❌ 加载失败：" + ex.Message; }
        }

        /// <summary>懒加载：展开节点时拉取其子目录（只拉一次；刷新按钮重建整棵树）。</summary>
        private async Task LoadNodeChildrenAsync(TreeViewNode tvn)
        {
            if (tvn.Content is not MountTreeNode n || n.Loaded) return;
            n.Loaded = true;
            tvn.Children.Clear();
            try
            {
                Backend.EnsureBackend();
                var entries = await Backend.Client!.ListDirAsync(n.GroupId, n.FolderId);
                foreach (var e in entries.Where(x => x.IsDir))
                {
                    var child = new MountTreeNode
                    {
                        Name = e.Name,
                        Path = n.Path + "/" + e.Name,
                        GroupId = e.GroupId > 0 ? e.GroupId : n.GroupId,
                        FolderId = e.Id,
                    };
                    var cnode = new TreeViewNode { Content = child, IsExpanded = false };
                    cnode.Children.Add(new TreeViewNode { Content = new MountTreeNode { Name = "…" } });
                    tvn.Children.Add(cnode);
                }
                if (tvn.Children.Count == 0)
                {
                    tvn.Children.Add(new TreeViewNode { Content = new MountTreeNode { Name = "（空）" } });
                }
            }
            catch (Exception ex)
            {
                tvn.Children.Add(new TreeViewNode { Content = new MountTreeNode { Name = "⚠ " + ex.Message } });
            }
        }

        public async void TreeMounts_Expanding(TreeView sender, TreeViewExpandingEventArgs args)
        {
            if (args.Item is TreeViewNode node)
                try { await LoadNodeChildrenAsync(node); } catch { }
        }

        private MountTreeNode? SelectedTreeData()
        {
            var node = (TreeMounts.SelectedNode as TreeViewNode) ?? (TreeMounts.SelectedItem as TreeViewNode);
            return node?.Content as MountTreeNode;
        }

        public async void BtnTreeRefresh_Click(object sender, RoutedEventArgs e)
        {
            await RefreshMountTreeAsync();
        }

        public void BtnTreeMount_Click(object sender, RoutedEventArgs e)
        {
            var n = SelectedTreeData();
            if (n == null || n.Path.Length == 0)
            { TxtTreeSel.Text = "请先在左侧目录树中选中一个目录"; return; }
            AddMountRow(n.Name, n.Path, NextFreeDrive());
            TxtTreeSel.Text = "已加入清单：" + n.Path + "（记得点【保存挂载清单】）";
        }

        public async void BtnTreeNew_Click(object sender, RoutedEventArgs e)
        {
            var n = SelectedTreeData();
            if (n == null)
            { TxtTreeSel.Text = "请先在左侧目录树选中要在哪个目录下新建文件夹"; return; }

            var input = new TextBox { PlaceholderText = "名称", Width = 320 };
            var dlg = new ContentDialog
            {
                Title = "新建文件夹",
                Content = new StackPanel
                {
                    Spacing = 10,
                    Children =
                    {
                        new TextBlock { Text = $"在「{n.Path}」下新建文件夹：", TextWrapping = TextWrapping.Wrap },
                        input,
                    },
                },
                PrimaryButtonText = "确定",
                CloseButtonText = "取消",
                XamlRoot = XamlRoot,
            };
            if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
            var name = input.Text?.Trim();
            if (string.IsNullOrWhiteSpace(name)) return;
            try
            {
                Backend.EnsureBackend();
                await Backend.Client!.MkdirAsync(n.GroupId, n.FolderId, name);
                Backend.AppendLog("✅ 已创建：" + n.Path + "/" + name);
                n.Loaded = false;
                var sel = (TreeMounts.SelectedNode as TreeViewNode) ?? (TreeMounts.SelectedItem as TreeViewNode);
                if (sel != null) await LoadNodeChildrenAsync(sel);
            }
            catch (Exception ex) { Backend.AppendLog("❌ 创建失败：" + ex.Message); }
        }

        // ---------------- 右：挂载清单 ----------------

        /// <summary>按配置的挂载清单构建行（空清单时展示默认双盘供参考）。</summary>
        private void BuildMountRows()
        {
            MountRows.Children.Clear();
            var list = Backend.Config.MountList();
            foreach (var (label, root, drive) in list) AddMountRow(label, root, drive);
            if (MountRows.Children.Count == 0)
            {
                AddMountRow("个人空间", "我的企业文档", Backend.Config.Drive);
                AddMountRow("团队文档", "team", Backend.Config.DriveTeam);
            }
        }

        /// <summary>添加挂载行：名称（=卷标）| 只读目录（目录树所选）| 盘符 | 删除。</summary>
        private Grid AddMountRow(string label, string root, string drive)
        {
            var tbName = new TextBox { Text = label, PlaceholderText = "名称（挂载后即卷标）" };
            var tbRoot = new TextBox
            {
                Text = root,
                IsReadOnly = true,
                Opacity = 0.75,
                Margin = new Thickness(8, 0, 0, 0),
                PlaceholderText = "（目录树所选）",
            };
            var combo = new ComboBox { Width = 80, Margin = new Thickness(8, 0, 0, 0) };
            var drives = new List<string>();
            for (var c = 'D'; c <= 'Z'; c++) drives.Add(c + ":");
            combo.ItemsSource = drives;
            combo.SelectedIndex = Math.Max(0, drives.IndexOf(drive));
            var del = new Button { Content = "✖", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(8, 0, 0, 0) };

            var row = new Grid { Tag = root, ColumnSpacing = 0 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(tbName, 0);
            Grid.SetColumn(tbRoot, 1);
            Grid.SetColumn(combo, 2);
            Grid.SetColumn(del, 3);
            row.Children.Add(tbName);
            row.Children.Add(tbRoot);
            row.Children.Add(combo);
            row.Children.Add(del);
            del.Click += (_, _) => MountRows.Children.Remove(row);
            MountRows.Children.Add(row);
            return row;
        }

        public void BtnMountsSave_Click(object sender, RoutedEventArgs e)
        {
            var segs = new List<string>();
            foreach (var row in MountRows.Children.OfType<Grid>())
            {
                var boxes = row.Children.OfType<TextBox>().ToList();
                var tbName = boxes.FirstOrDefault();
                var tbRoot = boxes.Skip(1).FirstOrDefault();
                var combo = row.Children.OfType<ComboBox>().FirstOrDefault();
                var label = (tbName?.Text ?? "").Trim();
                var root = (tbRoot?.Text ?? "").Trim();
                var drive = combo?.SelectedItem as string ?? "";
                if (root.Length > 0 && drive.Length >= 2)
                    segs.Add((label.Length > 0 ? label + "|" : "") + root + "=" + drive);
            }
            var mounts = string.Join(";", segs);
            try
            {
                ConfigStore.SaveMounts(Paths.ConfigFile, mounts);
                Backend.ReloadConfig();
                Backend.AppendLog(mounts.Length == 0
                    ? "✅ 已保存挂载清单（空 = 默认双盘：个人空间 + 团队文档）"
                    : "✅ 已保存挂载清单：" + mounts + "（断开重挂后生效）");
            }
            catch (Exception ex) { Backend.AppendLog("❌ 保存挂载清单失败：" + ex.Message); }
        }

        /// <summary>找一个空闲盘符（从 Z: 往下找，同时避开清单里已选的盘符）。</summary>
        private string NextFreeDrive()
        {
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in MountRows.Children.OfType<Grid>())
            {
                if (row.Children.OfType<ComboBox>().FirstOrDefault()?.SelectedItem is string d)
                    used.Add(d);
            }
            for (var c = 'Z'; c >= 'D'; c--)
            {
                var d = c + ":";
                if (used.Contains(d)) continue;
                try { if (!Directory.Exists(d + "\\")) return d; } catch { return d; }
            }
            return "Z:";
        }
    }
}
