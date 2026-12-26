using AiAndroid.Core;
using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AiAndroid.Desktop;

public sealed class ManagerWindow : Window
{
    private readonly App app;
    private readonly StackPanel rows = new();
    private readonly StackPanel tabs = new() { Orientation = Orientation.Horizontal };
    private readonly TextBox search = new() { Width = 235, Padding = new Thickness(32,8,24,8), ToolTip = "按名称、项目、别名或编号搜索  Ctrl+F" };
    private readonly TextBlock feedback = new() { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightSalmon };
    private readonly TextBlock hostMemory = Label("", size: 12);
    private readonly HashSet<string> expanded = new();
    private readonly List<Action> meters = new();
    private readonly System.Windows.Threading.DispatcherTimer refreshMeters = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly Brush muted, accent, surface;
    private int filter, scheduled;
    private bool compact, stacked;
    public bool PermitClose { get; set; }

    private static TextBlock Label(string text, Brush? brush = null, double size = 13, bool bold = false)
    {
        var value = new TextBlock { Text = text, FontSize = size, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal };
        if (brush != null) value.Foreground = brush;
        return value;
    }

    private static TextBlock Glyph(string glyph, Brush brush, int size) => new() {
        FontFamily = new FontFamily("Segoe MDL2 Assets"), Text = glyph, FontSize = size, Foreground = brush,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };

