using AiAndroid.Core;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AiAndroid.Desktop;

public sealed class ConfigWindow : Window
{
    private readonly Dictionary<string, TextBox> inputs = new();
    private readonly ComboBox versions = new() { Foreground = Brushes.Black, ItemsSource = new[] { Device.Android, Device.Harmony }, Padding = new Thickness(7), Margin = new Thickness(0,0,0,12) };
    private readonly ComboBox renderer = new() { Foreground = Brushes.Black, Padding = new Thickness(6) };
    private readonly ComboBox rate = new() { ItemsSource = new[] { 15, 30, 60 }, Foreground = Brushes.Black, Padding = new Thickness(6) };
    private readonly CheckBox saver = new() { Content = "AI 后台节能 · 窗口失去焦点时暂停预览" };
    public bool BackgroundSaver => saver.IsChecked == true;
    public int FrameLimit => OsVersion == Device.Harmony ? 2 : (int)rate.SelectedItem;
    public string Renderer => OsVersion == Device.Harmony ? "virtio" : (string)((ComboBoxItem)renderer.SelectedItem).Tag;
    public string OsVersion => (string)versions.SelectedItem;
    public string DeviceName => inputs["名称"].Text;
    public int Cores => int.Parse(inputs["CPU 核数"].Text);
    public int MemoryMb => int.Parse(inputs["内存 MB"].Text);
    public int ScreenWidth => int.Parse(inputs["宽度 px"].Text);
    public int ScreenHeight => int.Parse(inputs["高度 px"].Text);
    public int DensityDpi => int.Parse(inputs["DPI"].Text);
    public int IdleSeconds => (int)(double.Parse(inputs["空闲分钟（0 为关闭）"].Text) * 60);
    public ConfigWindow(Device? d)
    {
        Style = (Style)Application.Current.FindResource(typeof(Window));
        Title = d == null ? "新建实例" : "实例设置"; Width = 484; SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new StackPanel { Margin = new Thickness(26) };
        void Label(Panel parent, string label) => parent.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0,0,0,5), Foreground = Brushes.LightSlateGray });
        void Field(Panel parent, string label, string value, bool enabled = true) {
            Label(parent, label);
            var box = new TextBox { Text = value, Margin = new Thickness(0,0,0,12), IsEnabled = enabled };
            inputs[label] = box; parent.Children.Add(box);
        }
        (StackPanel, StackPanel) Row(Panel parent) {
            var grid = new Grid(); parent.Children.Add(grid);
            grid.ColumnDefinitions.Add(new()); grid.ColumnDefinitions.Add(new());
            var left = new StackPanel { Margin = new Thickness(0,0,6,0) };
            var right = new StackPanel { Margin = new Thickness(6,0,0,0) };
            Grid.SetColumn(right, 1); grid.Children.Add(left); grid.Children.Add(right);
            return (left, right);
        }
        versions.SelectedItem = d?.OsVersion ?? Device.Android;
        versions.IsEnabled = d == null;
        panel.Children.Add(new TextBlock { Text = "系统版本（创建后固定）", Foreground = Brushes.LightSlateGray, Margin = new Thickness(0,0,0,5) });
        panel.Children.Add(versions);
        bool hardware = d == null || d.State == DeviceState.Stopped && (d.Snapshot == null || !d.RestoreSnapshotOnStart);
        Field(panel, "名称", d?.Name ?? "安卓手机 " + DateTime.Now.ToString("HHmm"));
        var templates = new StackPanel(); panel.Children.Add(templates);
        Label(templates, "性能预设 · 点击填入参数，仍可手动修改");
        var buttons = new System.Windows.Controls.Primitives.UniformGrid { Rows = 1, Margin = new Thickness(0,0,0,12) };
        templates.Children.Add(buttons);
        var (cpu, ram) = Row(panel);
        Field(cpu, "CPU 核数", (d?.Cores ?? 2).ToString(), hardware);
        Field(ram, "内存 MB", (d?.MemoryMb ?? 2048).ToString(), hardware);
        var memoryHint = new TextBlock { Foreground = Brushes.LightSteelBlue, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0,0,0,10), Text = d?.EngineMemoryMb is int actual && actual != d.MemoryMb
                ? $"设定 {d.MemoryMb} MB，{(d.State == DeviceState.Frozen ? "冻结快照" : "当前引擎")}实际分配 {actual} MB。Windows 进程占用另计。"
                : "安卓引擎可能提高实际分配的内存。Windows 进程占用还包括渲染等开销。" };
        panel.Children.Add(memoryHint);
        var (width, height) = Row(panel);
        Field(width, "宽度 px", (d?.Width ?? 1220).ToString(), hardware);
        Field(height, "高度 px", (d?.Height ?? 2712).ToString(), hardware);
        var (density, idle) = Row(panel);
        Field(density, "DPI", (d?.ScreenDensity ?? 520).ToString(), hardware);
        Field(idle, "空闲分钟（0 为关闭）", ((d?.IdleSeconds ?? 300) / 60.0).ToString());
        var android = new StackPanel(); panel.Children.Add(android);
        var (gpu, fps) = Row(android);
        Label(gpu, "图形渲染"); Label(fps, "预览上限 FPS");
        foreach (var (key, label) in new[] { ("swiftshader", "软件兼容"), ("auto", "自动选择"), ("host", "GPU 硬件加速") }) {
            var item = new ComboBoxItem { Content = label, Tag = key }; renderer.Items.Add(item);
            if ((d?.Renderer ?? "swiftshader") == key) renderer.SelectedItem = item;
        }
        renderer.IsEnabled = hardware; gpu.Children.Add(renderer);
        fps.Children.Add(rate); rate.SelectedItem = d?.IsHarmony == true ? 30 : d?.FrameLimit ?? 30;
        foreach (var p in PerformancePreset.Choices) {
            var button = new Button { Content = p.Label, ToolTip = $"{p.Cores} 核 · {p.MemoryMb} MB · {p.Width}×{p.Height} · {p.Fps} FPS" };
            button.Click += (_, _) => {
                inputs["CPU 核数"].Text = p.Cores.ToString(); inputs["内存 MB"].Text = p.MemoryMb.ToString();
                inputs["宽度 px"].Text = p.Width.ToString(); inputs["高度 px"].Text = p.Height.ToString();
                inputs["DPI"].Text = p.Dpi.ToString(); rate.SelectedItem = p.Fps;
                renderer.SelectedItem = renderer.Items.Cast<ComboBoxItem>().First(x => (string)x.Tag == p.Renderer);
            };
            buttons.Children.Add(button);
        }
        android.Children.Add(new TextBlock { Foreground = Brushes.LightSlateGray, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,8,0,4),
            Text = hardware ? "硬件加速可能影响快照恢复。遇到兼容问题请使用软件渲染。" : "关闭实例后可改硬件和渲染器。预览限帧即时生效，系统刷新率下次冷启动更新。" });
        saver.IsChecked = d?.BackgroundSaver ?? false; panel.Children.Add(saver);
        var hint = new TextBlock { Foreground = Brushes.LightSteelBlue, TextWrapping = TextWrapping.Wrap,
            Text = "开源鸿蒙 · 首次启动约需 5 GB。系统管理 DPI，暂不支持冻结。" };
        panel.Children.Add(hint);
        var defaults = new Dictionary<string,string> { ["CPU 核数"] = "2", ["内存 MB"] = "2048", ["宽度 px"] = "800", ["高度 px"] = "500", ["DPI"] = "160", ["空闲分钟（0 为关闭）"] = "0" };
        string defaultName = DeviceName;
        void UpdateVersion() {
            bool oh = OsVersion == Device.Harmony;
            memoryHint.Visibility = oh ? Visibility.Collapsed : Visibility.Visible;
            templates.Visibility = !oh && hardware ? Visibility.Visible : Visibility.Collapsed;
            android.Visibility = oh ? Visibility.Collapsed : Visibility.Visible;
            hint.Visibility = oh ? Visibility.Visible : Visibility.Collapsed;
            inputs["DPI"].IsEnabled = hardware && !oh;
            inputs["空闲分钟（0 为关闭）"].IsEnabled = !oh;
        }
        UpdateVersion();
        versions.SelectionChanged += (_, _) => {
            foreach (var key in defaults.Keys.ToArray()) (defaults[key], inputs[key].Text) = (inputs[key].Text, defaults[key]);
            string next = (OsVersion == Device.Harmony ? "开源鸿蒙 " : "安卓手机 ") + defaultName[^4..];
            if (DeviceName == defaultName) inputs["名称"].Text = next;
            defaultName = next;
            UpdateVersion();
        };
        var save = new Button { Content = "保存", Background = Brushes.MediumAquamarine, Foreground = Brushes.Black, Margin = new Thickness(0,6,0,0) };
        save.Click += (_, _) => {
            try {
                if (string.IsNullOrWhiteSpace(DeviceName) || Cores < 1 || Cores > 8 || MemoryMb < 1536 || MemoryMb > 8192 ||
                    ScreenWidth < 320 || ScreenWidth > 2160 || ScreenHeight < 480 || ScreenHeight > 3840 ||
                    ScreenWidth % 2 != 0 || ScreenHeight % 2 != 0 || DensityDpi < 120 || DensityDpi > 960 || IdleSeconds < 0 || IdleSeconds > 86400) throw new Exception("请填写有效配置；分辨率须为偶数，DPI 支持 120～960，内存支持 1536～8192MB。");
                DialogResult = true;
            } catch (Exception ex) { MessageBox.Show(this, ex.Message, "配置有误"); }
        }; panel.Children.Add(save); MaxHeight = SystemParameters.WorkArea.Height - 40; Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }
}
