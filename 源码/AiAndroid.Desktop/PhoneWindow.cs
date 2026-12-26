using AiAndroid.Core;
using Microsoft.Win32;
using System.Diagnostics;
using System.Threading.Channels;
using PreviewImage = Android.Emulation.Control.Image;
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
    private readonly TextBlock mark = new() { FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 36, TextAlignment = TextAlignment.Center, Margin = new Thickness(0,0,0,18) };
    private readonly TextBlock overlayTitle = new() { FontSize = 23, FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Center };
    private readonly TextBlock overlayHint = new() { FontSize = 13, TextAlignment = TextAlignment.Center, Foreground = Brushes.LightGray, Margin = new Thickness(0,12,0,0), TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock status = new() { Foreground = Brushes.LightSlateGray, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(12,10,12,10) };
    private readonly Button manual;
    private readonly List<Button> liveActions = new();
    private bool CanInput => !device.Resetting && device.State == DeviceState.Running && device.Stage == null && device.PendingSnapshot == null && device.ConnectionState == "connected";
    private readonly TextBlock connectionLabel = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10,0,12,0) };
    private readonly Button startButton, freezeButton, resetButton, closeButton, powerButton;
    private readonly Button? awakeButton;
    private CancellationTokenSource? frames;
    private readonly DispatcherTimer previewTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private PreviewPlan plan;
    private long lastResize;
    private DateTimeOffset activatedAt;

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
        Title = device.Name + " · " + device.OsVersion + " · 简模拟器"; Width = 500; Height = 850; MinWidth = 310; MinHeight = 440;
        AllowDrop = true;
        var root = new Grid(); root.RowDefinitions.Add(new()); root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        root.ColumnDefinitions.Add(new()); root.ColumnDefinitions.Add(new() { Width = new GridLength(94) });
        viewport.Children.Add(screen);
        var overlayStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12) };
        overlayStack.Children.Add(mark);
        overlayStack.Children.Add(overlayTitle); overlayStack.Children.Add(overlayHint);
        overlay = new Border { Background = new SolidColorBrush(Color.FromArgb(190,16,21,31)), Child = overlayStack };
        viewport.Children.Add(overlay); root.Children.Add(viewport);
        var tools = new StackPanel { Margin = new Thickness(7,8,0,0) };
        void Group() => tools.Children.Add(new Border { Background = new SolidColorBrush(Color.FromRgb(45,56,73)), Height = 1, Margin = new Thickness(3,5,10,10) });
        Button Tool(string text, Func<Task> action) {
            var button = new Button { Content = text, Padding = new Thickness(3,8,3,8), FontSize = 12, Margin = new Thickness(0,0,7,5) };
            if (text is "返回" or "主页" or "多任务" or "旋转" or "音量 ＋" or "音量 －" or "截图") liveActions.Add(button);
            button.Click += async (_, _) => await RunAsync(action); tools.Children.Add(button); return button;
        }
        Tool("实例", () => { app.ShowManager(); return Task.CompletedTask; });
        startButton = Tool("启动", () => device.State == DeviceState.Running || device.PortConflict
            ? app.Manager.CheckConnectionAsync(device) : app.Manager.ResumeAsync(device));
        startButton.Foreground = Brushes.MediumAquamarine;
        closeButton = Tool("关闭", () => app.ClosePhoneAsync(device));
        freezeButton = Tool("冻结", () => app.Manager.FreezeAsync(device));
        if (device.IsHarmony) freezeButton.Visibility = Visibility.Collapsed;
        resetButton = Tool("重置", () => app.ResetDeviceAsync(this, device));
        resetButton.ToolTip = "重置运行状态，保留应用和磁盘数据";
        powerButton = Tool("强制关机", () => app.PowerOffDeviceAsync(this, device));
        powerButton.ToolTip = "只结束这台设备的进程，下次从磁盘启动";
        powerButton.Foreground = Brushes.LightSalmon;
        Group();
        Tool(device.IsHarmony ? "安装 HAP" : "安装 APK", async () => {
            var dialog = new OpenFileDialog { Filter = device.IsHarmony ? "鸿蒙安装包 (*.hap)|*.hap" : "安卓安装包 (*.apk)|*.apk", Multiselect = true, Title = "选择安装包，可多选" };
            if (dialog.ShowDialog(this) == true) await RunImportAsync(dialog.FileNames);
        });
        Tool("返回", () => app.Manager.KeyAsync(device, 4));
        Tool("主页", () => app.Manager.KeyAsync(device, 3));
        if (!device.IsHarmony) Tool("多任务", () => app.Manager.KeyAsync(device, 187));
        if (!device.IsHarmony) Tool("旋转", async () => { rotation = (rotation + 1) % 4; await Dispatch("act", new() { ["kind"] = "rotate", ["rotation"] = rotation }); });
        if (!device.IsHarmony) Tool("音量 ＋", () => app.Manager.KeyAsync(device, 24));
        if (!device.IsHarmony) Tool("音量 －", () => app.Manager.KeyAsync(device, 25));
        Group();
        Tool("截图", async () => {
            var dialog = new SaveFileDialog { Filter = "PNG 图片|*.png", FileName = device.Name + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".png" };
            if (dialog.ShowDialog(this) == true) await File.WriteAllBytesAsync(dialog.FileName, await app.Manager.ScreenshotAsync(device, true, false));
        });
        if (!device.IsHarmony) Tool("导入文件", async () => {
            var dialog = new OpenFileDialog { Multiselect = true, Title = "选择 APK 或文件" };
            if (dialog.ShowDialog(this) == true) await RunImportAsync(dialog.FileNames);
        });
        if (!device.IsHarmony) Tool("导出文件", async () => {
            string? remote = Prompt("导出手机文件", "手机文件路径，例如 /sdcard/Download/report.txt", "/sdcard/Download/");
            if (string.IsNullOrWhiteSpace(remote)) return;
            var dialog = new SaveFileDialog { FileName = Path.GetFileName(remote), OverwritePrompt = true };
            if (dialog.ShowDialog(this) != true) return;
            await Dispatch("pull", new() { ["localPath"] = dialog.FileName, ["remotePath"] = remote });
        });
        Tool("日志", async () => {
            var logs = await Dispatch("logs", new());
            new Window { Title = device.Name + (device.IsHarmony ? " · HiLog" : " · Logcat"), Width = 850, Height = 600, Owner = this,
                Content = new TextBox { Text = logs?.ToString() ?? "", IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = new FontFamily("Consolas"), FontSize = 12 } }.Show();
        });
        Group();
        if (!device.IsHarmony) awakeButton = Tool("保持运行", async () => {
            await Dispatch("keep_awake", new() { ["seconds"] = device.KeepAwakeUntil > DateTimeOffset.UtcNow ? 0 : 3600 });
        });
        manual = Tool("人工接管", async () => { await Dispatch("manual_control", new() { ["enabled"] = !device.ManualControl }); });
        var toolScroll = new ScrollViewer { Content = tools, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetColumn(toolScroll, 1); root.Children.Add(toolScroll);
        var footer = new DockPanel();
        DockPanel.SetDock(connectionLabel, Dock.Right); footer.Children.Add(connectionLabel); footer.Children.Add(status);
        Grid.SetRow(footer, 1); Grid.SetColumnSpan(footer, 2); root.Children.Add(footer); Content = root;

        previewTimer.Tick += (_, _) => RefreshPreview();
        viewport.SizeChanged += (_, _) => { lastResize = Stopwatch.GetTimestamp(); down = null; downFrame = null; wakeClick = false; };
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
                return;
            }
            var start = down; var gestureFrame = downFrame; down = null; downFrame = null;
            var end = DisplayPoint(e.GetPosition(viewport));
            if (start == null || end == null || gestureFrame == null || gestureFrame != CurrentFrame() || !CanInput) return;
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
            if (!CanInput) return;
            e.Handled = true; var p = DisplayPoint(e.GetPosition(viewport)); if (p == null) return;
            var frame = CurrentFrame(); if (frame == null) return;
            var geometry = frame.Value;
            await RunAsync(async () => await app.Manager.ActFromScreenAsync(device, new() { ["kind"] = "wheel", ["x"] = p.Value.X,
                ["y"] = p.Value.Y, ["up"] = e.Delta > 0 }, geometry.Width, geometry.Height, geometry.Rotation));
        };
        viewport.PreviewTextInput += async (_, e) => {
            if (!CanInput || string.IsNullOrEmpty(e.Text) || e.Text.Any(char.IsControl)) return;
            e.Handled = true; await RunAsync(async () => await app.Manager.ActAsync(device, new() { ["kind"] = "text", ["text"] = e.Text }));
        };
        viewport.PreviewKeyDown += async (_, e) => {
            if (!CanInput) return;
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
            await RunImportAsync(files);
        };
        Closing += (_, e) => {
            if (PermitClose) return;
            e.Cancel = true;
            if (device.Resetting) return;
            Dispatcher.BeginInvoke(new Action(async () => await RunAsync(() => app.ClosePhoneAsync(device))));
        };
        IsVisibleChanged += (_, _) => UpdateState();
        StateChanged += (_, _) => UpdateState();
        Activated += (_, _) => { activatedAt = DateTimeOffset.UtcNow; UpdateState(); };
        Deactivated += (_, _) => UpdateState();
        app.Manager.Changed += OnDeviceChanged;
        Closed += (_, _) => { previewTimer.Stop(); StopPreview(); app.Manager.Changed -= OnDeviceChanged; };
        UpdateState();
    }

    private void OnDeviceChanged(Device changed) { if (changed.Id == device.Id) Dispatcher.BeginInvoke(UpdateState); }
    private Task<object> Dispatch(string action, JsonObject args) { args["instanceId"] = device.Id; return app.Manager.DispatchAsync(action, args, false); }
    private Task RunImportAsync(IEnumerable<string> paths) => RunAsync(async () => {
        var files = paths.Where(File.Exists).ToArray();
        if (files.Length == 0) return;
        foreach (string file in files) {
            if (Path.GetExtension(file).Equals(device.IsHarmony ? ".hap" : ".apk", StringComparison.OrdinalIgnoreCase))
                await Dispatch("install_apk", new() { ["path"] = file, ["grantPermissions"] = true });
            else
                await Dispatch("push", new() { ["localPath"] = file, ["remotePath"] = "" });
        }
        status.Text = $"已导入 {files.Length} 个文件";
    });
    private async Task RunAsync(Func<Task> action) {
        try { await action(); UpdateState(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { status.Text = ex.Message; if (IsVisible) MessageBox.Show(this, ex.Message, "操作未完成", MessageBoxButton.OK, MessageBoxImage.Warning); }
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
        Title = device.Name + " · " + device.OsVersion + " · 简模拟器";
        bool running = device.State == DeviceState.Running;
        bool issue = device.PortConflict || device.ConnectionError != null;
        overlay.Visibility = CanInput ? Visibility.Collapsed : Visibility.Visible;
        mark.Text = issue ? "\uE7BA" : device.IsBusy || running ? "\uE895" : device.State == DeviceState.Frozen ? "\uE769" : "\uE768";
        mark.Foreground = issue ? Brushes.LightSalmon : Brushes.MediumAquamarine;
        overlayTitle.Text = device.PendingSnapshot != null ? "等待引擎退出" : device.Stage ??
            (device.ConnectionState == "checking" ? "正在连接" : device.StateLabel);
        overlayHint.Text = issue ? (device.ConnectionError ?? device.Error) + "\n先点“检查连接”。仍无响应时可点“重置”。" :
            device.PendingSnapshot != null ? "快照已保存，等待退出后确认。" : device.IsBusy ? "" : device.State switch {
                DeviceState.Frozen => "点击画面恢复上次现场", DeviceState.Stopped => "点击画面启动", _ => "" };
        status.ToolTip = device.ConnectionError ?? device.Error ?? device.FreezeWarning ?? device.Notice;
        status.Foreground = issue ? Brushes.LightSalmon : (Brush)app.FindResource("Muted");
        connectionLabel.Text = issue ? "●  待检查" : device.ConnectionState switch {
            "connected" => "●  已连接", "checking" => "●  连接中", _ => "●  离线" };
        connectionLabel.Foreground = issue ? Brushes.LightSalmon : CanInput ? Brushes.MediumAquamarine : Brushes.LightSlateGray;
        viewport.IsHitTestVisible = CanInput || !running && !device.IsBusy && !issue && device.PendingSnapshot == null;
        startButton.Content = running || issue ? "检查连接" : device.State == DeviceState.Frozen ? "恢复" : "启动";
        startButton.IsEnabled = !device.IsBusy && device.PendingSnapshot == null;
        resetButton.IsEnabled = !device.IsBusy;
        closeButton.IsEnabled = !device.Resetting;
        powerButton.IsEnabled = !device.Resetting;
        if (awakeButton != null) {
            bool held = device.KeepAwakeUntil > DateTimeOffset.UtcNow;
            awakeButton.Content = held ? "取消保持" : "保持运行";
            awakeButton.ToolTip = held ? $"保持运行至 {device.KeepAwakeUntil!.Value.ToLocalTime():HH:mm:ss}，点击恢复空闲冻结" : "一小时内不自动冻结";
            awakeButton.IsEnabled = running && !device.IsBusy;
        }
        freezeButton.IsEnabled = CanInput && !device.IsBusy;
        foreach (var action in liveActions) action.IsEnabled = CanInput;
        if (!CanInput) { viewport.ReleaseMouseCapture(); down = null; downFrame = null; wakeClick = false; }
        bool visible = IsVisible && WindowState != WindowState.Minimized;
        if (!visible || device.State == DeviceState.Stopped) { screen.Source = null; bitmap = null; imageRotation = null; }
        manual.Content = device.ManualControl ? "交回 AI" : "人工接管";
        status.Text = device.Stage ?? device.ConnectionError ?? device.Error ?? device.FreezeWarning ?? device.Notice ?? (device.StateLabel + (device.KeepAwakeUntil > DateTimeOffset.UtcNow ? " · 暂时保持运行" : "") + (device.ManualControl ? " · 人工接管中" : ""));
        previewTimer.IsEnabled = CanInput && visible && (IsActive || !device.BackgroundSaver);
        RefreshPreview();
        if (visible && device.State == DeviceState.Frozen && File.Exists(app.Manager.PreviewPath(device))) {
            try {
                var image = new BitmapImage(); image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad;
                image.UriSource = new Uri(app.Manager.PreviewPath(device)); image.EndInit(); image.Freeze(); screen.Source = image; bitmap = null;
            } catch { }
        }
    }

    private void StopPreview()
    {
        var old = frames;
        frames = null; plan = default;
        device.PreviewFps = 0; device.PreviewMode = "off";
        old?.Cancel();
    }

    private void RefreshPreview()
    {
        if (!previewTimer.IsEnabled || device.State != DeviceState.Running) { StopPreview(); return; }
        if (frames != null && (down != null || Stopwatch.GetElapsedTime(lastResize).TotalMilliseconds < 180)) return;
        var dpi = VisualTreeHelper.GetDpi(viewport);
        var recent = activatedAt > device.LastActivity ? activatedAt : device.LastActivity;
        int fps = PreviewPolicy.FramesPerSecond(IsVisible, WindowState == WindowState.Minimized,
            IsActive, DateTimeOffset.UtcNow - recent, device.FrameLimit, device.BackgroundSaver);
        var next = PreviewPolicy.Plan(device, viewport.ActualWidth * dpi.DpiScaleX, viewport.ActualHeight * dpi.DpiScaleY, fps);
        if (next == plan && frames != null) return;
        StopPreview();
        if (next.Fps == 0) return;
        plan = next; device.PreviewFps = plan.Fps;
        frames = new(); _ = RenderLoopAsync(frames, plan);
    }

    private async Task StreamAsync(PreviewPlan request, CancellationToken ct)
    {
        // Decode on a worker. The dispatcher consumes only the newest available frame.
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var channel = Channel.CreateBounded<PreviewImage>(new BoundedChannelOptions(1) {
            SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest });
        var producer = Task.Run(async () => {
            try {
                await foreach (var frame in app.Manager.StreamPreview(device, request, lifetime.Token))
                    if (!frame.Image_.IsEmpty && frame.Format is { Width: > 0, Height: > 0 }) channel.Writer.TryWrite(frame);
                channel.Writer.TryComplete();
            } catch (Exception ex) { channel.Writer.TryComplete(ex); }
        });
        try {
            using var nextFrame = CancellationTokenSource.CreateLinkedTokenSource(ct);
            nextFrame.CancelAfter(TimeSpan.FromSeconds(4));
            bool received = false;
            long last = 0;
            while (await channel.Reader.WaitToReadAsync(nextFrame.Token)) {
                nextFrame.CancelAfter(TimeSpan.FromSeconds(6));
                ct.ThrowIfCancellationRequested();
                if (received) {
                    double wait = 1000d / request.Fps - Stopwatch.GetElapsedTime(last).TotalMilliseconds;
                    if (wait > 0) await Task.Delay((int)Math.Ceiling(wait), ct);
                }
                ct.ThrowIfCancellationRequested();
                if (!channel.Reader.TryRead(out var newest)) continue;
                last = Stopwatch.GetTimestamp(); received = true;
                Render(newest);
            }
        } finally { lifetime.Cancel(); await producer; }
    }

    private async Task RenderLoopAsync(CancellationTokenSource source, PreviewPlan request)
    {
        CancellationToken ct = source.Token;
        try {
            if (!device.IsHarmony && request.Fps > 2) {
                device.PreviewMode = "stream";
                try { await StreamAsync(request, ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested) { Trace.TraceWarning("画面流切换到单帧预览：" + ex.Message); }
                ct.ThrowIfCancellationRequested();
            }
            device.PreviewMode = device.IsHarmony ? "hdc" : "poll";
            while (!ct.IsCancellationRequested && device.State == DeviceState.Running) {
                long started = Stopwatch.GetTimestamp();
                try {
                    if (device.IsHarmony) {
                        var png = await app.Manager.HarmonyPreviewAsync(device, ct);
                        ct.ThrowIfCancellationRequested();
                        if (png != null) {
                            using var stream = new MemoryStream(png);
                            bitmap = new WriteableBitmap(BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad));
                            screen.Source = bitmap; Interlocked.Increment(ref device.RenderedFrames);
                        }
                    } else {
                        var frame = await app.Manager.PreviewFrameAsync(device, request, ct);
                        ct.ThrowIfCancellationRequested();
                        if (frame != null && !frame.Image_.IsEmpty && frame.Format is { Width: > 0, Height: > 0 }) Render(frame);
                    }
                } catch (Exception) when (!ct.IsCancellationRequested && device.State == DeviceState.Running) {
                    await Task.Delay(500, ct); continue;
                }
                await Task.Delay(Math.Max(1, (int)(1000d / request.Fps - Stopwatch.GetElapsedTime(started).TotalMilliseconds)), ct);
            }
        } catch (Exception) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { status.Text = "画面连接中断：" + ex.Message; }
        finally {
            if (ReferenceEquals(frames, source)) { frames = null; device.PreviewFps = 0; device.PreviewMode = "off"; }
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
        Interlocked.Increment(ref device.RenderedFrames);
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
