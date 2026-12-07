using AiAndroid.Core;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AiAndroid.Desktop;

public sealed class BuildProjectWindow : Window
{
    private readonly TextBox projectDirectory = new();
    private readonly TextBox task = new();
    private readonly ComboBox abi = new();
    public BuildProjectSettings Settings { get; private set; } = new("", "assembleDebug");

    public BuildProjectWindow(BuildProjectSettings? current, string preferredAbi = "auto")
    {
        Style = (Style)Application.Current.FindResource(typeof(Window));
        Title = "源码项目"; Width = 620; SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        projectDirectory.Text = current?.ProjectDirectory ?? "";
        task.Text = current?.Task ?? "assembleDebug";

        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock { Text = "源码目录", Foreground = Brushes.LightSlateGray, Margin = new Thickness(0, 0, 0, 5) });
        var pathRow = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var browse = new Button { Content = "选择", Width = 76, Margin = new Thickness(8, 0, 0, 0) };
        DockPanel.SetDock(browse, Dock.Right); pathRow.Children.Add(browse); pathRow.Children.Add(projectDirectory); panel.Children.Add(pathRow);
        browse.Click += (_, _) => {
            using var picker = new System.Windows.Forms.FolderBrowserDialog { SelectedPath = Directory.Exists(projectDirectory.Text) ? projectDirectory.Text : "", ShowNewFolderButton = false };
            if (picker.ShowDialog() == System.Windows.Forms.DialogResult.OK) projectDirectory.Text = picker.SelectedPath;
        };

        panel.Children.Add(new TextBlock { Text = "Gradle 任务", Foreground = Brushes.LightSlateGray, Margin = new Thickness(0, 0, 0, 5) });
        task.Margin = new Thickness(0, 0, 0, 12); panel.Children.Add(task);
        panel.Children.Add(new TextBlock { Text = "测试架构", Foreground = Brushes.LightSlateGray, Margin = new Thickness(0,0,0,5) });
        foreach (string value in new[] { "auto", "x86_64", "arm64-v8a", "x86", "armeabi-v7a" }) {
            var item = new ComboBoxItem { Content = value == "auto" ? "自动" : value, Tag = value };
            abi.Items.Add(item); if (value == (current?.PreferredAbi ?? preferredAbi)) abi.SelectedItem = item;
        }
        abi.SelectedIndex = Math.Max(0, abi.SelectedIndex); abi.Margin = new Thickness(0,0,0,12); panel.Children.Add(abi);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "取消", Width = 82, Margin = new Thickness(0, 0, 8, 0) };
        cancel.Click += (_, _) => DialogResult = false;
        var save = new Button { Content = "保存", Width = 82, Background = Brushes.MediumAquamarine, Foreground = Brushes.Black };
        save.Click += (_, _) => {
            try { Settings = GradleApkBuilder.Validate(projectDirectory.Text, task.Text, (string)((ComboBoxItem)abi.SelectedItem).Tag); DialogResult = true; }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "配置有误", MessageBoxButton.OK, MessageBoxImage.Warning); }
        };
        buttons.Children.Add(cancel); buttons.Children.Add(save); panel.Children.Add(buttons);
        Content = panel;
    }
}
