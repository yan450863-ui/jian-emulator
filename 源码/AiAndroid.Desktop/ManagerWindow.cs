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
    private readonly WrapPanel cards = new() { Margin = new Thickness(0, 16, 0, 0) };
    private readonly TextBlock summary = new();
    private readonly TextBlock feedback = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0), Foreground = Brushes.LightSalmon };
    public bool PermitClose { get; set; }

    public ManagerWindow(App app)
    {
        this.app = app;
        Style = (Style)app.FindResource(typeof(Window));
        Title = "简模拟器 · 实例管理"; Width = 1080; Height = 700; MinWidth = 760; MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var root = new Grid { Margin = new Thickness(32) };
        root.RowDefinitions.Add(new() { Height = GridLength.Auto }); root.RowDefinitions.Add(new()); root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var header = new StackPanel();
        header.Children.Add(new TextBlock { Text = "实例管理", FontSize = 29, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0,0,0,22) });
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        actions.Children.Add(Button("＋ 新建实例", async () => {
            var dialog = new ConfigWindow(null) { Owner = this };
            if (dialog.ShowDialog() == true) {
                var d = await app.Manager.CreateAsync(dialog.DeviceName, dialog.Cores, dialog.MemoryMb, dialog.ScreenWidth, dialog.ScreenHeight);
                await app.Manager.DispatchAsync("configure", new JsonObject { ["instanceId"] = d.Id, ["idleSeconds"] = dialog.IdleSeconds }, false);
            }
        }, true));
        actions.Children.Add(Button("AI 接入说明", () => { Process.Start(new ProcessStartInfo(Path.Combine(app.Manager.Root,"AI接入说明.md")) { UseShellExecute = true }); return Task.CompletedTask; }));
        actions.Children.Add(Button("退出", app.ExitSafelyAsync));
        header.Children.Add(actions); header.Children.Add(summary); header.Children.Add(feedback); root.Children.Add(header);
        var scroll = new ScrollViewer { Content = cards, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }; Grid.SetRow(scroll, 1); root.Children.Add(scroll);
        Content = root;
        Closing += (_, e) => {
            if (!PermitClose) {
                e.Cancel = true;
                Dispatcher.BeginInvoke(new Action(async () => await app.ExitSafelyAsync()));
            }
        };
        app.Manager.Changed += _ => Dispatcher.BeginInvoke(Refresh);
        Refresh();
    }

    private Button Button(string text, Func<Task> action, bool primary = false, bool enabled = true)
    {
        var button = new Button { Content = text, IsEnabled = enabled };
        if (primary) { button.Background = new SolidColorBrush(Color.FromRgb(112,225,197)); button.Foreground = Brushes.Black; }
        button.Click += async (_, _) => { button.IsEnabled = false; feedback.Text = ""; try { await action(); } catch (Exception ex) { feedback.Text = ex.Message; } finally { button.IsEnabled = true; Refresh(); } };
        return button;
    }

    private void Refresh()
    {
        cards.Children.Clear(); var devices = app.Manager.List();
        summary.Text = $"{devices.Length} 个实例  ·  {devices.Count(d => d.State == DeviceState.Running)} 个运行中  ·  {devices.Count(d => d.State == DeviceState.Frozen)} 个已释放内存";
        summary.Margin = new Thickness(0,18,0,0); summary.Foreground = Brushes.LightSlateGray;
        foreach (var d in devices) {
            var stack = new StackPanel { Margin = new Thickness(21) };
            stack.Children.Add(new TextBlock { Text = d.Name, FontSize = 20, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            if (d.ProjectName.Length > 0) stack.Children.Add(new TextBlock { Text = d.ProjectName, Foreground = Brushes.MediumAquamarine, Margin = new Thickness(0,6,0,0) });
            if (d.Purpose.Length > 0) stack.Children.Add(new TextBlock { Text = d.Purpose, Foreground = Brushes.LightSlateGray,
                Margin = new Thickness(0,6,0,0), TextWrapping = TextWrapping.Wrap });
            stack.Children.Add(new TextBlock { Text = d.StateLabel, Foreground = d.State == DeviceState.Frozen ? Brushes.MediumAquamarine : Brushes.LightSteelBlue, Margin = new Thickness(0,10,0,15) });
            stack.Children.Add(new TextBlock { Text = $"{d.Cores} 核 / {d.MemoryMb / 1024.0:0.#} GB / {d.Width} × {d.Height}", Foreground = Brushes.LightSlateGray });
            stack.Children.Add(new TextBlock { Text = d.IdleSeconds == 0 ? "自动冻结已关闭" : $"空闲 {d.IdleSeconds / 60.0:0.#} 分钟后冻结", Foreground = Brushes.LightSlateGray, Margin = new Thickness(0,6,0,18) });
            if (!string.IsNullOrWhiteSpace(d.Error)) stack.Children.Add(new TextBlock { Text = d.Error, TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightSalmon, MaxHeight = 65, Margin = new Thickness(0,0,0,12) });
            var buttons = new WrapPanel();
            buttons.Children.Add(Button("打开画面", () => { app.ShowPhone(d); return Task.CompletedTask; }, true));
            buttons.Children.Add(Button("启动 / 恢复", async () => {
                await app.ResumeFromUiAsync(this, d); app.ShowPhone(d);
            }, enabled: !d.IsBusy && d.State != DeviceState.Running));
            buttons.Children.Add(Button("冻结", () => app.Manager.FreezeAsync(d), enabled: d.State == DeviceState.Running));
            buttons.Children.Add(Button("停止", () => app.Manager.StopAsync(d), enabled: !d.IsBusy && d.State != DeviceState.Stopped));
            buttons.Children.Add(Button("重启", () => app.Manager.StopAsync(d, restart: true), enabled: !d.IsBusy));
            stack.Children.Add(buttons);
            var options = new WrapPanel { Margin = new Thickness(0,12,0,0) };
            options.Children.Add(Button("AI 设置", async () => {
                var dialog = new AiSettingsWindow(d) { Owner = this };
                if (dialog.ShowDialog() == true) await app.Manager.DispatchAsync("set_ai_project", new JsonObject {
                    ["instanceId"] = d.Id, ["projectName"] = dialog.ProjectName, ["purpose"] = dialog.Purpose,
                    ["aliases"] = new JsonArray(dialog.Aliases.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()), ["preferredAbi"] = dialog.PreferredAbi
                }, false);
            }, enabled: !d.IsBusy));
            options.Children.Add(Button("设置", async () => {
                var dialog = new ConfigWindow(d) { Owner = this };
                if (dialog.ShowDialog() == true) await app.Manager.DispatchAsync("configure", new JsonObject { ["instanceId"] = d.Id,
                    ["name"] = dialog.DeviceName, ["cores"] = dialog.Cores, ["memoryMb"] = dialog.MemoryMb,
                    ["width"] = dialog.ScreenWidth, ["height"] = dialog.ScreenHeight, ["idleSeconds"] = dialog.IdleSeconds }, false);
            }));
            options.Children.Add(Button("设置源码", async () => {
                var dialog = new BuildProjectWindow(app.Manager.BuildProjectFor(d.Id), d.PreferredAbi) { Owner = this };
                if (dialog.ShowDialog() == true) await app.Manager.DispatchAsync("set_build_project", new JsonObject {
                    ["instanceId"] = d.Id, ["projectDirectory"] = dialog.Settings.ProjectDirectory, ["task"] = dialog.Settings.Task, ["preferredAbi"] = dialog.Settings.PreferredAbi
                }, false);
            }));
            options.Children.Add(Button(d.IsBuilding ? "正在更新…" : "构建更新", async () => {
                await app.Manager.DispatchAsync("build_install", new JsonObject { ["instanceId"] = d.Id }, false);
                feedback.Text = "更新完成。";
            }, enabled: !d.IsBusy && !d.RecoveryRequired));
            options.Children.Add(Button("冷启动", async () => {
                if (MessageBox.Show(this, "冷启动会放弃本次恢复运行现场，已安装应用和磁盘数据保留。确定继续？", "主动冷启动", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
                    await app.Manager.ResumeAsync(d, true);
            }));
            options.Children.Add(Button("删除", async () => {
                if (MessageBox.Show(this, $"永久删除“{d.Name}”及其全部应用、数据和快照？", "删除实例", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
                    await app.Manager.DispatchAsync("delete", new JsonObject { ["instanceId"] = d.Id }, false);
            })); stack.Children.Add(options);
            cards.Children.Add(new Border { Width = 310, Background = new SolidColorBrush(Color.FromRgb(25,31,43)), CornerRadius = new CornerRadius(14), Margin = new Thickness(0,0,16,16), Child = stack });
        }
        if (devices.Length == 0) cards.Children.Add(new TextBlock { Text = "新建第一个安卓实例，开始测试。", FontSize = 18, Foreground = Brushes.LightSlateGray, Margin = new Thickness(0,50,0,0) });
    }
}
