using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Monitor.App.Services;

internal static class ReleaseCheck
{
    internal const string ReleasesUrl = "https://github.com/DrFanghaiz/Monitor/releases";
    private const string Latest = "https://api.github.com/repos/DrFanghaiz/Monitor/releases/latest";
    internal sealed record Result(string Text, string? Version = null, bool Newer = false);

    public static async Task<Result> CheckAsync(Version installed)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(8) };
        try { return await CheckAsync(client, installed); }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            return new("暂时无法检查更新。");
        }
    }

    internal static async Task<Result> CheckAsync(HttpClient client, Version installed)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Latest);
        request.Headers.UserAgent.ParseAdd("Sentinel-ReleaseCheck");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var response = await client.SendAsync(request);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return new("目前没有可读取的公开正式版。");
        if (!response.IsSuccessStatusCode)
            return new("暂时无法读取发布记录。");

        using var data = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var release = data.RootElement;
        if (release.ValueKind != JsonValueKind.Object
            || !release.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.False
            || !release.TryGetProperty("prerelease", out var candidate) || candidate.ValueKind != JsonValueKind.False
            || !release.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String
            || !Version.TryParse(tag.GetString()?.TrimStart('v', 'V'), out var latest)
            || !release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array
            || !assets.EnumerateArray().Any(asset => asset.ValueKind == JsonValueKind.Object
                && asset.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                && string.Equals(name.GetString(), $"Sentinel-Setup-{latest}-x64.exe", StringComparison.OrdinalIgnoreCase)))
            return new("发布记录中没有可核对的 x64 正式安装包。");

        static Version Normalize(Version version) => new(version.Major, version.Minor,
            Math.Max(0, version.Build), Math.Max(0, version.Revision));
        bool newer = Normalize(latest) > Normalize(installed);
        return new(newer ? $"发现正式版 {latest}。" : $"公开正式版 {latest}，当前版本无需更新。", latest.ToString(), newer);
    }
}
