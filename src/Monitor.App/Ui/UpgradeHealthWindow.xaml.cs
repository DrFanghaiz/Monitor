using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace Monitor.App.Ui;

internal partial class UpgradeHealthWindow : Window
{
    internal UpgradeHealthWindow((string Label, bool Enabled, bool Ready)[] results, string rollback, bool dark)
    {
        InitializeComponent();
        MaxWidth = SystemParameters.WorkArea.Width - 24;
        MaxHeight = SystemParameters.WorkArea.Height - 24;
        var highContrast = SystemParameters.HighContrast;
        Brush Theme(string light, string darkColor, Brush system) => highContrast ? system
            : new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? darkColor : light));

        Resources["UpgradeSurface"] = Theme("#FCFCFD", "#252526", SystemColors.WindowBrush);
        Resources["UpgradeText"] = Theme("#242528", "#F0F0F1", SystemColors.WindowTextBrush);
        Resources["UpgradeSecondary"] = Theme("#5E6067", "#AFB0B5", SystemColors.WindowTextBrush);
        Resources["UpgradeHover"] = Theme("#EDEFF2", "#343538", SystemColors.ControlBrush);
        Resources["UpgradePressed"] = Theme("#E3E6EA", "#3D3E42", SystemColors.ControlBrush);
        Resources["UpgradeOutline"] = Theme("#DADCE0", "#424244", SystemColors.WindowTextBrush);
        Resources["UpgradeLine"] = Theme("#E7E8EB", "#3A3A3D", SystemColors.WindowTextBrush);
        Resources["UpgradeFooter"] = Theme("#F1F2F4", "#202123", SystemColors.ControlBrush);
        Resources["UpgradeFocus"] = Theme("#206EBC", "#79ADE4", SystemColors.HighlightBrush);

        var pending = Theme("#865415", "#DEB57F", SystemColors.WindowTextBrush);

        Checks.ItemsSource = results.Select(check => new
        {
            check.Label,
            Status = !check.Enabled ? "未启用" : check.Ready ? "已确认" : "尚未确认",
            Foreground = check.Enabled && !check.Ready ? pending : (Brush)Resources["UpgradeSecondary"]
        }).ToArray();

        var unconfirmed = results.Where(check => check.Enabled && !check.Ready).ToArray();
        SummaryTitle.Text = unconfirmed.Length switch
        {
            0 => "升级检查已完成",
            1 => $"{unconfirmed[0].Label}尚未确认",
            _ => $"{unconfirmed.Length} 项检查尚未确认"
        };
        SummaryDetail.Text = results.Any(check => check.Enabled) ? "已启用的功能均已确认。" : "此设备未启用相关功能。";
        SummaryDetail.Visibility = unconfirmed.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        RollbackText.Text = rollback;
        Loaded += (_, _) => DoneButton.Focus();
    }

    private void DragCaption(object sender, MouseButtonEventArgs e) => DragMove();

}
