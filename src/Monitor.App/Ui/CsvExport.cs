using System.IO;
using System.Text;
using System.Windows;
using Microsoft.Win32;

namespace Monitor.App.Ui;

internal static class CsvExport
{
    public static async Task<bool> SaveAsync(string fileName, string[] headers, Func<IEnumerable<string?[]>> read, Func<bool> canWrite)
    {
        var path = await Application.Current.Dispatcher.InvokeAsync(() =>
        {
            var dialog = new SaveFileDialog
            {
                FileName = fileName,
                DefaultExt = ".csv",
                Filter = "CSV 文件 (*.csv)|*.csv"
            };
            return dialog.ShowDialog(Application.Current.MainWindow) == true ? dialog.FileName : null;
        });
        return path is not null && await WriteAuthorizedAsync(path, headers, read, canWrite);
    }

    internal static async Task<bool> WriteAuthorizedAsync(string path, string[] headers,
        Func<IEnumerable<string?[]>> read, Func<bool> canWrite)
    {
        if (!canWrite()) return false;
        var content = await Task.Run(() => Build(headers, read()));
        if (!canWrite()) return false;
        await File.WriteAllTextAsync(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        return true;
    }

    internal static string Build(string[] headers, IEnumerable<string?[]> rows)
    {
        var csv = new StringBuilder();
        Append(headers);
        foreach (var row in rows) Append(row);
        return csv.ToString();

        void Append(string?[] row)
        {
            csv.AppendJoin(',', row.Select(field =>
            {
                var text = field ?? "";
                // 电子表格可执行以这些字符开头的公式，即使字段已被双引号包住。
                var trimmed = text.TrimStart();
                if (trimmed.Length > 0 && trimmed[0] is '=' or '+' or '-' or '@' or '＝' or '＋' or '－' or '＠')
                    text = "'" + text;
                return "\"" + text.Replace("\"", "\"\"") + "\"";
            }));
            csv.Append("\r\n");
        }
    }
}
