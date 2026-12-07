using AiAndroid.Core;
using Microsoft.Win32;
using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace AiAndroid.Desktop;

public sealed class PhoneWindow : Window
{
    private readonly App app;
    private readonly Device device;
    private readonly Image screen = new() { Stretch = Stretch.Uniform };
    private readonly Grid viewport = new() { Background = Brushes.Black, Focusable = true, ClipToBounds = true };
    private readonly Border overlay;
    private readonly TextBlock overlayTitle = new() { FontSize = 23, FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Center };
    private readonly TextBlock overlayHint = new() { FontSize = 13, TextAlignment = TextAlignment.Center, Foreground = Brushes.LightGray, Margin = new Thickness(0,12,0,0), TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock status = new() { Foreground = Brushes.LightSlateGray, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(12,10,12,10) };
    private readonly Button manual;
    private readonly Button startButton, freezeButton, stopButton, restartButton;
    private CancellationTokenSource? frames;
    private WriteableBitmap? bitmap;
    private Point? down;
    private Point downInViewport;
    private (int Width, int Height, int? Rotation)? downFrame;
    private int? imageRotation;
    private long downAt;
    private bool wakeClick;
    private int rotation;
    public bool PermitClose { get; set; }

    public PhoneWindow(App app, Device device)
    {
        this.app = app; this.device = device;
        Style = (Style)app.FindResource(typeof(Window));
        Title = device.Name + " · 简模拟器"; Width = 500; Height = 850; MinWidth = 310; MinHeight = 440;
        AllowDrop = true;
        var root = new Grid(); root.RowDefinitions.Add(new()); root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        root.ColumnDefinitions.Add(new()); root.ColumnDefinitions.Add(new() { Width = new GridLength(84) });
        viewport.Children.Add(screen);
        var overlayStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12) };
        overlayStack.Children.Add(new TextBlock { Text = "❄", FontSize = 36, TextAlignment = TextAlignment.Center, Foreground = Brushes.MediumAquamarine, Margin = new Thickness(0,0,0,18) });
        overlayStack.Children.Add(overlayTitle); overlayStack.Children.Add(overlayHint);
        overlay = new Border { Background = new SolidColorBrush(Color.FromArgb(190,16,21,31)), Child = overlayStack };
        viewport.Children.Add(overlay); root.Children.Add(viewport);
        var tools = new StackPanel { Margin = new Thickness(7,10,0,0) };
        Button Tool(string text, Func<Task> action) {
            var button = new Button { Content = text, Padding = new Thickness(4,10,4,10), FontSize = 12, Margin = new Thickness(0,0,7,7) };
            button.Click += async (_, _) => await RunAsync(action); tools.Children.Add(button); return button;
        }
        Tool("实例", () => { app.ShowManager(); return Task.CompletedTask; });
        startButton = Tool("启动 / 恢复", () => app.ResumeFromUiAsync(this, device));
        freezeButton = Tool("冻结", () => app.Manager.FreezeAsync(device));
        stopButton = Tool("停止", () => app.Manager.StopAsync(device));
        restartButton = Tool("重启", () => app.Manager.StopAsync(device, restart: true));
        Tool("安装 APK", async () => {
            var dialog = new OpenFileDialog { Filter = "安卓安装包 (*.apk)|*.apk" };
            if (dialog.ShowDialog(this) == true) await Dispatch("install_apk", new() { ["path"] = dialog.FileName });
        });
        Tool("返回", () => app.Manager.KeyAsync(device, 4));
        Tool("主页", () => app.Manager.KeyAsync(device, 3));
        Tool("多任务", () => app.Manager.KeyAsync(device, 187));
        Tool("旋转", async () => { rotation = (rotation + 1) % 4; await Dispatch("act", new() { ["kind"] = "rotate", ["rotation"] = rotation }); });
        Tool("音量 ＋", () => app.Manager.KeyAsync(device, 24));
        Tool("音量 －", () => app.Manager.KeyAsync(device, 25));
        Tool("截图", async () => {
            var dialog = new SaveFileDialog { Filter = "PNG 图片|*.png", FileName = device.Name + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".png" };
            if (dialog.ShowDialog(this) == true) await File.WriteAllBytesAsync(dialog.FileName, await app.Manager.ScreenshotAsync(device, true, false));
        });
        Tool("导入文件", async () => {
            var dialog = new OpenFileDialog(); if (dialog.ShowDialog(this) != true) return;
            await Dispatch("push", new() { ["localPath"] = dialog.FileName, ["remotePath"] = "/sdcard/Download/" + Path.GetFileName(dialog.FileName) });
        });
        Tool("导出文件", async () => {
            string? remote = Prompt("导出手机文件", "手机文件路径，例如 /sdcard/Download/report.txt", "/sdcard/Download/");
            if (string.IsNullOrWhiteSpace(remote)) return;
            var dialog = new SaveFileDialog { FileName = Path.GetFileName(remote), OverwritePrompt = true };
            if (dialog.ShowDialog(this) != true) return;
            await Dispatch("pull", new() { ["localPath"] = dialog.FileName, ["remotePath"] = remote });
        });
        Tool("日志", async () => {
            var logs = await Dispatch("logs", new());
            new Window { Title = device.Name + " · Logcat", Width = 850, Height = 600, Owner = this,
                Content = new TextBox { Text = logs?.ToString() ?? "", IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = new FontFamily("Consolas"), FontSize = 12 } }.Show();
        });
        Tool("保持运行", async () => {
            await Dispatch("keep_awake", new() { ["seconds"] = device.KeepAwakeUntil > DateTimeOffset.UtcNow ? 0 : 3600 });
        });
        manual = Tool("人工接管", async () => { await Dispatch("manual_control", new() { ["enabled"] = !device.ManualControl }); });
        var toolScroll = new ScrollViewer { Content = tools, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetColumn(toolScroll, 1); root.Children.Add(toolScroll);
        Grid.SetRow(status, 1); Grid.SetColumnSpan(status, 2); root.Children.Add(status); Content = root;

        viewport.SizeChanged += (_, _) => { down = null; downFrame = null; wakeClick = false; };
        viewport.MouseLeftButtonDown += (_, e) => {
            if (device.State != DeviceState.Running) { wakeClick = DisplayPoint(e.GetPosition(viewport)) != null; e.Handled = true; return; }
            downInViewport = e.GetPosition(viewport);
            down = DisplayPoint(downInViewport); downAt = Stopwatch.GetTimestamp(); downFrame = CurrentFrame();
            viewport.Focus(); viewport.CaptureMouse(); e.Handled = true;
        };
        viewport.MouseLeftButtonUp += async (_, e) => {
            viewport.ReleaseMouseCapture(); e.Handled = true;
            if (wakeClick) {
                wakeClick = false; down = null; downFrame = null;
                if (device.State is DeviceState.Frozen or DeviceState.Stopped) await RunAsync(() => app.Manager.ResumeAsync(device));
                else if (device.State == DeviceState.Error) app.ShowManager();
                return;
            }
            var start = down; var gestureFrame = downFrame; down = null; downFrame = null;
            var end = DisplayPoint(e.GetPosition(viewport));
            if (start == null || end == null || gestureFrame == null || gestureFrame != CurrentFrame() || device.State != DeviceState.Running) return;
            double duration = Stopwatch.GetElapsedTime(downAt).TotalMilliseconds;
            var args = new JsonObject { ["x"] = start.Value.X, ["y"] = start.Value.Y };
            if ((e.GetPosition(viewport) - downInViewport).Length > 12) {
                args["kind"] = "swipe"; args["endX"] = end.Value.X; args["endY"] = end.Value.Y;
                args["durationMs"] = (int)Math.Clamp(duration, 80, 3000);
            } else args["kind"] = duration > 500 ? "longPress" : "tap";
            var frame = gestureFrame.Value;
            await RunAsync(async () => await app.Manager.ActFromScreenAsync(device, args, frame.Width, frame.Height, frame.Rotation));
        };
        viewport.MouseWheel += async (_, e) => {
            if (device.State != DeviceState.Running) return;
            e.Handled = true; var p = DisplayPoint(e.GetPosition(viewport)); if (p == null) return;
            var frame = CurrentFrame(); if (frame == null) return;
            var geometry = frame.Value;
            await RunAsync(async () => await app.Manager.ActFromScreenAsync(device, new() { ["kind"] = "wheel", ["x"] = p.Value.X,
                ["y"] = p.Value.Y, ["up"] = e.Delta > 0 }, geometry.Width, geometry.Height, geometry.Rotation));
        };
        viewport.PreviewTextInput += async (_, e) => {
            if (device.State != DeviceState.Running || string.IsNullOrEmpty(e.Text) || e.Text.Any(char.IsControl)) return;
            e.Handled = true; await RunAsync(async () => await app.Manager.ActAsync(device, new() { ["kind"] = "text", ["text"] = e.Text }));
        };
        viewport.PreviewKeyDown += async (_, e) => {
            if (device.State != DeviceState.Running) return;
            if (e.Key == Key.V && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) {
                e.Handled = true; string text = Clipboard.ContainsText() ? Clipboard.GetText() : "";
                await RunAsync(async () => await app.Manager.ActAsync(device, new() { ["kind"] = "text", ["text"] = text })); return;
            }
            int code = e.Key switch { Key.Back => 67, Key.Delete => 112, Key.Enter => 66, Key.Escape => 4, Key.Tab => 61,
                Key.Left => 21, Key.Right => 22, Key.Up => 19, Key.Down => 20, _ => 0 };
            if (code > 0) { e.Handled = true; await RunAsync(() => app.Manager.KeyAsync(device, code)); }
        };
        DragOver += (_, e) => { e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; };
        Drop += async (_, e) => {
            if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
            foreach (string file in files) await RunAsync(async () => {
                if (Path.GetExtension(file).Equals(".apk", StringComparison.OrdinalIgnoreCase)) await Dispatch("install_apk", new() { ["path"] = file });
                else await Dispatch("push", new() { ["localPath"] = file, ["remotePath"] = "/sdcard/Download/" + Path.GetFileName(file) });
            });
        };
        Closing += (_, e) => { if (!PermitClose) { e.Cancel = true; Hide(); } };
        IsVisibleChanged += (_, _) => UpdateState();
        StateChanged += (_, _) => UpdateState();
        Activated += (_, _) => UpdateState();
        Deactivated += (_, _) => UpdateState();
        app.Manager.Changed += OnDeviceChanged;
        Closed += (_, _) => { frames?.Cancel(); device.PreviewFps = 0; app.Manager.Changed -= OnDeviceChanged; };
        UpdateState();
    }

