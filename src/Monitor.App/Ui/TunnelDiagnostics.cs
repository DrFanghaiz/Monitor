using Monitor.App.Infrastructure.Config;
using Monitor.App.Services;

namespace Monitor.App.Ui;

public enum TunnelDiagnosticAction
{
    None,
    SwitchHttp2AndReconnect,
    ProbeNow,
    Reconnect,
    Authorize,
    Reconfigure
}

public sealed record TunnelDiagnosticView(
    string StateKind, string BadgeText, string? Headline, string? Advice,
    TunnelDiagnosticAction SuggestedAction, string? SuggestedActionLabel, string TechnicalDetails);

public static class TunnelDiagnostics
{
    public static TunnelDiagnosticView Describe(TunnelStatus status, AppSettings settings, bool hasOriginCert)
    {
        var protocol = status.ActiveProtocol switch
        {
            "http2" => "HTTP/2",
            "quic" => "QUIC",
            _ => AppSettings.NormalizeCloudflareProtocol(settings.CloudflareProtocol) == "http2" ? "HTTP/2" : "自动"
        };
        var details = $"""
            传输协议：{protocol}
            活动通道：{status.ActiveConnections}
            公网地址：{status.ConfiguredUrl ?? status.PublicUrl ?? status.LastVerifiedUrl ?? "—"}
            最近成功：{status.LastSuccessfulAt?.ToString("yyyy-MM-dd HH:mm:ss") ?? "—"}
            最近检测：{status.LastHealthCheckAt?.ToString("yyyy-MM-dd HH:mm:ss") ?? "—"}
            失败分类：{status.FailureCategory ?? "—"}
            连续失败：{status.ConsecutiveFailures}
            回测：{status.ProbeError ?? "—"}
            错误：{status.Error ?? "—"}
            警告：{status.Warning ?? "—"}
            """;

        TunnelDiagnosticView Issue(string headline, string advice, TunnelDiagnosticAction action = TunnelDiagnosticAction.None,
            string? label = null) =>
            new("err", "连接异常", headline, advice, action, label, details);

        var failure = $"{status.Error}\n{status.ProbeError}";
        bool Contains(string text) => failure.Contains(text, StringComparison.OrdinalIgnoreCase);

        if (status.HealthState == "connected")
            return new("ok", "公网已连通", null, null, TunnelDiagnosticAction.None, null, details);
        if (status.HealthState == "rechecking")
            return new("warn", "公网复查中", "正在复查公网连通性",
                "检测到短暂回测异常，当前保留最近一次已验证地址并正在自动复查。",
                TunnelDiagnosticAction.ProbeNow, "立即复测", details);
        if (status.HealthState == "tunnel_up_probe_failed" && status.ActiveConnections > 0)
        {
            var (badge, headline) = status.FailureCategory switch
            {
                "dns_failed" => ("隧道已连 · 本机 DNS 解析失败", "本机 DNS 暂时无法解析公网地址"),
                "tls_failed" => ("隧道已连 · 本机 TLS 握手失败", "本机访问公网地址时 TLS 握手失败"),
                "connect_timeout" => ("隧道已连 · 本机建连超时", "本机连接公网地址超时"),
                "probe_timeout" => ("隧道已连 · 本机回测超时", "本机暂时无法验证公网地址"),
                _ => ("隧道已连 · 本机回测失败", "本机暂时无法验证公网地址")
            };
            return new("warn", badge, headline,
                "请直接打开链接，或在另一台设备上访问后再复测。", TunnelDiagnosticAction.ProbeNow, "立即复测", details);
        }

        if (status.Error != null || status.HealthState == "error")
        {
            if (Contains("already exists") || Contains("绑定域名失败"))
                return Issue("域名绑定失败", "请在 Cloudflare 检查并清理冲突的旧解析记录，或改用尚未绑定的子域名。",
                    TunnelDiagnosticAction.Reconfigure, "检查域名设置");
            if (status.FailureCategory == "http_proxy_error" || Contains("HTTP 502") || Contains("HTTP 503") || Contains("HTTP 504"))
                return Issue("公网代理链路返回错误", "Cloudflare 边缘或回源链路暂时返回 502/503/504，请稍候复测或在 Cloudflare 核对隧道映射。",
                    TunnelDiagnosticAction.Reconfigure, "检查域名设置");
            if (status.FailureCategory == "instance_mismatch" || Contains("不是当前设备的 Sentinel") || Contains("HTTP 404") || Contains("HTTP 530"))
                return Issue("域名未正确指向本机", "请在 Cloudflare 核对该域名绑定的隧道，再重新配置或复测。",
                    TunnelDiagnosticAction.Reconfigure, "检查域名设置");
            if (Contains("无法解密") || Contains("凭据") || Contains("authorization") || Contains("cert.pem") || Contains("授权失败"))
                return Issue("Cloudflare 授权或隧道凭据需要处理", hasOriginCert
                    ? "请核对现有授权账号，重新授权后再配置固定域名。"
                    : "请先完成 Cloudflare 授权，再重新配置固定域名。",
                    TunnelDiagnosticAction.Authorize, "前往 Cloudflare 授权");
            if (status.FailureCategory == "local_web_unavailable" || Contains("Web 服务") || Contains("管理员密码"))
                return Issue("公网发布的前置条件未满足", status.FailureCategory == "local_web_unavailable" || Contains("Web 服务")
                    ? "请先启动本机 Web 服务，再返回这里开启发布。"
                    : "请先设置或验证管理员密码，再返回这里开启发布。");
            if (Contains("新子域名") || Contains("完整子域名"))
                return Issue("请检查固定访问域名", "请填写接入 Cloudflare 且尚未绑定的完整子域名。",
                    TunnelDiagnosticAction.Reconfigure, "修改域名");
            if (status.FailureCategory == "dns_failed")
                return Issue("本机 DNS 解析公网地址失败", "请检查本机 DNS 设置或网络连通性，然后点击复测或重新连接。",
                    TunnelDiagnosticAction.ProbeNow, "立即复测");
            if (status.FailureCategory == "tls_failed")
                return Issue("公网 TLS 握手失败", "请检查网络代理、防火墙或系统时间后重试。",
                    TunnelDiagnosticAction.ProbeNow, "立即复测");
            failure += "\n" + status.Warning;
            if (status.ActiveConnections == 0 && (status.FailureCategory is "edges_lost" or "connect_timeout" || Contains("7844") || Contains("quic")
                || Contains("DialContext") || Contains("i/o timeout") || Contains("公网检查超时") || Contains("公网建连超时")))
                return AppSettings.NormalizeCloudflareProtocol(settings.CloudflareProtocol) == "http2"
                    ? Issue("本机暂时连不上 Cloudflare", "请确认当前网络允许连接 Cloudflare，然后重试。",
                        TunnelDiagnosticAction.Reconnect, "重新连接")
                    : Issue("本机暂时连不上 Cloudflare", "可切换到 HTTP/2 兼容模式后再试。",
                        TunnelDiagnosticAction.SwitchHttp2AndReconnect, "切换 HTTP/2 并重连");
            return Issue("公网发布遇到异常", "请查看技术详情并确认网络和配置，然后重新连接。",
                TunnelDiagnosticAction.Reconnect, "重新连接");
        }
        if (status.Configuring || status.HealthState == "starting")
            return new("busy", "正在连接…", null, null, TunnelDiagnosticAction.None, null, details);
        return new("idle", "未开启", null, null, TunnelDiagnosticAction.None, null, details);
    }
}
