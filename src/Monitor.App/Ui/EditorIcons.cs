namespace Monitor.App.Ui;

internal static class EditorIcons
{
    private static readonly Dictionary<string, string> Paths = new(StringComparer.OrdinalIgnoreCase)
    {
        ["pycharm"] = "/icons/pycharm.png",
        ["intellij idea"] = "/icons/intellij.png",
        ["goland"] = "/icons/goland.png",
        ["webstorm"] = "/icons/webstorm.svg",
        ["rider"] = "/icons/rider.png",
        ["android studio"] = "/icons/android-studio.png",
        ["phpstorm"] = "/icons/phpstorm.png",
        ["rustrover"] = "/icons/rustrover.png",
        ["vs code"] = "/icons/vscode.png",
        ["vs code insiders"] = "/icons/vscode-insiders.png",
        ["cursor"] = "/icons/cursor.png",
        ["antigravity"] = "/icons/antigravity.png",
        ["windsurf"] = "/icons/windsurf.png",
        ["zed"] = "/icons/zed.png",
        ["sublime text"] = "/icons/sublime-text.png",
        ["xcode"] = "/icons/xcode.png",
        ["textmate"] = "/icons/textmate.png",
        ["codex"] = "/icons/codex.svg",
    };

    public static string? GetPath(string? editor) =>
        editor == null ? null : Paths.GetValueOrDefault(editor.Trim());

    public static bool IsPackagedFile(string file) =>
        Paths.Values.Contains("/icons/" + file, StringComparer.Ordinal);
}
