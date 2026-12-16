namespace Monitor.App.Ui;

/// <summary>
/// 自绘菜单的一项。4.7.22 起托盘菜单与 HUD 右键菜单共用同一套渲染，
/// 这里只描述「有什么」，样式与交互都在 <see cref="TrayMenuWindow"/> 里统一实现。
/// </summary>
public sealed record MenuItemSpec(
    string Text,
    Action Run,
    bool IsToggle = false,
    bool Checked = false,
    bool Danger = false,
    bool Separator = false)
{
    public static MenuItemSpec Action(string text, Action run, bool danger = false) => new(text, run, Danger: danger);
    public static MenuItemSpec Toggle(string text, bool isChecked, Action run) => new(text, run, IsToggle: true, Checked: isChecked);
    public static MenuItemSpec Divider() => new(string.Empty, static () => { }, Separator: true);
}
