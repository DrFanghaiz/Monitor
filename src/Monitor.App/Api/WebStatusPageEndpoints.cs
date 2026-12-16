using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Monitor.App.Infrastructure.Config;
using Monitor.App.Infrastructure.Security;
using Monitor.App.Repositories;
using Monitor.App.Services;
using Monitor.App.Ui;

namespace Monitor.App.Api;

public static class WebStatusPageEndpoints
{
    public static void MapWebStatusPages(this WebApplication app)
    {
        app.MapGet("/api/public/health", (HttpContext ctx, WebServerInfo info) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new { instance_id = info.InstanceId });
        });

        app.MapPublicPageAssets();

        app.MapGet("/icons/{file}", (HttpContext ctx, string file) =>
        {
            if (!EditorIcons.IsPackagedFile(file)) return Results.NotFound();
            var icon = Path.Combine(AppContext.BaseDirectory, "wwwroot", "icons", file);
            if (!File.Exists(icon)) return Results.NotFound();
            ctx.Response.Headers.CacheControl = "public, max-age=3600";
            return Results.File(icon, file.EndsWith(".svg", StringComparison.Ordinal) ? "image/svg+xml" : "image/png");
        });

        app.MapGet("/api/remote/sessions/public", (HttpContext ctx, IRemoteSessionRepository repo, AppSettings cfg) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            var visible = cfg.PublishRemoteHistory;
            var names = cfg.PublishOperatorNames;
            var sessions = visible ? repo.GetRecentRemoteSessions(5, includeActive: false)
                .Select(session => PublicSessionView.From(session, names)).ToArray() : [];
            return Results.Ok(new { visible, show_operator_names = names, sessions });
        });

        app.MapGet("/", (HttpContext ctx, StatusService status, IRemoteSessionRepository repo, AppSettings cfg) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            var nonce = WebSecurityHeaders.AllowPageInlineAssets(ctx.Response);
            return Results.Content(BuildPage(status.GetPublicSnapshot(), cfg.PublishRemoteHistory ? repo.GetRecentRemoteSessions(5, includeActive: false) : [], cfg, nonce),
                "text/html; charset=utf-8");
        });

        app.MapGet("/status", (HttpContext ctx, StatusService status, IRemoteSessionRepository repo, AppSettings cfg) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            var nonce = WebSecurityHeaders.AllowPageInlineAssets(ctx.Response);
            return Results.Content(BuildPage(status.GetPublicSnapshot(), cfg.PublishRemoteHistory ? repo.GetRecentRemoteSessions(5, includeActive: false) : [], cfg, nonce),
                "text/html; charset=utf-8");
        });
    }

    internal static void MapPublicPageAssets(this WebApplication app)
    {
        app.MapGet("/favicon.ico", () => Results.File(
            Path.Combine(AppContext.BaseDirectory, "wwwroot", "icons", "sentinel.png"), "image/png"));

        app.MapGet("/fonts/{file}", (HttpContext ctx, string file) =>
        {
            if (file is not ("geist-mono-latin.woff2" or "geist-mono-latin-ext.woff2")) return Results.NotFound();
            var font = Path.Combine(AppContext.BaseDirectory, "wwwroot", "fonts", file);
            if (!File.Exists(font)) return Results.NotFound();
            ctx.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
            return Results.File(font, "font/woff2");
        });
    }

    internal const string SharedPageStyles = """
@font-face {
  font-family: "Geist Mono";
  font-style: normal;
  font-weight: 100 900;
  font-display: swap;
  src: url("/fonts/geist-mono-latin-ext.woff2") format("woff2");
  unicode-range: U+0100-02BA, U+02BD-02C5, U+02C7-02CC, U+02CE-02D7, U+02DD-02FF, U+0304, U+0308, U+0329, U+1D00-1DBF, U+1E00-1E9F, U+1EF2-1EFF, U+2020, U+20A0-20AB, U+20AD-20C4, U+2113, U+2C60-2C7F, U+A720-A7FF;
}
@font-face {
  font-family: "Geist Mono";
  font-style: normal;
  font-weight: 100 900;
  font-display: swap;
  src: url("/fonts/geist-mono-latin.woff2") format("woff2");
  unicode-range: U+0000-00FF, U+0131, U+0152-0153, U+02BB-02BC, U+02C6, U+02DA, U+02DC, U+0304, U+0308, U+0329, U+2000-206F, U+20AC, U+2122, U+2191, U+2193, U+2212, U+2215, U+FEFF, U+FFFD;
}
:root {
  --sans: -apple-system, BlinkMacSystemFont, "Segoe UI", "PingFang SC", "Helvetica Neue", "Noto Sans", "Microsoft YaHei", sans-serif;
  --mono: "Geist Mono", ui-monospace, "SF Mono", "Cascadia Mono", Menlo, Consolas, monospace;
  --bg: #f5f4f1;
  --card: #fdfcfa;
  --s2: #ebe8e2;
  --line: rgba(38, 37, 35, 0.11);
  --line-strong: rgba(38, 37, 35, 0.19);
  --text: #262523;
  --text2: #4a4742;
  --muted: #635e57;
  --green: #3d6b35;
  --green-s: rgba(95, 138, 82, 0.12);
  --red: #b03e26;
  --red-s: rgba(184, 74, 50, 0.12);
  --amber: #85590c;
  --amber-s: rgba(168, 122, 26, 0.13);
  --blue: #2e5d87;
  --blue-s: rgba(79, 126, 166, 0.13);
  --offline: #635e57;
  --offline-s: rgba(99, 94, 87, 0.12);
  --rx: #4f7ea6;
  --tx: #c8623f;
  --disc: #ece8e1;
  --disc-ink: #3b3936;
  --marker: #c8623f;
  --btn-bg: #262523;
  --btn-fg: #fdfcfa;
  --shadow: 0 1px 2px rgba(0, 0, 0, 0.04);
  color-scheme: light;
}
@media (prefers-color-scheme: dark) {
  :root:not([data-theme="light"]) {
    --bg: #1a1917;
    --card: #232120;
    --s2: #2f2d2a;
    --line: rgba(255, 247, 240, 0.11);
    --line-strong: rgba(255, 247, 240, 0.20);
    --text: #f2ece5;
    --text2: #d4cdc4;
    --muted: #a8a198;
    --green: #8db57c;
    --green-s: rgba(141, 181, 124, 0.15);
    --red: #e58a6c;
    --red-s: rgba(229, 138, 108, 0.16);
    --amber: #dcb062;
    --amber-s: rgba(220, 176, 98, 0.15);
    --blue: #8fb6d8;
    --blue-s: rgba(143, 182, 216, 0.16);
    --offline: #a09990;
    --offline-s: rgba(160, 153, 144, 0.15);
    --rx: #8fb6d8;
    --tx: #e08b6e;
    --disc: #24221f;
    --disc-ink: #e6ded4;
    --marker: #e8906f;
    --btn-bg: #efe8e1;
    --btn-fg: #1a1917;
    --shadow: 0 1px 2px rgba(0, 0, 0, 0.22);
    color-scheme: dark;
  }
}
:root[data-theme="dark"] {
  --bg: #1a1917;
  --card: #232120;
  --s2: #2f2d2a;
  --line: rgba(255, 247, 240, 0.11);
  --line-strong: rgba(255, 247, 240, 0.20);
  --text: #f2ece5;
  --text2: #d4cdc4;
  --muted: #a8a198;
  --green: #8db57c;
  --green-s: rgba(141, 181, 124, 0.15);
  --red: #e58a6c;
  --red-s: rgba(229, 138, 108, 0.16);
  --amber: #dcb062;
  --amber-s: rgba(220, 176, 98, 0.15);
  --blue: #8fb6d8;
  --blue-s: rgba(143, 182, 216, 0.16);
  --offline: #a09990;
  --offline-s: rgba(160, 153, 144, 0.15);
  --rx: #8fb6d8;
  --tx: #e08b6e;
  --disc: #24221f;
  --disc-ink: #e6ded4;
  --marker: #e8906f;
  --btn-bg: #efe8e1;
  --btn-fg: #1a1917;
  --shadow: 0 1px 2px rgba(0, 0, 0, 0.22);
  color-scheme: dark;
}
:root[data-palette="wraith"] {
  --bg: #eef1f0;
  --card: #fafbfb;
  --s2: #e2e7e5;
  --line: rgba(21, 25, 24, 0.11);
  --line-strong: rgba(21, 25, 24, 0.20);
  --text: #151918;
  --text2: #38403d;
  --muted: #525c58;
  --green: #2a6346;
  --green-s: rgba(47, 106, 76, 0.12);
  --red: #a53333;
  --red-s: rgba(165, 51, 51, 0.12);
  --amber: #7c530a;
  --amber-s: rgba(124, 83, 10, 0.12);
  --blue: #2b568a;
  --blue-s: rgba(43, 86, 138, 0.12);
  --offline: #525c58;
  --offline-s: rgba(82, 92, 88, 0.12);
  --rx: #2f5a92;
  --tx: #7a4a7a;
  --disc: #e2e7e5;
  --disc-ink: #1d2321;
  --marker: #2f5a92;
  --btn-bg: #151918;
  --btn-fg: #fafbfb;
}
@media (prefers-color-scheme: dark) {
  :root[data-palette="wraith"]:not([data-theme="light"]) {
    --bg: #060808;
    --card: #111413;
    --s2: #1b201e;
    --line: rgba(230, 236, 233, 0.11);
    --line-strong: rgba(230, 236, 233, 0.20);
    --text: #e6e9e8;
    --text2: #c4ccc9;
    --muted: #96a09c;
    --green: #7fc6a0;
    --green-s: rgba(127, 198, 160, 0.14);
    --red: #e58888;
    --red-s: rgba(229, 136, 136, 0.15);
    --amber: #d8b26a;
    --amber-s: rgba(216, 178, 106, 0.14);
    --blue: #9cb8e6;
    --blue-s: rgba(156, 184, 230, 0.15);
    --offline: #909a96;
    --offline-s: rgba(144, 154, 150, 0.14);
    --rx: #9cb8e6;
    --tx: #caa0d6;
    --disc: #101312;
    --disc-ink: #d8dfdc;
    --marker: #b8d0ff;
    --btn-bg: #e6e9e8;
    --btn-fg: #111413;
    --shadow: none;
  }
}
:root[data-palette="wraith"][data-theme="dark"] {
  --bg: #060808;
  --card: #111413;
  --s2: #1b201e;
  --line: rgba(230, 236, 233, 0.11);
  --line-strong: rgba(230, 236, 233, 0.20);
  --text: #e6e9e8;
  --text2: #c4ccc9;
  --muted: #96a09c;
  --green: #7fc6a0;
  --green-s: rgba(127, 198, 160, 0.14);
  --red: #e58888;
  --red-s: rgba(229, 136, 136, 0.15);
  --amber: #d8b26a;
  --amber-s: rgba(216, 178, 106, 0.14);
  --blue: #9cb8e6;
  --blue-s: rgba(156, 184, 230, 0.15);
  --offline: #909a96;
  --offline-s: rgba(144, 154, 150, 0.14);
  --rx: #9cb8e6;
  --tx: #caa0d6;
  --disc: #101312;
  --disc-ink: #d8dfdc;
  --marker: #b8d0ff;
  --btn-bg: #e6e9e8;
  --btn-fg: #111413;
  --shadow: none;
}
* { box-sizing: border-box; }
html {
  color-scheme: light dark;
  scrollbar-color: var(--line-strong) transparent;
}
[hidden] { display: none !important; }
::selection { background: var(--blue-s); color: var(--text); }
body {
  margin: 0;
  padding: 24px;
  font-family: var(--sans);
  font-size: 14px;
  line-height: 1.5;
  -webkit-font-smoothing: antialiased;
  background: var(--bg);
  color: var(--text);
  transition: background-color .22s ease, color .22s ease;
}
.page { width: min(760px, 100%); margin: 0 auto; }
.head { display: flex; align-items: baseline; justify-content: space-between; gap: 6px 16px; flex-wrap: wrap; padding: 14px 0 18px; }
.head h1 { margin: 0; font-size: 22px; font-weight: 600; letter-spacing: -0.025em; }
.updated { margin: 0; font-size: 13px; color: var(--muted); }
.card {
  margin-bottom: 16px;
  padding: 22px;
  border: 1px solid var(--line);
  border-radius: 16px;
  background: var(--card);
  box-shadow: var(--shadow);
}
.numbers { font-family: var(--mono); font-variant-numeric: tabular-nums; }
.meta { display: block; margin-top: 3px; color: var(--muted); font-size: 12px; }
.empty { margin: 0; padding: 18px; border: 1px dashed var(--line-strong); border-radius: 12px; text-align: center; color: var(--muted); font-size: 13px; }
.field { display: grid; gap: 4px; flex: 1 1 140px; color: var(--muted); font-size: 12px; }
.field input, .field select {
  width: 100%;
  min-height: 40px;
  border: 1px solid var(--line-strong);
  border-radius: 10px;
  padding: 0 12px;
  background: var(--s2);
  color: var(--text);
  font: inherit;
  font-size: 14px;
}
button {
  min-height: 40px;
  border: 0;
  border-radius: 10px;
  padding: 0 18px;
  background: var(--btn-bg);
  color: var(--btn-fg);
  font: inherit;
  font-weight: 600;
  cursor: pointer;
  transition: opacity .15s ease, background-color .15s ease, border-color .15s ease;
}
button:hover:not(:disabled) { opacity: .9; }
button:disabled { cursor: default; opacity: .5; }
:focus-visible { outline: 2px solid var(--blue); outline-offset: 2px; }
.message { color: var(--muted); font-size: 13px; }
.foot { text-align: center; color: var(--muted); font-size: 12px; padding: 14px 0 24px; }
@media (max-width: 520px) {
  body { padding: 16px; }
  .card { padding: 16px; }
}
""";

    internal static string BuildPage(Models.AppStatus full, List<Models.RemoteSession> sessions,
        AppSettings cfg, string nonce)
    {
        var s = PublicStatusView.From(full, cfg);
        var history = s.ShowRemoteHistory ? sessions.Select(session => PublicSessionView.From(session, s.ShowOperatorNames)).ToList() : [];
        var rc = s.Remote;
        var c = s.Compute;
        var (statusClass, statusBadge, statusLabel, tip) = DescribeStatus(s);
        var hasRemote = rc.IsRemote && rc.Status == "occupied";
        var canReadCompute = c.Status is "idle" or "busy";
        var processes = canReadCompute ? c.Processes : [];
        var hasProcesses = processes.Count > 0;
        var owners = processes
            .Where(p => p.OwnerStatus == "confirmed" && !string.IsNullOrWhiteSpace(p.OwnerName))
            .Select(p => p.OwnerName!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var maxElapsed = processes.Where(p => p.ElapsedSeconds.HasValue).Select(p => p.ElapsedSeconds!.Value).DefaultIfEmpty(-1).Max();
        var ownerSummary = owners.Count > 0
            ? (maxElapsed >= 24 * 3600
                ? $"归属 {string.Join("、", owners)}（最长已运行 {FormatHumanDuration(maxElapsed)}）"
                : $"归属 {string.Join("、", owners)}")
            : "";
        var gateRemoteTone = hasRemote ? "gate-hot" : rc.Status == "idle" ? "gate-ok" : "gate-muted";
        var gateComputeTone = canReadCompute
            ? (c.ProcessCount > 0 || c.IsBusy ? "gate-warn" : "gate-ok")
            : "gate-muted";
        var gpuCount = c.Gpus?.Count ?? 0;

        return $$$"""
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>共享服务器状态 · Sentinel</title>
<style nonce="{{{nonce}}}">
{{{SharedPageStyles}}}
body.status-page {
  --ease-out: cubic-bezier(0.22, 1, 0.36, 1);
  --top-light: inset 0 1px 0 rgba(255, 255, 255, .65);
  --surface-shadow: var(--top-light), 0 1px 2px rgba(0, 0, 0, .04), 0 4px 12px -8px rgba(0, 0, 0, .10);
  padding: 0;
}
@media (prefers-color-scheme: dark) {
  :root:not([data-theme="light"]) .status-page {
    --top-light: inset 0 1px 0 rgba(255, 255, 255, .06);
    --surface-shadow: var(--top-light), 0 1px 2px rgba(0, 0, 0, .22);
  }
}
:root[data-theme="dark"] .status-page {
  --top-light: inset 0 1px 0 rgba(255, 255, 255, .06);
  --surface-shadow: var(--top-light), 0 1px 2px rgba(0, 0, 0, .22);
}
.shell {
  width: min(1152px, 100%);
  margin: 0 auto;
  padding-inline: 24px;
}

/* =========================================================
   BAND 1 · SEAMLESS FLOATING TOPBAR (Glyphscape cadence)
   ========================================================= */
.topbar-wrap {
  position: sticky;
  top: 0;
  z-index: 20;
  background: color-mix(in srgb, var(--bg) 82%, transparent);
  backdrop-filter: blur(18px) saturate(180%);
  border-bottom: 1px solid var(--line);
}
.topbar {
  height: 64px;
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 16px;
}
.brand {
  display: inline-flex;
  align-items: center;
  gap: 10px;
  color: var(--text);
  text-decoration: none;
}
.brand h1 {
  margin: 0;
  font-size: 15px;
  font-weight: 500;
  letter-spacing: -0.02em;
  color: var(--text);
}
.top-tools {
  display: inline-flex;
  align-items: center;
  gap: 4px;
}
.admin-link {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  min-height: 32px;
  padding: 0 10px;
  border-radius: 8px;
  color: var(--text2);
  text-decoration: none;
  font-size: 13px;
  font-weight: 450;
  transition: color .18s var(--ease-out), background-color .18s var(--ease-out);
}
.admin-link:hover { color: var(--text); background: var(--s2); }
.admin-link svg { width: 15px; height: 15px; flex-shrink: 0; }
.tool-sep {
  width: 1px;
  height: 14px;
  background: var(--line-strong);
  margin-inline: 6px;
}
.icon-btn {
  appearance: none;
  min-height: 32px;
  width: 32px;
  height: 32px;
  padding: 0;
  border: 1px solid transparent;
  border-radius: 8px;
  background: transparent;
  color: var(--text2);
  display: inline-flex;
  align-items: center;
  justify-content: center;
  cursor: pointer;
  transition: color .18s var(--ease-out), background-color .18s var(--ease-out),
    border-color .18s var(--ease-out), transform .22s var(--ease-out);
}
.icon-btn:hover {
  color: var(--text);
  background: var(--s2);
  opacity: 1;
}
.icon-btn[aria-pressed="true"] {
  color: var(--text);
  background: var(--card);
  border-color: var(--line);
  box-shadow: var(--shadow);
}
.icon-btn svg { width: 15px; height: 15px; display: block; }
.icon-btn:active, .view-btn:active, .retry-btn:active {
  transform: scale(0.96);
  transition-duration: .09s;
}
@keyframes spinOnce { to { transform: rotate(360deg); } }
.icon-btn.spinning svg { animation: spinOnce .65s linear infinite; }

/* Status and the two independent occupancy signals */
.status { --st:var(--green); padding-block:28px 0; }
.status.state-occupied { --st:var(--red); }
.status.state-busy { --st:var(--amber); }
.status.state-local { --st:var(--blue); }
.status.state-unknown { --st:var(--offline); }
.overview { border:1px solid var(--line); border-radius:18px; overflow:hidden; background:var(--card); }
.hero-band {
  position:relative; display:flex; align-items:center; min-height:218px; padding:30px 36px;
  background:linear-gradient(104deg,color-mix(in srgb,var(--st) 10%,var(--card)),color-mix(in srgb,var(--st) 2%,var(--card)) 65%,color-mix(in srgb,var(--st) 6%,var(--card)));
}
.scene-canvas { position:absolute; inset:0; width:100%; height:100%; mask-image:linear-gradient(90deg,transparent 42%,black 70%); pointer-events:none; }
.core-wrap { position:absolute; right:7%; top:50%; transform:translateY(-50%); width:clamp(148px,19vw,206px); pointer-events:none; }
.core-wrap canvas { display:block; width:100%; aspect-ratio:1; }
.decision { width:68%; position:relative; overflow-wrap:anywhere; }
.status-bar,.status-pill,.sample-badge,.fact-label,.telemetry-foot,.telemetry-links,.coordination,.compute-summary dt { display:flex; align-items:center; gap:8px; }
.status-bar { flex-wrap:wrap; gap:8px 16px; margin-bottom:16px; }
.status-pill { color:var(--st); font-size:14px; font-weight:600; }
.state-icon,.state-icon svg { display:block; width:16px; height:16px; }
.status-bar .updated { margin:0; font:400 12px/18px var(--sans); color:var(--muted); }
.label { margin:0; font-size:clamp(28px,3.3vw,40px); line-height:1.24; letter-spacing:-.035em; font-weight:650; }
.tip { margin:10px 0 0; font-size:15px; line-height:1.65; color:var(--text2); }
.coordination { width:fit-content; margin-top:20px; padding:9px 15px; color:white; background:#096aca; border-radius:9px; text-decoration:none; font-size:14px; font-weight:550; }
.coordination:hover { background:#075ab0; }
.coordination:after { content:"↗"; font:16px/1 var(--sans); }
.facts { display:grid; grid-template-columns:1fr 1fr; padding:22px 0; border-top:1px solid var(--line); }
.fact { min-width:0; padding-inline:36px; overflow-wrap:anywhere; }
.fact+.fact { border-left:1px solid var(--line); }
.fact-label { font-size:13px; color:var(--muted); }
.fact strong { display:block; margin-top:6px; line-height:1.45; font:600 18px/1.45 var(--sans); }
.fact p { margin:5px 0 0; font:13px/1.5 var(--sans); color:var(--muted); }
.remote-timing time { white-space:nowrap; }
.telemetry-foot { justify-content:space-between; gap:8px 20px; flex-wrap:wrap; padding:14px 2px 22px; font-size:13px; color:var(--muted); }
.telemetry-links { flex-wrap:wrap; gap:14px; }
.telemetry-links a { color:var(--blue); text-decoration:none; }
.telemetry-links a:hover { text-decoration:underline; }
.resources { margin-top:16px; padding:18px 24px; display:grid; align-items:center; grid-template-columns:1fr 1fr; gap:28px; border:1px solid var(--line); border-radius:14px; }
.compute-summary { display:grid; grid-template-columns:1fr 1fr; gap:22px; margin:0; }
.compute-summary dt { font:500 13px/20px var(--sans); color:var(--text2); }
.compute-summary dd { margin:6px 0 10px; font:600 26px/1.2 var(--sans); }
.metric-unit { margin-left:3px; color:var(--muted); font-size:15px; }
.metric-ico { width:16px; height:16px; }
.metric-ico-cpu { color:var(--rx); }
.metric-ico-mem { color:var(--tx); }
.metric-bar { height:8px; background:var(--s2); mask-image:repeating-linear-gradient(90deg,#000 0 4px,transparent 4px 6px); }
.metric-bar-fill { height:100%; transition:width .25s var(--ease-out); }
.metric-bar-cpu { background:var(--rx); }
.metric-bar-mem { background:var(--tx); }
@media(prefers-reduced-motion:no-preference){
 html:has(.status-page) { scroll-behavior:smooth; }
 .hero-band { transition:background-color .2s ease; }
}
.trend-strip {
  margin: 0;
}
.trend-canvas {
  position: relative;
  height: 54px;
}
.trend-svg {
  width: 100%;
  height: 100%;
  display: block;
  overflow: visible;
}
.trend-gridline { stroke: var(--line); stroke-width: 1; vector-effect: non-scaling-stroke; }
.trend-line-cpu { fill: none; stroke: var(--rx); stroke-width: 1.7; stroke-linecap: round; stroke-linejoin: round; vector-effect: non-scaling-stroke; }
.trend-line-mem { fill: none; stroke: var(--tx); stroke-width: 1.35; stroke-dasharray: 4 3; stroke-linecap: round; stroke-linejoin: round; vector-effect: non-scaling-stroke; }
.trend-dot {
  position: absolute;
  right: 0;
  width: 7px;
  height: 7px;
  border-radius: 50%;
  transform: translate(50%, -50%);
  border: 1.5px solid var(--card);
  pointer-events: none;
  opacity: 0;
  transition: top .3s var(--ease-out), opacity .2s ease;
}
.trend-dot.visible { opacity: 1; }
.trend-dot-cpu { background: var(--rx); box-shadow: 0 0 0 3px var(--blue-s); }
.trend-dot-mem { background: var(--tx); }
.trend-meta {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  padding-top: 6px;
  border-top: 1px solid var(--line);
  font-size: 11.5px;
  color: var(--muted);
}
.trend-legend {
  display: inline-flex;
  align-items: center;
  gap: 14px;
}
.legend-item {
  display: inline-flex;
  align-items: center;
  gap: 5px;
}
.legend-swatch {
  width: 12px;
  height: 2px;
  border-radius: 2px;
  display: inline-block;
}
.legend-cpu { background: var(--rx); }
.legend-mem {
  height: 0;
  border-top: 1.5px dashed var(--tx);
  background: none;
  border-radius: 0;
}
.gate-dot {
  width: 7px;
  height: 7px;
  border-radius: 50%;
  flex-shrink: 0;
  background: var(--offline);
}
.gate-ok .gate-dot { background: var(--green); }
.gate-warn .gate-dot { background: var(--amber); }
.gate-hot .gate-dot { background: var(--red); }
/* Task details and recent sessions */
.workspace {
  padding-top: 6px;
  padding-bottom: 36px;
}
.section { margin-bottom: 34px; }
.section-bar {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  justify-content: space-between;
  gap: 10px 16px;
  margin-bottom: 16px;
}
.section-title-group {
  display: inline-flex;
  align-items: baseline;
  gap: 10px;
}
.section-bar h2 {
  margin: 0;
  font-size: 18px;
  font-weight: 600;
  letter-spacing: -0.015em;
  color: var(--text);
}
.sec-count {
  font-family: var(--mono);
  font-size: 13px;
  color: var(--muted);
}
.view-switch {
  display: inline-flex;
  align-items: center;
  gap: 2px;
  padding: 3px;
  border-radius: 999px;
  border: 1px solid var(--line);
  background: var(--s2);
}
.view-btn {
  appearance: none;
  min-height: 28px;
  width: 34px;
  height: 28px;
  padding: 0;
  border: 1px solid transparent;
  border-radius: 999px;
  background: transparent;
  color: var(--muted);
  display: inline-flex;
  align-items: center;
  justify-content: center;
  cursor: pointer;
  transition: background-color .2s var(--ease-out), color .2s var(--ease-out),
    border-color .2s var(--ease-out), transform .22s var(--ease-out);
}
.view-btn:hover { color: var(--text); opacity: 1; }
.view-btn[aria-pressed="true"] {
  background: var(--card);
  color: var(--text);
  border-color: var(--line);
  box-shadow: var(--surface-shadow);
}
.view-btn svg { width: 15px; height: 15px; display: block; }

/* GPU Strip (when published) */
.gpu-list {
  list-style: none;
  margin: 0 0 16px;
  padding: 0;
  display: grid;
  grid-template-columns: repeat(auto-fill, minmax(min(100%,280px), 1fr));
  gap: 12px;
}
.gpu-list li {
  display: grid;
  grid-template-columns: minmax(0, 1fr) auto;
  gap: 7px 10px;
  align-items: baseline;
  padding: 13px 16px;
  border: 1px solid var(--line);
  border-radius: 14px;
  background: var(--card);
  box-shadow: var(--shadow);
  font-size: 12.5px;
}
.gpu-list li > .metric-bar { grid-column: 1 / -1; margin-top: 0; }
.gpu-list li span:first-child {
  font-weight: 500;
  color: var(--text);
  min-width: 0;
  overflow-wrap: anywhere;
}
.gpu-list li span:nth-child(2) {
  flex: 0 0 auto;
  color: var(--muted);
  font-family: var(--mono);
  font-variant-numeric: tabular-nums;
  font-size: 12px;
}

/* =========================================================
   PROCESSES · CARD VIEW (Glyphscape node cards) & LIST VIEW
   ========================================================= */
.processes {
  width: 100%;
  border-collapse: collapse;
  font-size: 13px;
}
.process-editor {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  min-width: 0;
  max-width: 100%;
}
.process-editor img {
  width: 15px;
  height: 15px;
  flex: 0 0 auto;
  object-fit: contain;
  border-radius: 3px;
}
.process-editor span {
  min-width: 0;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}
.process-script {
  min-width: 0;
  font-family: var(--sans);
  font-weight: 550;
  color: var(--text);
  overflow-wrap: break-word;
}
.process-entry { min-width: 0; }
.process-entry summary {
  list-style: none;
  display: inline-flex;
  align-items: baseline;
  gap: 5px;
  max-width: 100%;
  cursor: pointer;
}
.process-entry summary::-webkit-details-marker { display: none; }
.process-entry-note {
  display: block;
  margin-top: 3px;
  color: var(--muted);
  font-size: 11.5px;
  font-family: var(--sans);
}
.process-missing,
.processes .process-start { color: var(--muted); }

@media (prefers-color-scheme: dark) {
  :root:not([data-theme="light"]) .process-editor img[src$="/codex.svg"] { filter: invert(1); }
}
:root[data-theme="dark"] .process-editor img[src$="/codex.svg"] { filter: invert(1); }

/* Process cards */
.processes-wrap[data-view="cards"] .processes thead {
  position: absolute;
  width: 1px;
  height: 1px;
  overflow: hidden;
  clip-path: inset(50%);
}
.processes-wrap[data-view="cards"] .processes,
.processes-wrap[data-view="cards"] .processes tbody {
  display: block;
}
.processes-wrap[data-view="cards"] .processes tbody {
  display: grid;
  grid-template-columns: repeat(auto-fill, minmax(350px, 1fr));
  gap: 16px;
}
.processes-wrap[data-view="cards"] .processes tbody tr {
  display: grid;
  grid-template-columns: minmax(0, 1fr) minmax(0, 1fr) auto;
  grid-template-areas:
    "file file elapsed"
    "editor editor editor"
    "owner env env"
    "start start start";
  row-gap: 0;
  column-gap: 0;
  padding: 16px 18px;
  border: 1px solid var(--line);
  border-radius: 18px;
  background: var(--card);
  box-shadow: var(--surface-shadow);
  transition: border-color .2s var(--ease-out), transform .22s var(--ease-out);
}
@media (hover: hover) {
  .processes-wrap[data-view="cards"] .processes tbody tr:hover {
    border-color: var(--line-strong);
    transform: translateY(-1px);
  }
}
.processes-wrap[data-view="cards"] .processes td {
  padding: 0;
  border: 0;
  text-align: left;
  vertical-align: top;
}
/* Script title top-left */
.processes-wrap[data-view="cards"] .processes td:nth-child(2) {
  grid-area: file;
  font-size: 14.5px;
  line-height: 1.35;
  padding-right: 12px;
  overflow-wrap: break-word;
}
/* Elapsed pill */
.processes-wrap[data-view="cards"] .processes td:nth-child(6) {
  grid-area: elapsed;
  justify-self: end;
  align-self: start;
  display: inline-flex;
  align-items: center;
  gap: 6px;
  padding: 2px 9px;
  border-radius: 999px;
  border: 1px solid var(--line);
  background: var(--bg);
  color: var(--text);
  font-family: var(--mono);
  font-size: 12px;
  white-space: nowrap;
}
.processes-wrap[data-view="cards"] .processes td:nth-child(6)::before {
  content: "";
  width: 6px;
  height: 6px;
  border-radius: 50%;
  background: var(--amber);
  flex-shrink: 0;
}
/* Editor subtitle */
.processes-wrap[data-view="cards"] .processes td:nth-child(1) {
  grid-area: editor;
  margin-top: 6px;
  padding-bottom: 12px;
  color: var(--muted);
  font-family: var(--sans);
  font-size: 12.5px;
}
/* Grouped owner and environment fields */
.processes-wrap[data-view="cards"] .processes td:nth-child(4),
.processes-wrap[data-view="cards"] .processes td:nth-child(3) {
  min-width: 0;
  padding: 8px 11px;
  background: var(--bg);
  overflow-wrap: anywhere;
  font-size: 13px;
  color: var(--text);
  display: flex;
  flex-direction: column;
  gap: 3px;
}
.processes-wrap[data-view="cards"] .processes td:nth-child(4) {
  grid-area: owner;
  border-radius: 10px 0 0 10px;
  font-family: var(--sans);
  font-weight: 500;
}
.processes-wrap[data-view="cards"] .processes td:nth-child(3) {
  grid-area: env;
  border-radius: 0 10px 10px 0;
  border-left: 1px solid var(--line);
  font-family: var(--mono);
}
.processes-wrap[data-view="cards"] .processes td:nth-child(4)::before,
.processes-wrap[data-view="cards"] .processes td:nth-child(3)::before,
.processes-wrap[data-view="cards"] .processes td:nth-child(5)::before {
  font-family: var(--sans);
  font-size: 11px;
  font-weight: 400;
  color: var(--muted);
}
.processes-wrap[data-view="cards"] .processes td:nth-child(4)::before { content: "归属使用人"; }
.processes-wrap[data-view="cards"] .processes td:nth-child(3)::before { content: "Conda 环境"; }
/* Start time footer row */
.processes-wrap[data-view="cards"] .processes td:nth-child(5) {
  grid-area: start;
  padding-top: 11px;
  display: flex;
  align-items: baseline;
  justify-content: space-between;
  gap: 8px;
  font-family: var(--mono);
  font-size: 12px;
  color: var(--muted);
}
.processes-wrap[data-view="cards"] .processes td:nth-child(5)::before { content: "启动时间"; }
.processes-wrap[data-view="cards"] .processes td.process-missing { color: var(--muted); font-weight: 400; }

/* --- LIST VIEW (Dense aligned hairline table inside one crisp card) --- */
.processes-wrap[data-view="list"] {
  border: 1px solid var(--line);
  border-radius: 16px;
  background: var(--card);
  box-shadow: var(--shadow);
  padding: 6px 20px 10px;
  overflow-x: auto;
}
.processes-wrap[data-view="list"] .processes {
  table-layout: fixed;
  min-width: 640px;
}
.processes-wrap[data-view="list"] .processes th,
.processes-wrap[data-view="list"] .processes td {
  padding: 11px 10px;
  border-bottom: 1px solid var(--line);
  text-align: left;
  vertical-align: middle;
  overflow-wrap: break-word;
}
.processes-wrap[data-view="list"] .processes th {
  font-family: var(--sans);
  font-size: 12px;
  font-weight: 500;
  color: var(--muted);
  padding-block: 10px;
}
.processes-wrap[data-view="list"] .processes tbody tr:last-child td { border-bottom: 0; }
.processes-wrap[data-view="list"] .processes th:first-child,
.processes-wrap[data-view="list"] .processes td:first-child { padding-left: 0; width: 17%; }
.processes-wrap[data-view="list"] .processes th:nth-child(2) { width: 32%; }
.processes-wrap[data-view="list"] .processes th:nth-child(3) { width: 13%; }
.processes-wrap[data-view="list"] .processes th:nth-child(4) { width: 12%; }
.processes-wrap[data-view="list"] .processes th:nth-child(5) { width: 13%; }
.processes-wrap[data-view="list"] .processes th:last-child,
.processes-wrap[data-view="list"] .processes td:last-child { padding-right: 0; width: 13%; text-align: right; white-space: nowrap; }
.processes-wrap[data-view="list"] .processes tbody tr:hover td { background: var(--bg); }

/* =========================================================
   RECENT REMOTE SESSIONS (Quiet Collapsible Ledger)
   ========================================================= */
.sessions > summary {
  list-style: none;
  cursor: pointer;
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  justify-content: space-between;
  gap: 8px 16px;
  min-height: 36px;
  padding: 4px 0;
  margin-bottom: 12px;
  user-select: none;
}
.sessions > summary::-webkit-details-marker { display: none; }
.summary-left {
  display: inline-flex;
  align-items: center;
  gap: 8px;
}
.summary-chev {
  width: 15px;
  height: 15px;
  color: var(--muted);
  transition: transform .22s var(--ease-out);
  flex-shrink: 0;
}
.sessions[open] > summary .summary-chev { transform: rotate(90deg); }
.summary-title {
  margin: 0;
  font-size: 15px;
  font-weight: 500;
  letter-spacing: -0.015em;
  color: var(--text);
}
.history-end {
  color: var(--muted);
  font-size: 12.5px;
  font-weight: 400;
}
.sessions-card {
  border: 1px solid var(--line);
  border-radius: 16px;
  background: color-mix(in srgb, var(--card) 58%, var(--bg));
  padding: 4px 12px 6px;
}
.history-error-bar {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  padding: 10px 0;
  border-bottom: 1px solid var(--line);
}
.retry-btn {
  min-height: 30px;
  padding: 0 12px;
  border-radius: 8px;
  border: 1px solid var(--line-strong);
  background: var(--bg);
  color: var(--text);
  font-size: 12px;
  font-weight: 500;
  transition: opacity .18s var(--ease-out), transform .22s var(--ease-out);
}
.history {
  width: 100%;
  border-collapse: collapse;
  font-size: 13px;
}
.history th,
.history td {
  padding: 9px 10px;
  border-bottom: 1px solid var(--line);
  text-align: left;
  vertical-align: middle;
}
.history th {
  font-family: var(--sans);
  font-size: 12px;
  font-weight: 500;
  color: var(--muted);
}
.history tbody tr:last-child td { border-bottom: 0; }
.history.has-operator td:first-child {
  font-family: var(--sans);
  overflow-wrap: anywhere;
}
.history th:last-child,
.history td:last-child { text-align: right; white-space: nowrap; }
.history tbody tr { transition: background-color .18s var(--ease-out); }
.history tbody tr:hover { background: var(--card); }
.history td.history-missing { color: var(--muted); }
.history time { display: inline-flex; flex-wrap: wrap; column-gap: 6px; }
.history-date, .history-clock { white-space: nowrap; }
.history-date { color: var(--muted); }
.history-clock { color: var(--text2); }

/* Footer (outside main as valid contentinfo landmark) */
.site-foot {
  border-top: 1px solid var(--line);
  padding: 20px 0 36px;
  color: var(--muted);
  font-size: 12px;
}
.foot-inner {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  justify-content: space-between;
  gap: 8px 16px;
}
.site-foot a {
  color: var(--muted);
  text-decoration: underline;
  text-underline-offset: 3px;
  display: inline-flex;
  align-items: center;
  min-height: 32px;
  padding: 0 2px;
}
.site-foot a:hover { color: var(--text); }

/* =========================================================
   RESPONSIVE BREAKPOINTS
   ========================================================= */
@media (max-width: 850px) {
  .resources { grid-template-columns:1fr; gap:16px; }
  .hero-band { padding:26px; }
  .fact { padding-inline:24px; }
  .core-wrap { right:5%; }
}
@media (max-width: 639px) {
  .shell { padding-inline:16px; }
  .topbar { height:58px; gap:6px; }
  .admin-link span,.brand-sub,.tool-sep,#sceneBtn { display:none; }
  .admin-link,.icon-btn { min-height:36px; min-width:36px; width:36px; height:36px; padding:0; justify-content:center; }
  .top-tools { gap:0; }
  .status { padding-top:16px; }
  .overview { border-radius:14px; }
  .hero-band { min-height:0; padding:22px 20px; }
  .core-wrap { display:none; }
  .decision { width:100%; }
  .status-bar { margin:0 0 18px; justify-content:space-between; gap:4px; }
  .status-pill { font-size:13px; gap:5px; }
  .status-bar .updated { font-size:11px; }
  .label { font-size:clamp(23px,6.7vw,28px); }
  .tip { font-size:14px; }
  .coordination { min-height:42px; justify-content:center; width:100%; }
  .facts { padding:0 20px; grid-template-columns:minmax(0,1fr); }
  .fact { padding:16px 0; display:grid; grid-template-columns:86px minmax(0,1fr); gap:4px 8px; }
  .fact+.fact { border:0; border-top:1px solid var(--line); }
  .fact strong { margin:0; font-size:15px; text-align:right; }
  .fact-label { align-self:start; line-height:22px; }
  .fact p { grid-column:1/-1; margin:0; text-align:right; font-size:12px; }
  .telemetry-foot { font-size:12px; padding-bottom:18px; }
  .telemetry-links { gap:12px; }
  .resources { padding:16px 18px; }
  .compute-summary dd { font-size:23px; }
  .history-end { text-align:right; }
  .gpu-list li { grid-template-columns:1fr; }
  .telemetry-links a { padding-block:5px; }
  .processes-wrap[data-view="cards"] .processes tbody { grid-template-columns: 1fr; gap: 12px; }
  .view-switch { display: none; }
  .sessions > summary { min-height: 44px; }
  .sessions-card { padding: 4px 16px 6px; }
  /* Clean 2-line mobile rows for Recent Remote History (zero "使用人未 / 识别" mid-word break!) */
  .history thead {
    position: absolute;
    width: 1px;
    height: 1px;
    overflow: hidden;
    clip-path: inset(50%);
  }
  .history, .history tbody { display: block; }
  .history tbody tr {
    display: grid;
    grid-template-columns: minmax(0, 1fr) auto;
    grid-template-areas:
      "op dur"
      "start end";
    gap: 4px 10px;
    padding: 12px 0;
    border-bottom: 1px solid var(--line);
  }
  .history tbody tr:last-child { border-bottom: 0; }
  .history td { padding: 0; border: 0; }
  .history.has-operator td:nth-child(1) {
    grid-area: op;
    min-width: 0;
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
    font-size: 13.5px;
    font-weight: 500;
  }
  .history.has-operator td:nth-child(2) { grid-area: start; font-size: 12px; }
  .history.has-operator td:nth-child(3) { grid-area: end; justify-self: end; font-size: 12px; white-space: nowrap; }
  .history.has-operator td:nth-child(3)::before { content: "→ "; color: var(--muted); }
  .history.has-operator td:nth-child(4) { grid-area: dur; justify-self: end; font-size: 12.5px; font-weight: 500; color: var(--text); }
  .history:not(.has-operator) tbody tr {
    grid-template-areas:
      "start dur"
      "end dur";
  }
  .history:not(.has-operator) td:nth-child(1) { grid-area: start; font-size: 12.5px; }
  .history:not(.has-operator) td:nth-child(2) { grid-area: end; font-size: 12px; color: var(--muted); }
  .history:not(.has-operator) td:nth-child(3) { grid-area: dur; align-self: center; justify-self: end; font-size: 13px; font-weight: 500; }
  .history-date-repeat { display: none; }
  .site-foot a { min-height: 44px; }
}
@media (prefers-reduced-motion: reduce) {
  body.status-page, .icon-btn, .view-btn, .retry-btn, .summary-chev, .metric-bar-fill,
  .processes-wrap[data-view="cards"] .processes tbody tr { transition: none; }
  .icon-btn.spinning svg { animation: none; }
  .icon-btn:active, .view-btn:active, .retry-btn:active,
  .processes-wrap[data-view="cards"] .processes tbody tr:hover { transform: none; }
}
@media (prefers-reduced-transparency: reduce) {
  .topbar-wrap { background: var(--bg); backdrop-filter: none; }
}

/* Public view uses the same surfaces and status colors as the desktop. */
:root:not([data-palette]) {
  --bg:#fff; --card:#fff; --s2:#f2f5f9; --line:#e1e7ef; --line-strong:#ccd6e2;
  --text:#172337; --text2:#43536a; --muted:#586a83; --blue:#0969c6;
  --green:#07825e; --red:#cf362d; --amber:#a35c08; --offline:#626f81;
  --rx:#2386eb; --tx:#159284;
}
body.status-page {
  font-family:"Segoe UI Variable Text","Segoe UI","Microsoft YaHei UI",sans-serif;
  background:var(--bg);color:var(--text);font-variant-numeric:tabular-nums;
}
:root:not([data-palette])[data-theme=dark] {
  --bg:#1b212b; --card:#1b212b; --s2:#272f3b; --line:#384453; --line-strong:#4b5767;
  --text:#f0f3f8; --text2:#c7d1dc; --muted:#aebccc; --blue:#88bfff;
  --green:#69d7a7; --red:#ff9891; --amber:#ffca77; --offline:#bac5d3;
}
@media (prefers-color-scheme:dark) {
 :root:not([data-palette]):not([data-theme]) {
  --bg:#1b212b; --card:#1b212b; --s2:#272f3b; --line:#384453; --line-strong:#4b5767;
  --text:#f0f3f8; --text2:#c7d1dc; --muted:#aebccc; --blue:#88bfff;
  --green:#69d7a7; --red:#ff9891; --amber:#ffca77; --offline:#bac5d3;
}
}
.topbar-wrap{background:var(--bg)}
.brand{gap:8px}
.brand h1{font:630 20px/1.25 "Segoe UI Variable Display","Segoe UI",sans-serif;letter-spacing:-.6px}
.brand-sub { border-left:1px solid var(--line-strong); padding-left:14px; margin-left:6px; color:var(--muted); font-size:14px; }
.status-page .section-bar h2 { font-size:17px; font-weight:600; }
.status-page .section { margin-bottom:24px; }
.section, .gpu-list { scroll-margin-top:80px; }
.status-page .view-switch { border-radius:9px; }
.status-page .view-btn { border-radius:6px; }
.status-page .processes-wrap,.status-page .sessions-card { box-shadow:none; border-radius:12px; }
.status-page .processes-wrap[data-view="cards"] .processes tbody tr { border-radius:12px; box-shadow:none; }
.status-page .processes-wrap[data-view="list"] .processes tbody tr:hover td { background:var(--s2); }
.status-page .processes,.status-page .history { font-family:var(--sans); }
.status-page .workspace:not(:has(> :not([hidden]))) { display:none; }
@media(max-width:639px){
 .status-page .brand img { width:28px; height:28px; }
 .status-page .brand h1 { font-size:17px; }
}
</style>
</head>
<body class="status-page">
<header class="topbar-wrap">
 <div class="topbar shell">
  <div class="brand">
    <img src="/favicon.ico" width="34" height="34" alt="">
    <h1>Sentinel</h1><span class="brand-sub">共享服务器</span>
  </div>
  <div class="top-tools">
    <span id="adminEntry"{{{HiddenWhen(rc.Status == "awaiting_desktop")}}}>
      <a class="admin-link" href="/admin/devices" aria-label="管理员登录与设备绑定">
        <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
          <path d="M6.5 3.5H4a1.5 1.5 0 0 0-1.5 1.5v6A1.5 1.5 0 0 0 4 12.5h2.5"/>
          <path d="M9.5 10.5 12 8 9.5 5.5M12 8H6"/>
        </svg>
        <span>管理登录</span>
      </a>
    </span>
    <span class="tool-sep" aria-hidden="true"></span>
    <button type="button" class="icon-btn" id="refreshBtn" title="立即刷新" aria-label="立即刷新状态">
      <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
        <path d="M13.5 8a5.5 5.5 0 1 1-1.4-3.7"/>
        <path d="M13.5 3v3h-3"/>
      </svg>
    </button>
    <button type="button" class="icon-btn" id="sceneBtn" title="切换环境点阵动效" aria-label="切换环境点阵动效" aria-pressed="true">
      <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
        <path d="M1.75 8s2.25-4 6.25-4 6.25 4 6.25 4-2.25 4-6.25 4-6.25-4-6.25-4Z"/>
        <circle cx="8" cy="8" r="1.75"/>
      </svg>
    </button>
    <button type="button" class="icon-btn" id="modeBtn" title="切换浅色 / 深色模式" aria-label="切换浅色或深色模式">
      <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
        <circle cx="8" cy="8" r="5.5"/>
        <path d="M8 2.5v11a5.5 5.5 0 0 0 0-11Z" fill="currentColor" stroke="none"/>
      </svg>
    </button>
    <button type="button" class="icon-btn" id="paletteBtn" title="切换纸墨 / 幽影配色" aria-label="切换纸墨或幽影配色" aria-pressed="false">
      <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
        <path d="M3 4.5h10M3 8h10M3 11.5h10"/>
        <circle cx="5.5" cy="4.5" r="1.2" fill="currentColor"/>
        <circle cx="10.5" cy="8" r="1.2" fill="currentColor"/>
        <circle cx="6.5" cy="11.5" r="1.2" fill="currentColor"/>
      </svg>
    </button>
  </div>
 </div>
</header>

<section class="status {{{statusClass}}} shell" id="statusCard" aria-labelledby="label">
  <div class="overview">
    <div class="hero-band">
      <canvas class="scene-canvas" id="ambientCanvas" aria-hidden="true"></canvas>
      <div class="decision">
        <div class="status-bar">
          <span class="status-pill">
            <span class="state-icon" id="stateIcon" aria-hidden="true">{{{BuildStateIconSvg(statusClass)}}}</span>
            <span id="statusBadge">{{{EscapeHtml(statusBadge)}}}</span>
          </span>
          <div class="status-meta-inline">
            <p class="updated numbers" id="updatedAt">{{{EscapeHtml(UpdateLabel(s.Timestamp))}}}</p>
          </div>
        </div>

        <div class="status-heading" role="status" aria-atomic="true">
          <h2 class="label"><span id="label">{{{EscapeHtml(statusLabel)}}}</span></h2>
          <p class="tip" id="tip">{{{EscapeHtml(tip)}}}</p>
          <a id="coordinationLink" class="coordination" target="_blank" rel="noopener noreferrer" href="{{{EscapeHtml(s.CoordinationUrl ?? "")}}}"{{{HiddenWhen(s.CoordinationUrl == null || s.Connection == "ready" || rc.Status == "awaiting_desktop")}}}>前往团队协调</a>
        </div>
      </div>
      <div class="core-wrap" aria-hidden="true">
        <canvas id="telemetryCore" width="384" height="384"></canvas>
      </div>
    </div>
    <div class="facts" id="idleDetails">
      <div class="fact {{{gateRemoteTone}}}" id="remoteFact">
        <span class="fact-label"><span class="gate-dot" aria-hidden="true"></span>远程控制</span>
        <strong id="remoteState">{{{EscapeHtml(RemoteSummary(rc))}}}</strong>
        <p id="remoteDetails" class="remote-timing numbers"{{{HiddenWhen(!hasRemote || !s.ShowRemoteHistory)}}}>
          开始 <time id="remoteStart">{{{EscapeHtml(ShortTime(rc.StartTime) ?? "未获取")}}}</time> · 已连接 <time id="remoteElapsed">{{{TimeFormat.FormatDuration(rc.ElapsedSeconds)}}}</time>
        </p>
        <p id="remoteSub" class="fact-sub numbers"{{{HiddenWhen(hasRemote || !s.ShowRemoteHistory)}}}>{{{EscapeHtml(LastEndLabel(history))}}}</p>
      </div>
      <div class="fact {{{gateComputeTone}}}" id="computeFact">
        <span class="fact-label"><span class="gate-dot" aria-hidden="true"></span>计算任务</span>
        <strong class="numbers" id="computeState">{{{ComputeSummary(c)}}}</strong>
        <p id="computeSub"{{{HiddenWhen(owners.Count == 0)}}}>{{{EscapeHtml(ownerSummary)}}}</p>
      </div>
    </div>

  </div>
  <section class="resources" id="telemetryBody" aria-label="整机资源"{{{HiddenWhen(!canReadCompute || !c.ShowSystemUsage)}}}>
    <dl class="compute-summary numbers{{{(c.ShowSystemUsage ? " show-system-usage" : "")}}}" id="computeMetrics"{{{HiddenWhen(!canReadCompute)}}}>
      <div id="cpuMetric"{{{HiddenWhen(!c.ShowSystemUsage)}}}>
        <dt>
          <svg class="metric-ico metric-ico-cpu" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><rect x="4" y="4" width="8" height="8" rx="1.5"/><path d="M6.5 1.5v2.5M9.5 1.5v2.5M6.5 12v2.5M9.5 12v2.5M1.5 6.5H4M1.5 9.5H4M12 6.5h2.5M12 9.5h2.5"/></svg>
          整机 CPU
        </dt>
        <dd><strong id="computeCpu">{{{c.CpuUsagePercent.ToString("F0")}}}</strong><span class="metric-unit">%</span></dd>
        <div class="metric-bar" aria-hidden="true"><div class="metric-bar-fill metric-bar-cpu" id="cpuBar"></div></div>
      </div>
      <div id="memoryMetric"{{{HiddenWhen(!c.ShowSystemUsage)}}}>
        <dt>
          <svg class="metric-ico metric-ico-mem" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><rect x="2" y="4.5" width="12" height="7" rx="1.5"/><path d="M5 7.5v1M8 7.5v1M11 7.5v1"/></svg>
          整机内存
        </dt>
        <dd><strong id="computeMemory">{{{c.MemoryUsagePercent.ToString("F0")}}}</strong><span class="metric-unit">%</span></dd>
        <div class="metric-bar" aria-hidden="true"><div class="metric-bar-fill metric-bar-mem" id="memBar"></div></div>
      </div>
    </dl>
    <div class="trend-strip" id="trendStrip"{{{HiddenWhen(!canReadCompute || !c.ShowSystemUsage)}}}>
      <div class="trend-canvas" aria-hidden="true">
        <svg class="trend-svg" id="trendSvg" viewBox="0 0 600 44" preserveAspectRatio="none">
          <defs>
            <linearGradient id="cpuAreaGrad" x1="0" x2="0" y1="0" y2="1">
              <stop offset="0%" stop-color="var(--rx)" stop-opacity=".18"/>
              <stop offset="100%" stop-color="var(--rx)" stop-opacity="0"/>
            </linearGradient>
          </defs>
          <line class="trend-gridline" x1="0" y1="22" x2="600" y2="22"/>
          <polygon id="trendCpuArea" fill="url(#cpuAreaGrad)" points=""/>
          <polyline class="trend-line-mem" id="trendMemLine" points=""/>
          <polyline class="trend-line-cpu" id="trendCpuLine" points=""/>
        </svg>
        <span class="trend-dot trend-dot-mem" id="trendMemDot"></span>
        <span class="trend-dot trend-dot-cpu" id="trendCpuDot"></span>
      </div>
      <div class="trend-meta">
        <span id="trendRange">等待下一次采样</span>
        <span class="trend-legend">
          <span class="legend-item"><i class="legend-swatch legend-cpu"></i>CPU</span>
          <span class="legend-item"><i class="legend-swatch legend-mem"></i>内存</span>
        </span>
      </div>
    </div>

  </section>
  <div class="telemetry-foot">
    <span class="sample-badge gate-ok" id="sampleBadge" role="status"><span class="gate-dot" aria-hidden="true"></span><span id="sampleLabel">每 5 秒刷新</span></span>
    <nav class="telemetry-links" aria-label="资源与记录">
      <a href="#gpuList" id="gpuJump"{{{HiddenWhen(gpuCount == 0)}}}>{{{gpuCount}}} 张 GPU ↓</a>
      <a href="#computeSection" id="computeJump"{{{HiddenWhen(!hasProcesses)}}}>查看进程明细 ↓</a>
      <a href="#history" id="historyJump"{{{HiddenWhen(!s.ShowRemoteHistory)}}}>历史记录 ↓</a>
    </nav>
  </div>
</section>

<main class="shell workspace">
  <section class="section compute" id="computeSection" aria-labelledby="computeHeading"{{{HiddenWhen(!hasProcesses && gpuCount == 0)}}}>
    <div class="section-bar">
      <div class="section-title-group">
        <h2 id="computeHeading">{{{(hasProcesses ? "计算进程" : "显卡资源")}}}</h2>
        <strong class="sec-count"{{{HiddenWhen(!hasProcesses)}}} id="processCount">{{{c.ProcessCount}}}</strong>
      </div>
      <div class="view-switch" role="group" aria-label="计算任务视图切换"{{{HiddenWhen(!hasProcesses)}}}>
        <button type="button" class="view-btn" id="viewCardsBtn" title="卡片视图" aria-label="卡片视图" aria-pressed="false">
          <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linejoin="round" aria-hidden="true">
            <rect x="2" y="2" width="5" height="5" rx="1"/>
            <rect x="9" y="2" width="5" height="5" rx="1"/>
            <rect x="2" y="9" width="5" height="5" rx="1"/>
            <rect x="9" y="9" width="5" height="5" rx="1"/>
          </svg>
        </button>
        <button type="button" class="view-btn" id="viewListBtn" title="列表视图" aria-label="列表视图" aria-pressed="true">
          <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" aria-hidden="true">
            <path d="M2.5 4h11M2.5 8h11M2.5 12h11"/>
          </svg>
        </button>
      </div>
    </div>

    <ul class="gpu-list" id="gpuList" aria-label="可用显存"{{{HiddenWhen(s.Compute.Gpus?.Count is not > 0)}}}>{{{BuildGpuRows(c.Gpus)}}}</ul>
    <div id="computeDetails" class="processes-wrap" data-view="list"{{{HiddenWhen(!hasProcesses)}}}>
      <table class="processes numbers" role="table" aria-label="计算进程明细">
        <thead>
          <tr>
            <th scope="col">编辑器</th>
            <th scope="col">进程</th>
            <th scope="col">Conda 环境</th>
            <th scope="col">使用人</th>
            <th scope="col">启动时间</th>
            <th scope="col">已运行</th>
          </tr>
        </thead>
        <tbody id="computeRows" role="rowgroup">{{{BuildComputeRows(processes, s.Timestamp, s.ShowOperatorNames)}}}</tbody>
      </table>
    </div>
  </section>

  <details class="section sessions" id="history" open{{{HiddenWhen(!s.ShowRemoteHistory)}}}>
    <summary>
      <span class="summary-left">
        <svg class="summary-chev" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
          <path d="M6 4l4 4-4 4"/>
        </svg>
        <span class="summary-title">最近远程记录</span>
        <span class="sec-count" id="historyCount">{{{history.Count}}}</span>
      </span>
      <span class="history-end numbers" id="lastEnd">{{{EscapeHtml(LastEndLabel(history))}}}</span>
    </summary>
    <div class="sessions-card">
      <div class="history-error-bar" id="historyError" role="status" hidden>
        <span class="message">远控记录暂时无法更新，当前保留上次读取的记录。</span>
        <button type="button" class="retry-btn" id="retryHistoryBtn">重试</button>
      </div>
      <p class="empty" id="empty"{{{HiddenWhen(history.Count > 0)}}}>暂无远控记录</p>
      <table class="history numbers{{{(s.ShowOperatorNames ? " has-operator" : "")}}}" id="historyTable" aria-label="最近远程记录"{{{HiddenWhen(history.Count == 0)}}}>
        <thead><tr><th id="historyOperator" scope="col"{{{HiddenWhen(!s.ShowOperatorNames)}}}>使用人</th><th scope="col">开始</th><th scope="col">结束</th><th scope="col">时长</th></tr></thead>
        <tbody id="rows">{{{BuildSessionsRows(history, s.ShowOperatorNames)}}}</tbody>
      </table>
    </div>
  </details>
</main>

<footer class="site-foot">
  <div class="shell foot-inner">
    <span>Sentinel · 公用机管理系统</span>
    <span id="footAdminEntry"{{{HiddenWhen(rc.Status == "awaiting_desktop")}}}><a href="/admin/devices">管理员登录 · 设备绑定</a></span>
  </div>
</footer>

<script nonce="{{{nonce}}}">
const $ = id => document.getElementById(id);
const win = typeof window !== 'undefined' ? window : null;
const root = document.documentElement || null;
function text(id, value) {
  const element = $(id);
  if (element && element.textContent !== value) element.textContent = value;
}
function fmt(seconds) {
  const value = Math.max(0, Math.floor(seconds || 0));
  return [Math.floor(value / 3600), Math.floor(value % 3600 / 60), value % 60]
    .map(part => String(part).padStart(2, '0')).join(':');
}
function fmtHuman(seconds) {
  const v = Math.max(0, Math.floor(seconds || 0));
  if (v >= 86400) return Math.floor(v / 86400) + ' 天 ' + Math.floor(v % 86400 / 3600) + ' 小时';
  return fmt(v);
}
function fmtShortDuration(seconds) {
  const v = Math.max(0, Math.floor(seconds || 0));
  if (v < 60) return v + ' 秒';
  if (v < 3600) {
    const m = Math.floor(v / 60), sec = v % 60;
    return sec ? m + ' 分 ' + sec + ' 秒' : m + ' 分钟';
  }
  return fmt(v);
}
const shortTime = value => value?.length === 19 ? value.slice(5) : (value || '');
const computeAvailable = c => c.status === 'idle' || c.status === 'busy';
const hasRemote = rc => rc.is_remote && rc.status === 'occupied';
let pendingStatus, pendingHistory, pollTimer;
let lastRead = Date.now();
let lastComputeSig = '';
let lastHistorySig = '';

const stateIcons = {
  'state-ready': '<svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M3.5 8.5 6.5 11.5 12.5 5"/></svg>',
  'state-busy': '<svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="M2 8h2.5l2-4.5 3 9 2-4.5H14"/></svg>',
  'state-local': '<svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"><rect x="2" y="3" width="12" height="8" rx="1.5"/><path d="M6 13.5h4M8 11v2.5"/></svg>',
  'state-occupied': '<svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"><rect x="3.5" y="7" width="9" height="6.5" rx="1.5"/><path d="M5.5 7V5a2.5 2.5 0 0 1 5 0v2"/></svg>',
  'state-unknown': '<svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"><path d="M8 2.5 14 13H2L8 2.5Z"/><path d="M8 6.5v3M8 11.2h.01"/></svg>'
};

/* --- Telemetry & Preferences --- */
const trendSamples = [];
const TREND_WINDOW_MS = 10 * 60 * 1000;
const store = {
  get(k, fallback) { try { return localStorage.getItem(k) || fallback; } catch { return fallback; } },
  set(k, v) { try { localStorage.setItem(k, v); } catch {} }
};
const prefersDark = () => !!(win?.matchMedia && win.matchMedia('(prefers-color-scheme: dark)').matches);
const reducedMotion = () => !!(win?.matchMedia && win.matchMedia('(prefers-reduced-motion: reduce)').matches);
let liveTelemetry = {
  cpu: Number($('computeCpu')?.textContent || 0),
  mem: Number($('computeMemory')?.textContent || 0),
  proc: Number($('processCount')?.textContent || 0),
  tone: 'state-ready'
};
const coreCanvas = $('telemetryCore');
const coreCtx = coreCanvas && typeof coreCanvas.getContext === 'function' ? coreCanvas.getContext('2d') : null;
const ambientCanvas = $('ambientCanvas');
const ambientCtx = ambientCanvas && typeof ambientCanvas.getContext === 'function' ? ambientCanvas.getContext('2d') : null;
const CORE_PTS = (() => {
  const n = 430, pts = [], golden = Math.PI * (3 - Math.sqrt(5));
  for (let i = 0; i < n; i++) {
    const y = 1 - (i / (n - 1)) * 2;
    const r = Math.sqrt(Math.max(0, 1 - y * y));
    const theta = golden * i;
    pts.push({ x: Math.cos(theta) * r, y, z: Math.sin(theta) * r });
  }
  return pts;
})();
let coreAngle = 0.35;
let ambientTick = 0;
let rafId = 0, lastFrame = 0;

let currentMode = store.get('sentinel-theme', 'system');
let currentPalette = store.get('sentinel-palette', 'paper');
let sceneEnabled = store.get('sentinel-scene', 'on') !== 'off' && !reducedMotion();
let currentView = store.get('sentinel-view', 'list');

function readCssColor(varName, fallback) {
  if (typeof getComputedStyle !== 'function') return fallback;
  const target = $('statusCard') || root;
  const val = target ? getComputedStyle(target).getPropertyValue(varName).trim() : '';
  return val || fallback;
}
function drawCore() {
  if (!coreCtx || !coreCanvas.offsetWidth) return;
  const w = coreCanvas.width, h = coreCanvas.height;
  const cx = w / 2, cy = h / 2;
  const outerR = w * 0.435, innerR = w * 0.375, sphereR = w * ($('telemetryBody').hidden ? 0.39 : 0.285);
  coreCtx.clearRect(0, 0, w, h);

  const st = readCssColor('--st', '#3d6b35');
  const rx = readCssColor('--rx', '#4f7ea6');
  const tx = readCssColor('--tx', '#c8623f');
  const track = readCssColor('--line', 'rgba(38,37,35,0.11)');

  // Only show measurement arcs when both metrics are public.
  if (!$('telemetryBody').hidden) {
    coreCtx.lineCap = 'round';
    coreCtx.lineWidth = 6;
    for (const [radius, color, percent] of [[outerR, rx, liveTelemetry.cpu], [innerR, tx, liveTelemetry.mem]]) {
      coreCtx.strokeStyle = track;
      coreCtx.beginPath(); coreCtx.arc(cx, cy, radius, 0, Math.PI * 2); coreCtx.stroke();
      if (percent > 0) {
        coreCtx.strokeStyle = color;
        coreCtx.beginPath();
        coreCtx.arc(cx, cy, radius, -Math.PI / 2, -Math.PI / 2 + Math.PI * 2 * Math.min(1, percent / 100));
        coreCtx.stroke();
      }
    }
  }

  // Inner 3D rotating dot-matrix telemetry core
  const cosA = Math.cos(coreAngle), sinA = Math.sin(coreAngle);
  const tilt = 0.26, cosT = Math.cos(tilt), sinT = Math.sin(tilt);
  // Subtle equatorial reference orbit for unmistakable 3D depth
  coreCtx.save();
  coreCtx.strokeStyle = st;
  coreCtx.globalAlpha = 0.14;
  coreCtx.lineWidth = 1.4;
  coreCtx.setLineDash([3, 5]);
  coreCtx.beginPath();
  coreCtx.ellipse(cx, cy, sphereR * 0.98, sphereR * Math.sin(tilt) * 0.98, 0, 0, Math.PI * 2);
  coreCtx.stroke();
  coreCtx.restore();

  coreCtx.fillStyle = st;
  for (let i = 0; i < CORE_PTS.length; i++) {
    const p = CORE_PTS[i];
    const rx1 = p.x * cosA - p.z * sinA;
    const rz1 = p.x * sinA + p.z * cosA;
    const ry2 = p.y * cosT - rz1 * sinT;
    const rz2 = p.y * sinT + rz1 * cosT;
    if (rz2 < -0.15) continue;
    const depth = (rz2 + 1) / 2;
    const px = cx + rx1 * sphereR;
    const py = cy + ry2 * sphereR;
    coreCtx.globalAlpha = 0.12 + depth * 0.54;
    coreCtx.beginPath();
    coreCtx.arc(px, py, 1.15 + depth * 1.45, 0, Math.PI * 2);
    coreCtx.fill();
  }

  // Meaningful live state beacons inside core
  const count = liveTelemetry.tone === 'state-busy' ? Math.max(1, Math.min(liveTelemetry.proc, 6)) : 1;
  for (let b = 0; b < count; b++) {
    const phase = coreAngle * 1.2 + (b * Math.PI * 2) / count;
    const bx = liveTelemetry.tone === 'state-occupied' || liveTelemetry.tone === 'state-ready'
      ? cx : cx + Math.cos(phase) * sphereR * 0.44;
    const by = liveTelemetry.tone === 'state-occupied' || liveTelemetry.tone === 'state-ready'
      ? cy : cy + Math.sin(phase) * sphereR * 0.24;
    coreCtx.globalAlpha = 0.24;
    coreCtx.fillStyle = st;
    coreCtx.beginPath();
    coreCtx.arc(bx, by, 10 + Math.sin(ambientTick * 0.05 + b) * 2, 0, Math.PI * 2);
    coreCtx.fill();
    coreCtx.globalAlpha = 1;
    coreCtx.beginPath();
    coreCtx.arc(bx, by, 4.2, 0, Math.PI * 2);
    coreCtx.fill();
  }
  coreCtx.globalAlpha = 1;
}
function resizeAmbient() {
  if (!ambientCanvas || !ambientCanvas.parentElement) return;
  const rect = ambientCanvas.parentElement.getBoundingClientRect();
  const dpr = Math.min((win?.devicePixelRatio) || 1, 2);
  ambientCanvas.width = Math.max(1, Math.floor(rect.width * dpr));
  ambientCanvas.height = Math.max(1, Math.floor(rect.height * dpr));
  if (ambientCtx) ambientCtx.setTransform(dpr, 0, 0, dpr, 0, 0);
}
function drawAmbient() {
  if (!ambientCtx || !sceneEnabled || !ambientCanvas?.parentElement || !coreCanvas?.offsetWidth) return;
  const rect = ambientCanvas.parentElement.getBoundingClientRect();
  const w = rect.width, h = rect.height;
  ambientCtx.clearRect(0, 0, w, h);
  if (w < 640) return;

  // A fine wave behind the status indicator, independent of resource readings.
  ambientCtx.fillStyle = readCssColor('--st', '#096aca');
  const t = ambientTick * 0.014;
  for (let x = Math.floor(w * .38); x < w; x += 8) {
    const phase = x / w * 10 + t;
    for (let row = -10; row <= 10; row++) {
      const y = h * .54 + Math.sin(phase + row * .085) * h * .19 + row * 6;
      const distance = Math.abs(x - w * .835);
      ambientCtx.globalAlpha = .26 * (1 - Math.abs(row) / 11) * Math.min(1, distance / 145);
      ambientCtx.beginPath();
      ambientCtx.arc(x, y, 1.08, 0, Math.PI * 2);
      ambientCtx.fill();
    }
  }
  ambientCtx.globalAlpha = 1;
}
function scheduleVisualRedraw() {
  drawCore();
  if (sceneEnabled) drawAmbient();
  else if (ambientCtx && ambientCanvas) ambientCtx.clearRect(0, 0, ambientCanvas.width, ambientCanvas.height);
}
function animateVisuals(now) {
  rafId = 0;
  if (document.hidden || !sceneEnabled || reducedMotion() || !coreCanvas?.offsetWidth) return;
  if (now - lastFrame >= 50 && liveTelemetry.tone !== 'state-unknown') {
    const step = Math.min(100, now - lastFrame) * .06;
    coreAngle += .0042 * step;
    ambientTick += step;
    lastFrame = now;
    drawCore();
    drawAmbient();
  }
  rafId = requestAnimationFrame(animateVisuals);
}

function startVisuals() {
  if (!rafId && sceneEnabled && !document.hidden && !reducedMotion() && typeof requestAnimationFrame === 'function')
    rafId = requestAnimationFrame(animateVisuals);
}

function applyTheme(mode) {
  if (root) {
    if (mode === 'light' || mode === 'dark') root.setAttribute('data-theme', mode);
    else root.removeAttribute?.('data-theme');
  }
  const btn = $('modeBtn');
  if (btn) {
    btn.title = mode === 'dark' ? '深色 · 切换为跟随系统' : mode === 'light' ? '浅色 · 切换为深色' : prefersDark() ? '跟随系统 · 切换为浅色' : '跟随系统 · 切换为深色';
    btn.setAttribute('aria-label', btn.title);
  }
  scheduleVisualRedraw();
}
function applyPalette(palette) {
  if (root) {
    if (palette === 'wraith') root.setAttribute('data-palette', 'wraith');
    else root.removeAttribute?.('data-palette');
  }
  const btn = $('paletteBtn');
  if (btn) {
    btn.setAttribute('aria-pressed', String(palette === 'wraith'));
    btn.title = palette === 'wraith' ? '当前配色：幽影 Wraith（点击切回纸墨）' : '当前配色：纸墨 Paper（点击切换幽影）';
  }
  scheduleVisualRedraw();
}
function applyScene(enabled) {
  if (root) root.setAttribute('data-scene', enabled ? 'on' : 'off');
  const btn = $('sceneBtn');
  if (btn) {
    btn.disabled = reducedMotion();
    btn.setAttribute('aria-pressed', String(enabled));
    btn.title = btn.disabled ? '已跟随系统减少动态效果' : enabled ? '暂停点阵动效' : '启用点阵动效';
  }
  scheduleVisualRedraw();
}
function applyView(view) {
  const wrap = $('computeDetails');
  const effective = win && win.innerWidth <= 639 ? 'cards' : view;
  if (wrap) wrap.setAttribute('data-view', effective);
  $('viewCardsBtn')?.setAttribute('aria-pressed', String(effective === 'cards'));
  $('viewListBtn')?.setAttribute('aria-pressed', String(effective === 'list'));
}

$('modeBtn')?.addEventListener('click', () => {
  currentMode = currentMode === 'system' ? (prefersDark() ? 'light' : 'dark') : currentMode === 'light' ? 'dark' : 'system';
  store.set('sentinel-theme', currentMode);
  applyTheme(currentMode);
});
$('paletteBtn')?.addEventListener('click', () => {
  currentPalette = currentPalette === 'paper' ? 'wraith' : 'paper';
  store.set('sentinel-palette', currentPalette);
  applyPalette(currentPalette);
});
$('sceneBtn')?.addEventListener('click', () => {
  sceneEnabled = !sceneEnabled;
  store.set('sentinel-scene', sceneEnabled ? 'on' : 'off');
  applyScene(sceneEnabled);
  startVisuals();
});
$('viewCardsBtn')?.addEventListener('click', () => {
  currentView = 'cards';
  store.set('sentinel-view', currentView);
  applyView(currentView);
});
$('viewListBtn')?.addEventListener('click', () => {
  currentView = 'list';
  store.set('sentinel-view', currentView);
  applyView(currentView);
});
$('historyJump')?.addEventListener('click', () => { $('history').open = true; });
resizeAmbient();
applyTheme(currentMode);
applyPalette(currentPalette);
applyScene(sceneEnabled);
applyView(currentView);
win?.addEventListener('resize', () => { applyView(currentView); resizeAmbient(); scheduleVisualRedraw(); startVisuals(); });
win?.matchMedia?.('(prefers-reduced-motion: reduce)').addEventListener('change', () => {
  sceneEnabled = store.get('sentinel-scene', 'on') !== 'off' && !reducedMotion();
  applyScene(sceneEnabled);
  startVisuals();
});

/* --- Telemetry Trend Buffer (10-minute rolling window from real 5s polls) --- */
function pushTrendSample(cpu, mem) {
  const now = Date.now(), start = now - TREND_WINDOW_MS;
  if (trendSamples.length && now - trendSamples[trendSamples.length - 1].time > 15000) trendSamples.length = 0;
  const cVal = Math.max(0, Math.min(100, Number(cpu) || 0));
  const mVal = Math.max(0, Math.min(100, Number(mem) || 0));
  trendSamples.push({ time: now, cpu: cVal, mem: mVal });
  while (trendSamples[0].time < start) trendSamples.shift();
  const seconds = Math.floor((now - trendSamples[0].time) / 1000);
  text('trendRange', seconds < 1 ? '等待下一次采样' : '最近 ' + (seconds < 60 ? seconds + ' 秒' : Math.floor(seconds / 60) + ' 分钟'));

  const right = 600, base = 44;
  const yNum = percent => 41 - 38 * percent / 100;
  const y = percent => yNum(percent).toFixed(1);
  let cpuPoints, memPoints, leftX;
  if (trendSamples.length === 1 || trendSamples[trendSamples.length - 1].time === trendSamples[0].time) {
    leftX = String(right);
    cpuPoints = `${right},${y(cVal)}`;
    memPoints = `${right},${y(mVal)}`;
  } else {
    const span = Math.max(1, Math.min(TREND_WINDOW_MS, now - trendSamples[0].time));
    const origin = now - span;
    const x = time => (right * (time - origin) / span).toFixed(1);
    leftX = x(trendSamples[0].time);
    cpuPoints = trendSamples.map(sample => x(sample.time) + ',' + y(sample.cpu)).join(' ');
    memPoints = trendSamples.map(sample => x(sample.time) + ',' + y(sample.mem)).join(' ');
  }
  $('trendCpuLine')?.setAttribute('points', cpuPoints);
  $('trendMemLine')?.setAttribute('points', memPoints);
  $('trendCpuArea')?.setAttribute('points', cpuPoints + ` ${right},${base} ${leftX},${base}`);
  const cpuDot = $('trendCpuDot'), memDot = $('trendMemDot');
  if (cpuDot?.style) {
    cpuDot.style.top = (yNum(cVal) / base * 100).toFixed(1) + '%';
    cpuDot.classList?.add('visible');
  }
  if (memDot?.style) {
    memDot.style.top = (yNum(mVal) / base * 100).toFixed(1) + '%';
    memDot.classList?.add('visible');
  }
}
function updateBars(cpu, mem) {
  const cBar = $('cpuBar'), mBar = $('memBar');
  if (cBar?.style) cBar.style.width = Math.max(0, Math.min(100, Number(cpu) || 0)) + '%';
  if (mBar?.style) mBar.style.width = Math.max(0, Math.min(100, Number(mem) || 0)) + '%';
}

/* --- Status Logic & DOM Updates --- */
function remoteSummary(rc) {
  if (hasRemote(rc)) {
    if (rc.operator_name) return rc.operator_name + '正在远控';
    if (!rc.operator_registered && !rc.conflict && rc.identity_pending) return '已检测到远控，正在识别使用人';
    return rc.operator_registered ? '已检测到远控，姓名未公开' : '已检测到远控，使用人未识别';
  }
  switch (rc.status) {
    case 'idle': return '未检测到远控会话';
    case 'awaiting_desktop': return '等待桌面监测';
    case 'disabled': return '远控监测已关闭';
    case 'error': return '远控监测异常';
    case 'stale': return '远控监测数据已过期';
    default: return '远控状态检测中';
  }
}
function computeSummary(c) {
  if (c.status === 'awaiting_desktop') return '等待桌面监测';
  if (c.status === 'disabled') return '计算监测已关闭';
  if (c.status === 'error') return '计算监测异常';
  if (c.status === 'stale') return '计算监测数据已过期';
  if (!computeAvailable(c)) return '计算状态检测中';
  if (c.process_count > 0) return '运行中 · ' + c.process_count + ' 个进程';
  if (c.is_busy) return '运行中';
  return '未检测到计算进程';
}
function display(s, rc, c) {
  if (rc.status === 'awaiting_desktop')
    return ['state-unknown', '待接管', '设备在线 · 状态待确认', '等待 Sentinel 桌面进程接管。远控和计算状态暂无法确认。'];
  const coordination = s.coordination_url ? '请先通过团队协调入口确认' : '请先联系设备管理员';
  if (s.connection_state === 'remote_and_compute') {
    const contact = !rc.conflict && rc.operator_registered && rc.operator_name
      ? '请先联系 ' + rc.operator_name + ' 再连接' : coordination + '，再尝试连接';
    return ['state-occupied', '远控与计算占用', rc.conflict ? '可能有多人远控 · 有计算任务' : '远程占用 · 有计算任务',
      contact + '，保留正在运行的进程。'];
  }
  if (s.connection_state === 'remote') {
    const warning = c.status === 'stale' ? '计算监测数据已过期。' : '';
    if (rc.conflict) return ['state-occupied', '多人远控冲突', '可能有多人远控', coordination + '，再尝试连接。' + warning];
    if (rc.operator_registered && rc.operator_name)
      return ['state-occupied', '远程占用中', rc.operator_name + '正在远控', '请先联系当前使用人。' + warning];
    return ['state-occupied', '远程占用中', '正在被控', coordination + '，再尝试连接。' + warning];
  }
  if (rc.status === 'stale' || c.status === 'stale')
    return ['state-unknown', '数据已过期', '状态待确认', '监测数据已过期。' + coordination + '，再尝试连接。'];
  if (s.connection_state === 'unknown')
    return ['state-unknown', '状态未知', '当前状态无法确认', coordination + '，再尝试连接。'];
  if (s.connection_state === 'compute')
    return ['state-busy', '计算运行中', '连接前请确认', '有计算进程在运行。' + coordination + '，保留正在运行的进程。'];
  if (s.connection_state === 'local')
    return ['state-local', '本机使用中', '本机使用中', coordination + '，再尝试连接。'];
  if (s.connection_state === 'ready')
    return ['state-ready', '当前空闲', '可尝试连接', '目前未检测到远控会话或计算进程。'];
  return ['state-unknown', '状态未知', '当前状态无法确认', coordination + '，再尝试连接。'];
}
function setStatus([tone, badge, label, guidance]) {
  $('statusCard').className = 'status ' + tone + ' shell';
  const iconEl = $('stateIcon');
  if (iconEl && stateIcons[tone]) iconEl.innerHTML = stateIcons[tone];
  text('statusBadge', badge);
  text('label', label);
  text('tip', guidance);
  liveTelemetry.tone = tone;
}
function cell(row, value) {
  const td = document.createElement('td');
  td.textContent = value;
  row.appendChild(td);
  return td;
}
function historyTimeCell(row, value, startTime) {
  if (value?.length !== 19 || (value[10] !== ' ' && value[10] !== 'T')) {
    cell(row, value || '未获取');
    return;
  }
  const td = document.createElement('td');
  const time = document.createElement('time');
  time.dateTime = value.replace(' ', 'T');
  const date = document.createElement('span');
  date.textContent = value.slice(0, 10);
  date.className = startTime?.slice(0, 10) === date.textContent ? 'history-date history-date-repeat' : 'history-date';
  const clock = document.createElement('span');
  clock.className = 'history-clock';
  clock.textContent = value.slice(11);
  time.appendChild(date);
  time.appendChild(clock);
  td.appendChild(time);
  row.appendChild(td);
}
function processStartLabel(value, timestamp) {
  const offset = timestamp?.startsWith(value.slice(0, 10)) ? 11
    : timestamp?.startsWith(value.slice(0, 4)) ? 5 : 0;
  return value.slice(offset, 16);
}
function renderGpu(c) {
  const list = $('gpuList');
  const readings = computeAvailable(c) ? c.gpus || [] : [];
  const rows = readings.map(gpu => {
    const row = document.createElement('li');
    const name = document.createElement('span');
    const memory = document.createElement('span');
    name.textContent = gpu.name;
    const hasMem = Number.isFinite(gpu.free_mb) && Number.isFinite(gpu.total_mb) && gpu.total_mb > 0;
    memory.textContent = hasMem
      ? '可用 ' + (gpu.free_mb / 1024).toFixed(1) + ' / ' + (gpu.total_mb / 1024).toFixed(1) + ' GB' : '显存未获取';
    row.appendChild(name);
    row.appendChild(memory);
    if (hasMem) {
      const usedPct = Math.max(0, Math.min(100, ((gpu.total_mb - gpu.free_mb) / gpu.total_mb) * 100));
      const bar = document.createElement('div');
      bar.className = 'metric-bar';
      const fill = document.createElement('div');
      fill.className = 'metric-bar-fill metric-bar-cpu';
      if (fill.style) fill.style.width = usedPct.toFixed(0) + '%';
      bar.appendChild(fill);
      row.appendChild(bar);
    }
    return row;
  });
  list.replaceChildren(...rows);
  list.hidden = !rows.length;
  $('gpuJump').hidden = !rows.length;
  text('gpuJump', rows.length + ' 张 GPU ↓');
}
function renderCompute(c, timestamp, showNames) {
  renderGpu(c);
  const available = computeAvailable(c);
  const list = available ? (c.processes || []) : [];
  const cpuVal = c.show_system_usage ? Math.round(c.cpu_usage_percent || 0) : 0;
  const memVal = c.show_system_usage ? Math.round(c.memory_usage_percent || 0) : 0;
  const procCount = c.process_count || 0;

  $('computeMetrics').hidden = !available;
  $('telemetryBody').hidden = !available || !c.show_system_usage;
  $('computeMetrics').className = 'compute-summary numbers' + (c.show_system_usage ? ' show-system-usage' : '');
  $('cpuMetric').hidden = !c.show_system_usage;
  $('memoryMetric').hidden = !c.show_system_usage;
  $('trendStrip').hidden = !available || !c.show_system_usage;
  text('computeCpu', String(cpuVal));
  text('computeMemory', String(memVal));
  text('processCount', String(procCount));
  $('processCount').hidden = !list.length;
  $('computeSection').hidden = !list.length && !(available && c.gpus?.length);
  text('computeHeading', list.length ? '计算进程' : '显卡资源');
  liveTelemetry.cpu = available && c.show_system_usage ? cpuVal : 0;
  liveTelemetry.mem = available && c.show_system_usage ? memVal : 0;
  liveTelemetry.proc = procCount;
  updateBars(cpuVal, memVal);
  scheduleVisualRedraw();
  if (available && c.show_system_usage) pushTrendSample(cpuVal, memVal);
  else if (trendSamples.length) {
    trendSamples.length = 0;
    for (const id of ['trendCpuArea','trendCpuLine','trendMemLine']) $(id).setAttribute('points', '');
  }

  const owners = [...new Set(list.filter(p => p.owner_status === 'confirmed' && p.owner_name).map(p => p.owner_name))];
  const maxElapsed = list.reduce((m, p) => Math.max(m, p.elapsed_seconds ?? -1), -1);
  const suffix = maxElapsed >= 86400 ? '（最长已运行 ' + fmtHuman(maxElapsed) + '）' : '';
  text('computeSub', owners.length ? '归属 ' + owners.join('、') + suffix : '');
  $('computeSub').hidden = !owners.length;
  $('computeFact').className = 'fact ' + (available ? (procCount > 0 || c.is_busy ? 'gate-warn' : 'gate-ok') : 'gate-muted');

  $('computeDetails').hidden = list.length === 0;
  $('computeJump').hidden = list.length === 0;
  const viewSwitch = document.querySelector?.('.view-switch');
  if (viewSwitch) viewSwitch.hidden = list.length === 0;
  text('computeState', computeSummary(c));

  // Avoid replacing DOM nodes (and dropping focus) if structure hasn't changed; update elapsed cells in place
  const sig = JSON.stringify(list.map(p => [p.editor, p.editor_icon, p.script_name, p.module_name, p.name, p.entry_unconfirmed, p.conda_environment, p.owner_name, p.owner_status, p.start_time])) + '|' + showNames;
  const rows = $('computeRows');
  if (sig === lastComputeSig && rows.children.length === list.length) {
    for (let i = 0; i < list.length; i++) {
      const td = rows.children[i].children[5];
      const seconds = list[i].elapsed_seconds;
      if (td && seconds != null) {
        td.title = fmt(seconds);
        const label = fmtHuman(seconds);
        if (td.textContent !== label) td.textContent = label;
      }
    }
    return;
  }
  const expanded = new Set(Array.from(rows.children, row => row.children[1]?.firstChild)
    .filter(entry => entry?.className === 'process-entry' && entry.open).map(entry => entry.title));
  lastComputeSig = sig;
  rows.replaceChildren();
  for (const p of list) {
    const row = document.createElement('tr');
    row.setAttribute('role', 'row');
    const editor = document.createElement('span');
    editor.className = 'process-editor';
    if (p.editor_icon) {
      const icon = document.createElement('img');
      icon.src = p.editor_icon;
      icon.alt = '';
      editor.appendChild(icon);
    }
    const editorName = document.createElement('span');
    editorName.textContent = p.editor || '未识别';
    if (!p.editor) editorName.className = 'process-missing';
    editor.appendChild(editorName);
    cell(row, '').appendChild(editor);

    const entry = p.script_name || (p.module_name ? '-m ' + p.module_name : null);
    const process = cell(row, entry ? '' : p.name || '未识别进程');
    if (entry) {
      const name = document.createElement('strong');
      name.className = 'process-script';
      name.textContent = entry;
      name.title = entry;
      if (entry.length > 28) {
        const details = document.createElement('details');
        details.className = 'process-entry';
        details.title = entry;
        details.open = expanded.has(entry);
        const label = document.createElement('summary');
        label.setAttribute('aria-label', '完整名称：' + entry);
        label.appendChild(name);
        details.appendChild(label);
        process.appendChild(details);
      } else process.appendChild(name);
    }
    if (p.entry_unconfirmed) {
      const hint = document.createElement('small');
      hint.className = 'process-entry-note';
      hint.textContent = '计算入口待确认';
      process.appendChild(hint);
    }
    const environment = cell(row, p.conda_environment || '—');
    if (!p.conda_environment) {
      environment.className = 'process-missing';
      environment.setAttribute('aria-label', '未获取 Conda 环境');
    }
    const confirmed = p.owner_status === 'confirmed' && p.owner_name;
    const owner = cell(row, confirmed ? p.owner_name : showNames ? '未知' : '未公开');
    if (!confirmed) owner.className = 'process-missing';
    const start = cell(row, p.start_time ? '' : '—');
    start.className = 'process-start';
    if (p.start_time) {
      const time = document.createElement('time');
      time.dateTime = p.start_time.replace(' ', 'T');
      time.title = p.start_time;
      time.textContent = processStartLabel(p.start_time, timestamp);
      start.appendChild(time);
    }
    const seconds = p.elapsed_seconds;
    const elapsed = cell(row, seconds == null ? '未获取' : fmtHuman(seconds));
    if (seconds == null) {
      elapsed.className = 'process-missing';
    } else {
      elapsed.title = fmt(seconds);
    }
    rows.appendChild(row);
  }
}
async function request(url, options = {}) {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), 8000);
  try {
    const response = await fetch(url, { ...options, signal: controller.signal, cache: 'no-store' });
    return { ok: response.ok, data: await response.json() };
  } finally {
    clearTimeout(timer);
  }
}
function markStale() {
  setStatus(['state-unknown', '刷新超时', '当前状态无法确认', '状态刷新暂不可用。下方为上次读取的数据。']);
  $('remoteFact').className = 'fact gate-muted';
  $('computeFact').className = 'fact gate-muted';
  $('sampleBadge').className = 'sample-badge gate-muted';
  text('sampleLabel', '刷新中断，正在重试');
  text('updatedAt', $('updatedAt').textContent.replace('最近刷新', '上次成功刷新'));
  scheduleVisualRedraw();
}
function refreshStatus() {
  if (pendingStatus) return pendingStatus;
  pendingStatus = request('/api/status/public').then(({ok, data: s}) => {
    if (!ok || !s.remote_control || !s.compute) throw Error('status');
    const rc = s.remote_control, c = s.compute;
    setStatus(display(s, rc, c));
    text('remoteState', remoteSummary(rc));
    const remoteActive = hasRemote(rc);
    $('remoteFact').className = 'fact ' + (remoteActive ? 'gate-hot' : rc.status === 'idle' ? 'gate-ok' : 'gate-muted');
    $('sampleBadge').className = 'sample-badge gate-ok';
    text('sampleLabel', '每 5 秒刷新');
    const coordinationLink = $('coordinationLink');
    coordinationLink.hidden = !s.coordination_url || s.connection_state === 'ready' || rc.status === 'awaiting_desktop';
    coordinationLink.href = s.coordination_url || '';
    $('adminEntry').hidden = rc.status === 'awaiting_desktop';
    $('footAdminEntry').hidden = rc.status === 'awaiting_desktop';
    $('remoteDetails').hidden = !remoteActive || !s.show_remote_history;
    $('remoteSub').hidden = remoteActive || !s.show_remote_history;
    text('remoteStart', shortTime(rc.start_time) || '未获取');
    text('remoteElapsed', fmt(rc.elapsed_seconds));
    renderCompute(c, s.timestamp, s.show_operator_names);
    text('updatedAt', s.timestamp ? '最近刷新 · ' + shortTime(s.timestamp) : '刷新时间未获取');
    lastRead = Date.now();
  }).catch(markStale).finally(() => { pendingStatus = null; });
  return pendingStatus;
}
function refreshHistory() {
  if (pendingHistory) return pendingHistory;
  pendingHistory = request('/api/remote/sessions/public').then(({ok, data}) => {
    if (!ok || !Array.isArray(data.sessions)) throw Error('history');
    const list = data.visible ? data.sessions.slice(0, 5) : [], rows = $('rows');
    $('history').hidden = !data.visible;
    $('historyJump').hidden = !data.visible;
    $('historyOperator').hidden = !data.show_operator_names;
    $('historyTable').className = 'history numbers' + (data.show_operator_names ? ' has-operator' : '');
    $('historyTable').hidden = !list.length;
    $('empty').hidden = !!list.length;
    text('historyCount', String(list.length));
    const sig = JSON.stringify(list) + '|' + data.show_operator_names;
    if (sig !== lastHistorySig) {
      lastHistorySig = sig;
      rows.replaceChildren();
      for (const s of list) {
        const tr = document.createElement('tr');
        if (data.show_operator_names) {
          const op = cell(tr, s.operator_name || '使用人未识别');
          if (!s.operator_name) op.className = 'history-missing';
        }
        historyTimeCell(tr, s.start_time);
        historyTimeCell(tr, s.end_time, s.start_time);
        const dur = cell(tr, fmtShortDuration(s.duration_seconds));
        dur.title = fmt(s.duration_seconds);
        rows.appendChild(tr);
      }
    }
    let lastEnd = '';
    for (const s of list) if (s.end_time && s.end_time > lastEnd) lastEnd = s.end_time;
    const endLabel = lastEnd ? '上次结束 · ' + shortTime(lastEnd) : '暂无结束记录';
    text('lastEnd', endLabel);
    text('remoteSub', endLabel);
    $('historyError').hidden = true;
  }).catch(() => {
    // Preserve previously loaded rows instead of wiping the table on a transient error
    $('historyError').hidden = false;
  }).finally(() => { pendingHistory = null; });
  return pendingHistory;
}
function hydrateSsr() {
  for (const td of (document.querySelectorAll ? document.querySelectorAll('#rows td:first-child') : [])) {
    if (td.textContent === '使用人未识别') td.classList.add('history-missing');
  }
  const initCpu = Number($('computeCpu')?.textContent || 0);
  const initMem = Number($('computeMemory')?.textContent || 0);
  const initProc = Number($('processCount')?.textContent || 0);
  liveTelemetry.cpu = initCpu;
  liveTelemetry.mem = initMem;
  liveTelemetry.proc = initProc;
  const statusCard = $('statusCard');
  if (statusCard) {
    const m = statusCard.className.match(/state-\w+/);
    if (m) liveTelemetry.tone = m[0];
  }
  updateBars(initCpu, initMem);

  scheduleVisualRedraw();
  startVisuals();
}
function schedule() {
  clearTimeout(pollTimer);
  if (!document.hidden) pollTimer = setTimeout(poll, 5000);
}
async function poll(manual = false) {
  if (document.hidden && !manual) return;
  const btn = $('refreshBtn');
  if (manual && btn?.classList) btn.classList.add('spinning');
  if (!manual && Date.now() - lastRead > 15000) markStale();
  const h = refreshHistory();
  await refreshStatus();
  await h;
  if (manual && btn?.classList) setTimeout(() => btn.classList.remove('spinning'), 320);
  schedule();
}
$('refreshBtn')?.addEventListener('click', () => { clearTimeout(pollTimer); poll(true); });
$('retryHistoryBtn')?.addEventListener('click', () => refreshHistory());
document.addEventListener('visibilitychange', () => {
  clearTimeout(pollTimer);
  if (!document.hidden) {
    poll();
    startVisuals();
  }
});
hydrateSsr();
poll();
</script>
</body>
</html>
""";
    }

    private static string BuildStateIconSvg(string statusClass) => statusClass switch
    {
        "state-ready" => """<svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M3.5 8.5 6.5 11.5 12.5 5"/></svg>""",
        "state-busy" => """<svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="M2 8h2.5l2-4.5 3 9 2-4.5H14"/></svg>""",
        "state-local" => """<svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"><rect x="2" y="3" width="12" height="8" rx="1.5"/><path d="M6 13.5h4M8 11v2.5"/></svg>""",
        "state-occupied" => """<svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"><rect x="3.5" y="7" width="9" height="6.5" rx="1.5"/><path d="M5.5 7V5a2.5 2.5 0 0 1 5 0v2"/></svg>""",
        _ => """<svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"><path d="M8 2.5 14 13H2L8 2.5Z"/><path d="M8 6.5v3M8 11.2h.01"/></svg>"""
    };

    private static string FormatHumanDuration(int seconds)
    {
        var v = Math.Max(0, seconds);
        return v >= 86400 ? $"{v / 86400} 天 {(v % 86400) / 3600} 小时" : TimeFormat.FormatDuration(v);
    }

    private static string BuildSessionsRows(List<PublicSessionView> sessions, bool showNames)
    {
        var rows = new StringBuilder();
        foreach (var session in sessions)
        {
            rows.Append("<tr>");
            if (showNames)
                rows.Append("<td>").Append(EscapeHtml(session.OperatorName ?? "使用人未识别")).Append("</td>");
            AppendHistoryTimeCell(rows, session.StartTime);
            AppendHistoryTimeCell(rows, session.EndTime, session.StartTime);
            rows.Append("<td>").Append(TimeFormat.FormatDuration(session.DurationSeconds)).Append("</td></tr>");
        }
        return rows.ToString();
    }

    private static void AppendHistoryTimeCell(StringBuilder rows, string? value, string? startTime = null)
    {
        if (value?.Length != 19 || value[10] is not (' ' or 'T'))
        {
            rows.Append("<td>").Append(EscapeHtml(string.IsNullOrEmpty(value) ? "未获取" : value)).Append("</td>");
            return;
        }

        var date = value[..10];
        rows.Append("<td><time datetime=\"").Append(EscapeHtml(value.Replace(' ', 'T')))
            .Append("\"><span class=\"history-date");
        if (startTime?.StartsWith(date, StringComparison.Ordinal) == true)
            rows.Append(" history-date-repeat");
        rows.Append("\">").Append(EscapeHtml(date))
            .Append("</span><span class=\"history-clock\">").Append(EscapeHtml(value[11..]))
            .Append("</span></time></td>");
    }

    private static string BuildComputeRows(List<PublicComputeProcessView> processes, string timestamp, bool showNames)
    {
        var rows = new StringBuilder();
        foreach (var process in processes)
        {
            rows.Append("<tr role=\"row\"><td><span class=\"process-editor\">");
            if (process.EditorIcon != null)
                rows.Append("<img src=\"").Append(EscapeHtml(process.EditorIcon)).Append("\" alt=\"\">");
            rows.Append(process.Editor == null ? "<span class=\"process-missing\">" : "<span>")
                .Append(EscapeHtml(process.Editor ?? "未识别")).Append("</span></span></td><td>");
            var entry = process.ScriptName ?? (process.ModuleName is { } module ? $"-m {module}" : null);
            if (entry is not null)
                rows.Append("<strong class=\"process-script\">").Append(EscapeHtml(entry))
                    .Append("</strong>");
            else
                rows.Append(EscapeHtml(process.Name));
            if (process.EntryUnconfirmed)
                rows.Append("<small class=\"process-entry-note\">计算入口待确认</small>");

            rows.Append("</td>");
            if (string.IsNullOrEmpty(process.CondaEnvironment))
                rows.Append("<td class=\"process-missing\" aria-label=\"未获取 Conda 环境\">—</td>");
            else
                rows.Append("<td>").Append(EscapeHtml(process.CondaEnvironment)).Append("</td>");
            rows.Append(process.OwnerName == null ? "<td class=\"process-missing\">" : "<td>")
                .Append(EscapeHtml(process.OwnerName ?? (showNames ? "未知" : "未公开"))).Append("</td>");
            rows.Append("<td class=\"process-start\">");
            if (process.StartTime is { } start)
            {
                rows.Append("<time datetime=\"").Append(EscapeHtml(start.Replace(' ', 'T')))
                    .Append("\" title=\"").Append(EscapeHtml(start)).Append("\">")
                    .Append(EscapeHtml(ProcessStartLabel(start, timestamp))).Append("</time>");
            }
            else
                rows.Append('—');
            rows.Append("</td>");
            if (process.ElapsedSeconds is { } elapsed)
            {
                rows.Append("<td");
                if (elapsed >= 24 * 3600)
                    rows.Append(" title=\"").Append(TimeFormat.FormatDuration(elapsed)).Append('"');
                rows.Append('>').Append(FormatHumanDuration(elapsed));
            }
            else
                rows.Append("<td class=\"process-missing\">未获取");
            rows.Append("</td></tr>");
        }
        return rows.ToString();
    }

    private static string BuildGpuRows(IReadOnlyList<PublicGpuView>? readings)
    {
        var rows = new StringBuilder();
        foreach (var gpu in readings ?? [])
        {
            var memory = gpu.FreeMb is double free && gpu.TotalMb is float total
                ? FormattableString.Invariant($"可用 {free / 1024.0:F1} / {total / 1024.0:F1} GB") : "显存未获取";
            rows.Append("<li><span>").Append(EscapeHtml(gpu.Name))
                .Append("</span><span>").Append(memory).Append("</span></li>");
        }
        return rows.ToString();
    }

    private static (string CssClass, string Badge, string Label, string Tip) DescribeStatus(PublicStatusView status)
    {
        var rc = status.Remote;
        var c = status.Compute;
        if (rc.Status == "awaiting_desktop")
            return ("state-unknown", "待接管", "设备在线 · 状态待确认", "等待 Sentinel 桌面进程接管。远控和计算状态暂无法确认。");
        var coordination = status.CoordinationUrl != null ? "请先通过团队协调入口确认" : "请先联系设备管理员";
        if (status.Connection == "remote_and_compute")
        {
            var contact = !rc.Conflict && rc.OperatorRegistered && rc.OperatorName != null
                ? $"请先联系 {rc.OperatorName} 再连接" : coordination + "，再尝试连接";
            return ("state-occupied", "远控与计算占用", rc.Conflict ? "可能有多人远控 · 有计算任务" : "远程占用 · 有计算任务",
                contact + "，保留正在运行的进程。");
        }
        if (status.Connection == "remote")
        {
            var warning = c.Status == "stale" ? "计算监测数据已过期。" : "";
            if (rc.Conflict)
                return ("state-occupied", "多人远控冲突", "可能有多人远控", coordination + "，再尝试连接。" + warning);
            return rc.OperatorRegistered && rc.OperatorName != null
                ? ("state-occupied", "远程占用中", rc.OperatorName + "正在远控", "请先联系当前使用人。" + warning)
                : ("state-occupied", "远程占用中", "正在被控", coordination + "，再尝试连接。" + warning);
        }
        if (rc.Status == "stale" || c.Status == "stale")
            return ("state-unknown", "数据已过期", "状态待确认", "监测数据已过期。" + coordination + "，再尝试连接。");
        if (status.Connection == "unknown")
            return ("state-unknown", "状态未知", "当前状态无法确认", coordination + "，再尝试连接。");
        if (status.Connection == "compute")
            return ("state-busy", "计算运行中", "连接前请确认", "有计算进程在运行。" + coordination + "，保留正在运行的进程。");
        if (status.Connection == "local")
            return ("state-local", "本机使用中", "本机使用中", coordination + "，再尝试连接。");
        return ("state-ready", "当前空闲", "可尝试连接", "目前未检测到远控会话或计算进程。");
    }

    private static string RemoteSummary(PublicRemoteView remote) => remote.Status switch
    {
        "occupied" when remote.IsRemote => remote.OperatorName is { } name ? name + "正在远控"
            : remote.OperatorRegistered ? "已检测到远控，姓名未公开"
            : !remote.Conflict && remote.IdentityPending ? "已检测到远控，正在识别使用人" : "已检测到远控，使用人未识别",
        "idle" => "未检测到远控会话",
        "awaiting_desktop" => "等待桌面监测",
        "disabled" => "远控监测已关闭",
        "error" => "远控监测异常",
        "stale" => "远控监测数据已过期",
        _ => "远控状态检测中"
    };

    private static string ComputeSummary(PublicComputeView compute) => compute.Status switch
    {
        "disabled" => "计算监测已关闭",
        "awaiting_desktop" => "等待桌面监测",
        "error" => "计算监测异常",
        "stale" => "计算监测数据已过期",
        "idle" or "busy" when compute.ProcessCount > 0 => $"运行中 · {compute.ProcessCount} 个进程",
        "idle" or "busy" when compute.IsBusy => "运行中",
        "idle" or "busy" => "未检测到计算进程",
        _ => "计算状态检测中"
    };

    private static string LastEndLabel(List<PublicSessionView> history)
    {
        var end = history.Select(session => session.EndTime).Max(StringComparer.Ordinal);
        return ShortTime(end) is { } time ? "上次结束 · " + time : "暂无结束记录";
    }

    private static string UpdateLabel(string? timestamp) =>
        ShortTime(timestamp) is { } time ? "最近刷新 · " + time : "刷新时间未获取";

    private static string? ShortTime(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Length == 19 ? value[5..] : value;

    private static string ProcessStartLabel(string value, string timestamp)
    {
        var offset = timestamp.StartsWith(value[..10], StringComparison.Ordinal) ? 11
            : timestamp.StartsWith(value[..4], StringComparison.Ordinal) ? 5 : 0;
        return value[offset..16];
    }

    private static string HiddenWhen(bool hide) => hide ? " hidden" : "";

    private static string EscapeHtml(string s)
        => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
            .Replace("\"", "&quot;").Replace("'", "&#39;");
}