    public ManagerWindow(App app)
    {
        this.app = app;
        Style = (Style)app.FindResource(typeof(Window));
        muted = (Brush)app.FindResource("Muted"); accent = (Brush)app.FindResource("Accent"); surface = (Brush)app.FindResource("Surface");
        Title = "简模拟器 0.1.25 · 实例管理"; Width = 1180; Height = 680; MinWidth = 760; MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var root = new DockPanel { Margin = new Thickness(26,24,26,16), UseLayoutRounding = true };
        var header = new DockPanel { Margin = new Thickness(0,0,0,22) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        actions.Children.Add(Button("AI 接入说明", () => { Process.Start(new ProcessStartInfo(Path.Combine(app.Manager.Root,"AI接入说明.md")) { UseShellExecute = true }); return Task.CompletedTask; }));
        actions.Children.Add(Button("解包备份", async () => {
            var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "简模拟器备份|*.zip", InitialDirectory = Path.Combine(app.Manager.DataRoot, "备份") };
            if (dialog.ShowDialog(this) != true) return;
            string path = dialog.FileName;
            feedback.Text = "正在校验并解包，不覆盖已有实例…";
            string result = await Task.Run(() => DeviceArchive.Extract(path, Path.Combine(app.Manager.DataRoot, "恢复")));
            feedback.Text = "已校验并解包到独立目录，未注册为实例。";
            Process.Start(new ProcessStartInfo(result) { UseShellExecute = true });
        }));

        actions.Children.Add(Button("＋ 新建实例", async () => {
            var dialog = new ConfigWindow(null) { Owner = this };
            if (dialog.ShowDialog() == true) {
                var d = await app.Manager.CreateAsync(dialog.DeviceName, dialog.Cores, dialog.MemoryMb, dialog.ScreenWidth, dialog.ScreenHeight, densityDpi: dialog.DensityDpi, osVersion: dialog.OsVersion, renderer: dialog.Renderer, frameLimit: dialog.FrameLimit, backgroundSaver: dialog.BackgroundSaver);
                await app.Manager.DispatchAsync("configure", new JsonObject { ["instanceId"] = d.Id, ["idleSeconds"] = dialog.IdleSeconds }, false);
            }
        }, true));
        DockPanel.SetDock(actions, Dock.Right); header.Children.Add(actions);
        var brand = new StackPanel { Orientation = Orientation.Horizontal };
        brand.Children.Add(new Border { Width = 40, Height = 40, CornerRadius = new CornerRadius(11), Background = accent,
            Child = Glyph("\uE8CC", Brushes.Black, 23), Margin = new Thickness(0,0,13,0) });
        brand.Children.Add(Label("实例管理", size: 24, bold: true));
        header.Children.Add(brand); DockPanel.SetDock(header, Dock.Top); root.Children.Add(header);
        var filters = new DockPanel { Margin = new Thickness(0,0,0,16) };
        var searchBox = new Grid();
        searchBox.Children.Add(search);
        var lens = Glyph("\uE721", muted, 14);
        lens.HorizontalAlignment = HorizontalAlignment.Left; lens.Margin = new Thickness(10,0,0,0); lens.IsHitTestVisible = false;
        searchBox.Children.Add(lens);
        var hint = Label("搜索实例或项目", muted); hint.Margin = new Thickness(33,0,0,0); hint.IsHitTestVisible = false;
        searchBox.Children.Add(hint);
        var clear = Button("×", () => { search.Clear(); search.Focus(); return Task.CompletedTask; });
        clear.HorizontalAlignment = HorizontalAlignment.Right; clear.Background = Brushes.Transparent; clear.Padding = new Thickness(5,0,5,0);
        clear.Visibility = Visibility.Collapsed; clear.ToolTip = "清空搜索"; searchBox.Children.Add(clear);
        search.TextChanged += (_, _) => {
            hint.Visibility = search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            clear.Visibility = search.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            Refresh();
        };
        PreviewKeyDown += (_, e) => {
            if (e.Key == System.Windows.Input.Key.F && System.Windows.Input.Keyboard.Modifiers == System.Windows.Input.ModifierKeys.Control) {
                search.Focus(); search.SelectAll(); e.Handled = true;
            } else if (e.Key == System.Windows.Input.Key.Escape && search.IsKeyboardFocused) search.Clear();
        };
        DockPanel.SetDock(searchBox, Dock.Right); filters.Children.Add(searchBox); filters.Children.Add(tabs);
        DockPanel.SetDock(filters, Dock.Top); root.Children.Add(filters);
        var footer = new DockPanel { Margin = new Thickness(0,10,0,0) };
        var exit = Button("退出", app.ExitSafelyAsync); exit.Foreground = muted; exit.Background = Brushes.Transparent;
        DockPanel.SetDock(exit, Dock.Right); footer.Children.Add(exit);
        var version = Label("简模拟器   v0.1.25", muted, 12); version.Margin = new Thickness(0,0,20,0);
        footer.Children.Add(version);
        hostMemory.Margin = new Thickness(0,0,12,0);
        DockPanel.SetDock(hostMemory, Dock.Right); footer.Children.Add(hostMemory);
        feedback.VerticalAlignment = VerticalAlignment.Center; feedback.MaxHeight = 48; feedback.TextTrimming = TextTrimming.CharacterEllipsis;
        feedback.SetBinding(ToolTipProperty, new System.Windows.Data.Binding("Text") { Source = feedback });
        footer.Children.Add(feedback); DockPanel.SetDock(footer, Dock.Bottom); root.Children.Add(footer);
        root.Children.Add(new ScrollViewer { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;
        SizeChanged += (_, _) => {
            bool next = ActualWidth < 1110, narrow = ActualWidth < 900;
            if (compact != next || stacked != narrow) { compact = next; stacked = narrow; Refresh(); }
        };
        Closing += (_, e) => {
            if (!PermitClose) {
                e.Cancel = true;
                Dispatcher.BeginInvoke(new Action(async () => await app.ExitSafelyAsync()));
            }
        };
        refreshMeters.Tick += (_, _) => UpdateMeters();
        IsVisibleChanged += (_, _) => { refreshMeters.IsEnabled = IsVisible; if (IsVisible) UpdateMeters(); };
        Closed += (_, _) => refreshMeters.Stop();
        app.Manager.Changed += _ => {
            if (Interlocked.Exchange(ref scheduled, 1) == 0)
                Dispatcher.BeginInvoke(() => { Interlocked.Exchange(ref scheduled, 0); Refresh(); });
        };
        Refresh();
    }

    private Button Button(string text, Func<Task> action, bool primary = false, bool enabled = true)
    {
        var button = new Button { Content = text, IsEnabled = enabled, Padding = new Thickness(13,9,13,9) };
        if (primary) { button.Background = new SolidColorBrush(Color.FromRgb(112,225,197)); button.Foreground = Brushes.Black; }
        button.Click += async (_, _) => { button.IsEnabled = false; feedback.Text = ""; feedback.Foreground = accent; try { await action(); } catch (OperationCanceledException) { } catch (Exception ex) { feedback.Foreground = Brushes.LightSalmon; feedback.Text = ex.Message; } finally { button.IsEnabled = enabled; Refresh(); } };
        return button;
    }

    private static bool Attention(Device d) => d.PortConflict || d.ConnectionError != null || d.Error != null || d.PendingSnapshot != null || d.FreezeWarning != null;

    private static bool InFilter(Device d, int selected) => selected switch {
        1 => d.State == DeviceState.Running && !d.PortConflict,
        2 => d.State == DeviceState.Frozen && !d.PortConflict,
        3 => Attention(d), _ => true
    };

    private void UpdateMeters()
    {
        foreach (var update in meters) update();
        var devices = app.Manager.List();
        long working = devices.Where(d => d.ProcessId != null).Sum(d => d.Resources?.WorkingSetBytes ?? 0);
        string memory = $"虚拟机合计 {Size(working)}";
        hostMemory.Foreground = muted;
        if (HostMemory.Read() is { } ram) {
            memory += $"    系统可用 {Size(ram.available)} / {Size(ram.total)}";
            if (ram.available < ram.total / 10) hostMemory.Foreground = Brushes.LightSalmon;
        }
        hostMemory.Text = memory;
        hostMemory.ToolTip = "合计为全部已连接虚拟机的 Windows 工作集，包含安卓系统与渲染开销。系统可用内存低于 10% 时标为橙色。";
    }

    private void Refresh()
    {
        var devices = app.Manager.List();
        tabs.Children.Clear(); meters.Clear(); rows.Children.Clear();
        string[] titles = ["全部", "运行中", "已冻结", "需处理"];
        for (int i = 0; i < titles.Length; i++) {
            int index = i;
            var tab = Button($"{titles[i]}  {devices.Count(d => InFilter(d, index))}", () => {
                filter = index; return Task.CompletedTask;
            });
            tab.Foreground = filter == i ? accent : muted;
            tab.Padding = new Thickness(11,8,11,8);
            tab.Background = filter == i ? new SolidColorBrush(Color.FromRgb(26,57,59)) : Brushes.Transparent;
            tabs.Children.Add(tab);
        }
        string query = search.Text.Trim();
        foreach (var d in devices) {
            if (!InFilter(d, filter) || !new[] { d.Name, d.ProjectName, d.Id, d.OsVersion }.Concat(d.ProjectAliases)
                .Any(field => field.Contains(query, StringComparison.OrdinalIgnoreCase))) continue;
            rows.Children.Add(Row(d));
        }
        if (rows.Children.Count == 0) {
            var empty = Label(devices.Length == 0 ? "点击“新建实例”添加第一台设备" : "没有符合条件的实例", muted, 16);
            empty.Margin = new Thickness(0,68,0,0); empty.HorizontalAlignment = HorizontalAlignment.Center;
            rows.Children.Add(empty);
        }
        UpdateMeters();
    }

    private static string Size(long? bytes) => bytes is long value ? $"{value / 1073741824d:0.0} GiB" : "—";
    private static string Idle(Device d)
    {
        var now = DateTimeOffset.UtcNow;
        if (d.State == DeviceState.Running && d.KeepAwakeUntil > now) return $"保持运行至 {d.KeepAwakeUntil.Value.ToLocalTime():HH:mm}";
        if (d.IsHarmony) return "关机保留磁盘";
        if (d.IdleSeconds == 0) return "自动冻结已关闭";
        if (d.State != DeviceState.Running) return $"空闲 {d.IdleSeconds / 60d:0.#} 分钟冻结";
        if (d.AutoFreezeAt is not { } until) return "自动冻结暂停";
        var remaining = Math.Max(0, Math.Ceiling((until - now).TotalSeconds));
        return $"距冻结 {(int)remaining / 60}:{(int)remaining % 60:00}";
    }

    private Border Row(Device d)
    {
        bool running = d.State == DeviceState.Running;
        bool conflict = d.PortConflict || d.ConnectionError != null;
        bool open = expanded.Contains(d.Id);
        bool busy = d.IsBusy || d.PendingSnapshot != null;
        var stack = new StackPanel();
        var line = new DockPanel { MinHeight = 58 };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        string verb = conflict ? "检查连接" : running ? "打开画面" : d.State == DeviceState.Frozen ? "恢复" : "启动";
        var primary = Button(verb, () => conflict ? CheckAsync(d) : app.StartPhoneAsync(d), true, !busy);
        primary.MinWidth = compact ? 68 : 84;
        buttons.Children.Add(primary);
        if (running && !d.IsHarmony && !conflict)
            buttons.Children.Add(Button("冻结", () => app.Manager.FreezeAsync(d), enabled: !busy));
        if (running || d.Booting)
            buttons.Children.Add(Button(d.Booting ? "取消" : "关闭", () => app.ClosePhoneAsync(d), enabled: !d.Resetting));
        var reset = Button("重置", async () => {
            if (!await app.ResetDeviceAsync(this, d)) return;
            feedback.Text = $"{d.Name} 已重置，" + (d.State == DeviceState.Frozen ? "可恢复现场。" : "可重新启动。");
        }, enabled: !d.IsBusy);
        reset.ToolTip = "释放本机连接和端口，保留应用、磁盘和快照";
        if (Attention(d)) reset.Foreground = Brushes.LightSalmon;
        buttons.Children.Add(reset);
        var power = Button("强制关机", async () => {
            if (await app.PowerOffDeviceAsync(this, d)) feedback.Text = $"{d.Name} 的引擎和启动器已退出。";
        }, enabled: !d.Resetting);
        power.Foreground = Brushes.LightSalmon;
        power.ToolTip = "只结束这台设备的引擎与启动器，下次从磁盘开机";
        buttons.Children.Add(power);
        buttons.Children.Add(Button("设置", async () => {
            var dialog = new ConfigWindow(d) { Owner = this };
            if (dialog.ShowDialog() == true) await app.Manager.DispatchAsync("configure", new JsonObject { ["instanceId"] = d.Id,
                ["name"] = dialog.DeviceName, ["cores"] = dialog.Cores, ["memoryMb"] = dialog.MemoryMb,
                ["width"] = dialog.ScreenWidth, ["height"] = dialog.ScreenHeight, ["densityDpi"] = dialog.DensityDpi, ["renderer"] = dialog.Renderer, ["frameLimit"] = dialog.FrameLimit,
                ["backgroundSaver"] = dialog.BackgroundSaver, ["idleSeconds"] = dialog.IdleSeconds }, false);
        }, enabled: !d.IsBusy));
        var expand = Button(open ? "收起" : "详情", () => {
            if (!expanded.Add(d.Id)) expanded.Remove(d.Id);
            return Task.CompletedTask;
        });
        expand.Content = Glyph(open ? "\uE70E" : "\uE70D", muted, 15);
        expand.ToolTip = open ? "收起详情" : "详情、AI 设置与备份";
        System.Windows.Automation.AutomationProperties.SetName(expand, open ? "收起详情" : "展开详情");
        expand.Margin = new Thickness(0); expand.Background = Brushes.Transparent; expand.Padding = new Thickness(9);
        buttons.Children.Add(expand);
        if (!stacked) {
            var holder = new Grid { Width = compact ? 391 : 466 };
            if (compact) foreach (Button b in buttons.Children) {
                b.Padding = new Thickness(9,8,9,8); b.Margin = new Thickness(0,0,5,0);
            }
            buttons.HorizontalAlignment = HorizontalAlignment.Right;
            holder.Children.Add(buttons); DockPanel.SetDock(holder, Dock.Right); line.Children.Add(holder);
        }
        var tint = Attention(d) ? Brushes.LightSalmon : running ? accent : d.State == DeviceState.Frozen ? Brushes.LightSkyBlue : muted;
        var deviceIcon = new Border { Width = 44, Height = 46, CornerRadius = new CornerRadius(10),
            VerticalAlignment = VerticalAlignment.Center, Background = new SolidColorBrush(Color.FromRgb(37,48,65)),
            Child = Glyph(d.Width > d.Height ? "\uE70A" : "\uE8EA", tint, 24), Margin = new Thickness(0,0,14,0) };
        line.Children.Add(deviceIcon);
        var statusGroup = new StackPanel { Width = compact ? 124 : 148, VerticalAlignment = VerticalAlignment.Center };
        var badge = Label("●  " + (d.PortConflict ? "端口占用" : d.ConnectionError != null ? "连接异常" :
            d.Booting ? "启动中" : d.PendingSnapshot != null ? "等待退出" : d.Stage != null ? "处理中" :
            running ? d.ConnectionState == "checking" ? "连接中" : "运行中" : d.State == DeviceState.Frozen ? "已冻结" : "已关闭"), tint, 13, true);
        statusGroup.Children.Add(badge);
        var idle = Label("", muted, 12); idle.Margin = new Thickness(0,6,0,0); statusGroup.Children.Add(idle);
        var resource = new StackPanel { Width = 177, VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "CPU 为整机占比，内存为工作集，磁盘为实际分配空间。" };
        var cpu = Label("", size: 12); var disk = Label("", muted, 12); disk.Margin = new Thickness(0,6,0,0);
        resource.Children.Add(cpu); resource.Children.Add(disk);
        if (!compact || stacked) { DockPanel.SetDock(resource, Dock.Right); line.Children.Add(resource); }
        DockPanel.SetDock(statusGroup, Dock.Right); line.Children.Add(statusGroup);
        var identity = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0,0,10,0) };
        var title = Label(d.Name, size: 16, bold: true); title.ToolTip = d.Name + "\n" + d.Id;
        identity.Children.Add(title);
        var info = Label("", muted, 12);
        info.Margin = new Thickness(0,6,0,0); identity.Children.Add(info);
        line.Children.Add(identity); stack.Children.Add(line);
        if (stacked) { buttons.Margin = new Thickness(0,8,0,0); stack.Children.Add(buttons); }
        if (d.Stage != null) {
            stack.Children.Add(Label(d.Stage, accent));
            stack.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 3, Margin = new Thickness(0,6,0,0) });
        }
        if ((d.ConnectionError ?? d.Error ?? d.FreezeWarning ?? d.Notice) is string message) {
            var warning = Label(message, Attention(d) ? Brushes.LightSalmon : muted, 12);
            warning.Margin = new Thickness(0,6,0,0); warning.ToolTip = message;
            warning.TextWrapping = TextWrapping.Wrap; warning.MaxHeight = open ? double.PositiveInfinity : 38;
            stack.Children.Add(warning);
        }
        var details = Label("", muted, 12); details.TextWrapping = TextWrapping.Wrap;
        meters.Add(() => {
            var r = d.Resources;
            string ram = d.EngineMemoryMb is int actual && actual != d.MemoryMb
                ? $"{d.MemoryMb/1024d:0.#} → {actual/1024d:0.#} GB" : $"{d.MemoryMb/1024d:0.#} GB";
            info.Text = $"{d.OsVersion}   {d.Cores} 核 · {ram}";
            info.ToolTip = $"设定 {d.MemoryMb} MB" + (d.EngineMemoryMb is int mb ? $"，{(running ? "引擎" : "快照")}实际分配 {mb} MB" : "");
            idle.Text = d.PortConflict ? "尚未确认进程" : Idle(d);
            idle.Foreground = running && d.KeepAwakeUntil > DateTimeOffset.UtcNow ? Brushes.LightGoldenrodYellow : muted;
            idle.ToolTip = (d.ManualControl ? "人工接管中\n" : "") + $"最近操作 {d.LastActivity.ToLocalTime():HH:mm:ss}" +
                (d.AutoFreezeAt is { } at ? $"\n如无新操作，预计 {at.ToLocalTime():HH:mm:ss} 自动冻结" : "");
            cpu.Text = running ? $"CPU {r?.CpuPercent?.ToString("0.#") ?? "—"}%   内存 {Size(r?.WorkingSetBytes)}" : $"磁盘  {Size(r?.AllocatedBytes)}";
            disk.Text = running ? $"磁盘 {Size(r?.AllocatedBytes)}" : $"{d.Width} × {d.Height}";
            if (open) {
                string ports = d.IsHarmony ? $"HDC {d.ConsolePort}" : $"控制台 {d.ConsolePort}    ADB {d.ConsolePort+1}    gRPC {d.GrpcPort}";
                details.Text = $"{d.Id}    PID {d.ProcessId?.ToString() ?? "—"}    {ports}\n" +
                    $"最近操作 {d.LastActivity.ToLocalTime():MM-dd HH:mm:ss}    {d.Width} × {d.Height}    {d.Renderer}    预览 {r?.DisplayFps ?? 0:0.#} / {d.FrameLimit} FPS" +
                    $"\n内存{info.ToolTip}    Windows 工作集 {Size(d.ProcessId == null ? 0L : r?.WorkingSetBytes)}" +
                    (d.ManualControl ? "    人工接管中" : "") +
                    (d.AutoFreezeAt is { } due ? $"    预计 {due.ToLocalTime():HH:mm:ss} 自动冻结" : "") +
                    (compact && !stacked ? $"\n{cpu.Text}    {disk.Text}" : "");
            }
        });
        if (open) {
            stack.Children.Add(new Border { Height = 1, Margin = new Thickness(0,12,0,12), Background = new SolidColorBrush(Color.FromRgb(51,62,81)) });
            if (d.ProjectName.Length > 0) stack.Children.Add(Label(d.ProjectName + (d.ProjectDefault ? "  ·  默认设备" : ""), accent, 14, true));
            if (d.Purpose.Length > 0) {
                var purpose = Label(d.Purpose, muted); purpose.TextWrapping = TextWrapping.Wrap;
                purpose.Margin = new Thickness(0,4,0,0); stack.Children.Add(purpose);
            }
            details.Margin = new Thickness(0,8,0,0); details.LineHeight = 21; stack.Children.Add(details);
            var options = new WrapPanel { Margin = new Thickness(0,6,0,0) };
            if (!conflict) options.Children.Add(Button("检查连接", () => CheckAsync(d), enabled: !busy));
            options.Children.Add(Button("AI 设置", async () => {
                var dialog = new AiSettingsWindow(d) { Owner = this };
                if (dialog.ShowDialog() == true) await app.Manager.DispatchAsync("set_ai_project", new JsonObject {
                    ["instanceId"] = d.Id, ["projectName"] = dialog.ProjectName, ["purpose"] = dialog.Purpose, ["makeDefault"] = dialog.MakeDefault,
                    ["aliases"] = new JsonArray(dialog.Aliases.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()), ["preferredAbi"] = dialog.PreferredAbi
                }, false);
            }, enabled: !d.IsBusy));
            if (!d.IsHarmony) options.Children.Add(Button("设置源码", async () => {
                var dialog = new BuildProjectWindow(app.Manager.BuildProjectFor(d.Id), d.PreferredAbi) { Owner = this };
                if (dialog.ShowDialog() == true) await app.Manager.DispatchAsync("set_build_project", new JsonObject {
                    ["instanceId"] = d.Id, ["projectDirectory"] = dialog.Settings.ProjectDirectory, ["task"] = dialog.Settings.Task, ["preferredAbi"] = dialog.Settings.PreferredAbi
                }, false);
            }));
            if (!d.IsHarmony) options.Children.Add(Button(d.IsBuilding ? "正在更新…" : "构建更新", async () => {
                await app.Manager.DispatchAsync("build_install", new JsonObject { ["instanceId"] = d.Id }, false);
                feedback.Text = "更新完成。";
            }, enabled: !d.IsBusy));
            if (!d.IsHarmony && d.State == DeviceState.Frozen && d.PreviousSnapshot is string previous)
                options.Children.Add(Button("恢复上一份", async () => {
                    if (MessageBox.Show(this, $"将“{d.Name}”回滚到 {previous} 并启动？之后的应用数据和操作可能丢失。", "确认回滚快照", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                    await app.Manager.RestorePreviousAsync(d, previous);
                    app.ShowPhone(d);
                }, enabled: !d.IsBusy));
            options.Children.Add(Button("离线备份", async () => {
                string path = await app.Manager.BackupAsync(d);
                feedback.Text = "已备份到 " + path;
            }, enabled: !d.IsBusy && !d.PortConflict && d.State != DeviceState.Running && d.PendingSnapshot == null));
            options.Children.Add(Button("删除", async () => {
                if (MessageBox.Show(this, $"永久删除“{d.Name}”及其全部应用、数据和快照？", "删除实例", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
                    await app.Manager.DispatchAsync("delete", new JsonObject { ["instanceId"] = d.Id }, false);
            }, enabled: !busy && !d.PortConflict && !running));
            foreach (Button button in options.Children) {
                button.Margin = new Thickness(0,6,8,0); button.Padding = new Thickness(12,8,12,8);
                if (button.Content is "删除") button.Foreground = Brushes.LightSalmon;
            }
            stack.Children.Add(options);
        }
        return new Border { Background = surface, CornerRadius = new CornerRadius(12), Margin = new Thickness(0,0,0,10),
            Padding = new Thickness(18,15,14,15), Child = stack };
    }

    private async Task CheckAsync(Device d)
    {
        await app.Manager.CheckConnectionAsync(d);
        feedback.Text = d.State == DeviceState.Running ? $"{d.Name} 已连接 · PID {d.ProcessId}" : $"{d.Name} 已检查，当前没有运行进程。";
    }
}
