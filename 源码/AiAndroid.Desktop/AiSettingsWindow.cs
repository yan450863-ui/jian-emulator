using AiAndroid.Core;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AiAndroid.Desktop;

public sealed class AiSettingsWindow : Window
{
    private readonly TextBox project = new();
    private readonly TextBox aliases = new();
    private readonly TextBox purpose = new() { MaxLength = 200 };
    private readonly ComboBox abi = new();
    private readonly CheckBox primary = new() { Content = "设为此项目的默认测试机" };
    public bool MakeDefault => primary.IsChecked == true;
    public string ProjectName => ProjectIdentity.Normalize(project.Text);
    public string[] Aliases => aliases.Text.Split([',', '，', ';', '；'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    public string PreferredAbi => (string)((ComboBoxItem)abi.SelectedItem).Tag;
    public string Purpose => ProjectIdentity.NormalizePurpose(purpose.Text);

    public AiSettingsWindow(Device device)
    {
        Style = (Style)Application.Current.FindResource(typeof(Window));
        Title = "AI 设置"; Width = 470; SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new StackPanel { Margin = new Thickness(24) };
        void Field(string label, Control input) {
            panel.Children.Add(new TextBlock { Text = label, Foreground = Brushes.LightSlateGray, Margin = new Thickness(0,0,0,5) });
            input.Margin = new Thickness(0,0,0,14); panel.Children.Add(input);
        }
        project.Text = device.ProjectName; aliases.Text = string.Join(", ", device.ProjectAliases ?? []);
        purpose.Text = device.Purpose;
        Field("项目", project); Field("用途", purpose); Field("别名", aliases);
        foreach (string value in new[] { "auto", "x86_64", "arm64-v8a", "x86", "armeabi-v7a" }) {
            var item = new ComboBoxItem { Content = value == "auto" ? "自动" : value, Tag = value };
            abi.Items.Add(item); if (value == device.PreferredAbi) abi.SelectedItem = item;
        }
        abi.SelectedIndex = Math.Max(0, abi.SelectedIndex); Field("测试架构", abi);
        primary.IsChecked = device.ProjectDefault;
        primary.IsEnabled = !device.ProjectDefault;
        project.TextChanged += (_, _) => { primary.IsEnabled = true; primary.IsChecked = false; };
        panel.Children.Add(primary);
        panel.Children.Add(new TextBlock { Text = device.OsVersion + " · 同一项目每个系统版本可绑定一台。", Foreground = Brushes.LightSlateGray, Margin = new Thickness(0,0,0,14) });
        var save = new Button { Content = "保存", Background = Brushes.MediumAquamarine, Foreground = Brushes.Black };
        save.Click += (_, _) => {
            try { _ = ProjectName; _ = Purpose; foreach (string name in Aliases) ProjectIdentity.Normalize(name); DialogResult = true; }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "配置有误"); }
        };
        panel.Children.Add(save); Content = panel;
    }
}