    private void OnDeviceChanged(Device changed) { if (changed.Id == device.Id) Dispatcher.BeginInvoke(UpdateState); }
    private Task<object> Dispatch(string action, JsonObject args) { args["instanceId"] = device.Id; return app.Manager.DispatchAsync(action, args, false); }
    private async Task RunAsync(Func<Task> action) {
        try { status.Text = "正在处理…"; await action(); status.Text = device.StateLabel; }
        catch (Exception ex) { status.Text = ex.Message; MessageBox.Show(this, ex.Message, "操作未完成", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private Point? DisplayPoint(Point point)
    {
        int width = (screen.Source as BitmapSource)?.PixelWidth ?? device.Width, height = (screen.Source as BitmapSource)?.PixelHeight ?? device.Height;
        var normalized = TouchMapping.Normalize(point.X, point.Y, viewport.ActualWidth, viewport.ActualHeight, width, height);
        return normalized is { } p ? new Point(p.X, p.Y) : null;
    }

    private (int Width, int Height, int? Rotation)? CurrentFrame() => bitmap == null ? null :
        (bitmap.PixelWidth, bitmap.PixelHeight, imageRotation);

    private void UpdateState()
    {
        if (!app.Manager.List().Any(d => d.Id == device.Id)) { PermitClose = true; Close(); return; }
        Title = device.Name + " · 简模拟器";
        bool running = device.State == DeviceState.Running;
        overlay.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
        overlayTitle.Text = device.State switch { DeviceState.Frozen => "已冻结，内存已释放", DeviceState.Stopped => "已停止",
            DeviceState.Freezing => "正在保存现场…", DeviceState.Restoring => "正在恢复…", DeviceState.Starting => "正在启动安卓…",
            DeviceState.Stopping => "正在正常关机…", _ => "需要处理" };
        overlayHint.Text = device.State switch { DeviceState.Frozen => "点击画面恢复", DeviceState.Stopped => "点击画面启动",
            DeviceState.Error => device.Error + "\n点击画面返回实例管理", _ => "" };
        startButton.IsEnabled = !device.IsBusy && !running;
        freezeButton.IsEnabled = running;
        stopButton.IsEnabled = !device.IsBusy && device.State != DeviceState.Stopped;
        restartButton.IsEnabled = !device.IsBusy;
        if (device.State != DeviceState.Running) { down = null; downFrame = null; }
        if (device.State == DeviceState.Stopped) { screen.Source = null; bitmap = null; imageRotation = null; }
        manual.Content = device.ManualControl ? "交回 AI" : "人工接管";
        status.Text = device.StateLabel + (device.KeepAwakeUntil > DateTimeOffset.UtcNow ? " · 暂时保持运行" : "") + (device.ManualControl ? " · 人工接管中" : "");
        bool display = IsVisible && WindowState != WindowState.Minimized;
        if ((!running || !display) && frames != null) { frames.Cancel(); frames = null; device.PreviewFps = 0; }
        if (device.State == DeviceState.Frozen && File.Exists(app.Manager.PreviewPath(device))) {
            try {
                var image = new BitmapImage(); image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad;
                image.UriSource = new Uri(app.Manager.PreviewPath(device)); image.EndInit(); image.Freeze(); screen.Source = image; bitmap = null;
            } catch { }
        }
        if (running && display && frames == null) { frames = new(); _ = RenderLoopAsync(frames); }
    }

    private async Task RenderLoopAsync(CancellationTokenSource source)
    {
        CancellationToken ct = source.Token;
        try {
            while (!ct.IsCancellationRequested && device.State == DeviceState.Running) {
                int fps = PreviewPolicy.FramesPerSecond(IsVisible, WindowState == WindowState.Minimized,
                    IsActive, DateTimeOffset.UtcNow - device.LastActivity);
                device.PreviewFps = fps;
                if (fps == 0) break;
                long started = Stopwatch.GetTimestamp();
                var frame = await app.Manager.PreviewFrameAsync(device, ct);
                ct.ThrowIfCancellationRequested();
                if (frame != null && !frame.Image_.IsEmpty && frame.Format.Width > 0 && frame.Format.Height > 0) Render(frame);
                int delay = Math.Max(1, (int)(1000.0 / fps - Stopwatch.GetElapsedTime(started).TotalMilliseconds));
                await Task.Delay(delay, ct);
            }
        } catch (OperationCanceledException) { }
        catch (Exception ex) { if (!ct.IsCancellationRequested) status.Text = "画面连接中断：" + ex.Message; }
        finally {
            if (ReferenceEquals(frames, source)) { frames = null; device.PreviewFps = 0; }
            source.Dispose();
        }
    }

    private unsafe void Render(Android.Emulation.Control.Image frame)
    {
        int width = (int)frame.Format.Width, height = (int)frame.Format.Height;
        var bytes = frame.Image_.Span;
        if (bytes.Length < width * height * 3) return;
        if (bitmap == null || bitmap.PixelWidth != width || bitmap.PixelHeight != height) {
            bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Rgb24, null); screen.Source = bitmap;
        }
        imageRotation = frame.Format.Rotation == null ? null : (int)frame.Format.Rotation.Rotation_;
        fixed (byte* pointer = bytes) bitmap.WritePixels(new Int32Rect(0,0,width,height), (IntPtr)pointer, bytes.Length, width * 3);
    }

    private string? Prompt(string title, string hint, string value)
    {
        var dialog = new Window { Title = title, Width = 500, Height = 205, Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize };
        var panel = new StackPanel { Margin = new Thickness(20) }; var input = new TextBox { Text = value, Margin = new Thickness(0,12,0,16) };
        panel.Children.Add(new TextBlock { Text = hint, TextWrapping = TextWrapping.Wrap }); panel.Children.Add(input);
        var ok = new Button { Content = "选择保存位置" }; ok.Click += (_, _) => dialog.DialogResult = true; panel.Children.Add(ok); dialog.Content = panel;
        return dialog.ShowDialog() == true ? input.Text : null;
    }
}
