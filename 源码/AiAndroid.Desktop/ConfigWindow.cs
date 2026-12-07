using AiAndroid.Core;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AiAndroid.Desktop;

public sealed class ConfigWindow : Window
{
    private readonly Dictionary<string, TextBox> inputs = new();
    public string DeviceName => inputs["名称"].Text;
    public int Cores => int.Parse(inputs["CPU 核数"].Text);
    public int MemoryMb => int.Parse(inputs["内存 MB"].Text);
    public int ScreenWidth => int.Parse(inputs["宽度 px"].Text);
    public int ScreenHeight => int.Parse(inputs["高度 px"].Text);
    public int IdleSeconds => (int)(double.Parse(inputs["空闲分钟（0 为关闭）"].Text) * 60);
    public ConfigWindow(Device? d)
    {
        Style = (Style)Application.Current.FindResource(typeof(Window));
        Title = d == null ? "新建安卓实例" : "实例设置"; Width = 410; SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new StackPanel { Margin = new Thickness(26) };
        void Field(string label, string value, bool enabled = true) {
            panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0,0,0,5), Foreground = Brushes.LightSlateGray });
            var box = new TextBox { Text = value, Margin = new Thickness(0,0,0,12), IsEnabled = enabled }; inputs[label] = box; panel.Children.Add(box);
        }
        bool hardware = d == null || d.State == DeviceState.Stopped && (d.Snapshot == null || !d.RestoreSnapshotOnStart);
        Field("名称", d?.Name ?? "安卓手机 " + DateTime.Now.ToString("HHmm"));
        Field("CPU 核数", (d?.Cores ?? 2).ToString(), hardware);
        Field("内存 MB", (d?.MemoryMb ?? 2048).ToString(), hardware);
        Field("宽度 px", (d?.Width ?? 540).ToString(), hardware);
        Field("高度 px", (d?.Height ?? 1200).ToString(), hardware);
        Field("空闲分钟（0 为关闭）", ((d?.IdleSeconds ?? 300) / 60.0).ToString());
        var save = new Button { Content = "保存", Background = Brushes.MediumAquamarine, Foreground = Brushes.Black, Margin = new Thickness(0,6,0,0) };
        save.Click += (_, _) => {
            try {
                if (string.IsNullOrWhiteSpace(DeviceName) || Cores < 1 || Cores > 8 || MemoryMb < 1536 || MemoryMb > 8192 ||
                    ScreenWidth < 320 || ScreenWidth > 2160 || ScreenHeight < 480 || ScreenHeight > 3840 ||
                    ScreenWidth % 2 != 0 || ScreenHeight % 2 != 0 || IdleSeconds < 0 || IdleSeconds > 86400) throw new Exception("请填写有效配置；分辨率须为偶数，内存支持 1536～8192MB。");
                DialogResult = true;
            } catch (Exception ex) { MessageBox.Show(this, ex.Message, "配置有误"); }
        }; panel.Children.Add(save); Content = panel;
    }
}
