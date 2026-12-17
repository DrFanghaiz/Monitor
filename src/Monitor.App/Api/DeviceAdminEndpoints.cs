using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Monitor.App.Services;
using Monitor.App.Repositories;
using System.Globalization;
using Serilog;

namespace Monitor.App.Api;

public static class DeviceAdminEndpoints
{
    public static void MapDeviceAdmin(this WebApplication app)
    {
        app.MapGet("/admin/devices", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var nonce = WebSecurityHeaders.AllowPageInlineAssets(context.Response);
            return Results.Content(BuildPage(nonce), "text/html; charset=utf-8");
        });

        var api = app.MapGroup("/api/admin/devices");
        api.MapGet("/", (HttpContext context, WebAccessService auth, RemoteMonitorService monitor) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!RemoteEndpoints.TryGetValidToken(context.Request, auth, out _)) return Results.Unauthorized();
            var (members, bindings, observations) = monitor.GetDeviceBindingState();
            return Results.Ok(new
            {
                members,
                bindings = bindings.Select(b => new { tool = b.Tool, id = b.DeviceId, member = b.MemberName, note = b.Note }),
                observations = observations.Select(s => new { tool = s.ConfirmedDeviceTool, id = s.ConfirmedDeviceId, time = s.StartTime })
            });
        });
        api.MapPost("/", (HttpRequest request, WebAccessService auth, RemoteMonitorService monitor, DeviceBindingRequest change) =>
        {
            if (!RemoteEndpoints.TryGetValidToken(request, auth, out _)) return Results.Unauthorized();
            if (string.IsNullOrWhiteSpace(change.Tool) || string.IsNullOrWhiteSpace(change.Id))
                return Results.BadRequest(new { detail = "请先选择设备。" });
            return monitor.TryChangeDeviceBinding(change.Tool, change.Id, change.Member, change.Remove, out var error)
                ? Results.Ok() : Results.BadRequest(new { detail = error });
        });
        api.MapGet("/maintenance", (HttpContext context, WebAccessService auth, StatusService status, IRemoteSessionRepository sessions) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!RemoteEndpoints.TryGetValidToken(context.Request, auth, out _)) return Results.Unauthorized();
            var compute = status.GetFullStatus().Compute;
            var processes = compute.Status == "busy" ? compute.Processes : [];
            return Results.Ok(new
            {
                history = sessions.GetRecentRemoteSessions(30, includeActive: false)
                    .Select(session => new
                    {
                        id = session.Id,
                        time = session.StartTime,
                        end = session.EndTime,
                        duration = session.DurationSeconds,
                        tool = session.RemoteType,
                        owner = session.OperatorName
                    }),
                processes = processes.Where(process => process.StartTimeUtcTicks.HasValue)
                    .Select(process => new
                    {
                        pid = process.Pid,
                        start = process.StartTimeUtcTicks!.Value.ToString(CultureInfo.InvariantCulture),
                        name = process.ScriptName ?? (process.ModuleName is { } module ? $"-m {module}" : process.Name),
                        editor = string.IsNullOrWhiteSpace(process.Editor) ? null : process.Editor.Trim(),
                        conda = string.IsNullOrWhiteSpace(process.CondaEnvironment) ? null : process.CondaEnvironment.Trim(),
                        elapsed = process.ElapsedSeconds > 0 ? (int?)process.ElapsedSeconds : null,
                        owner = process.OwnerStatus == "confirmed" ? process.OwnerName : null
                    })
            });
        });
        api.MapPost("/members", (HttpRequest request, WebAccessService auth, RemoteMonitorService monitor, MemberChange change) =>
        {
            if (!RemoteEndpoints.TryGetValidToken(request, auth, out _)) return Results.Unauthorized();
            if (string.IsNullOrWhiteSpace(change.Name)) return Results.BadRequest(new { detail = "请输入成员姓名。" });
            if (!monitor.TryChangeMemberRoster(change.Name, change.Add, out var error))
                return Results.BadRequest(new { detail = error });
            Log.Information("Web admin changed member roster (add={Add}, member={Member})", change.Add, change.Name.Trim());
            return Results.Ok();
        });
        api.MapPost("/history/operator", (HttpRequest request, WebAccessService auth, RemoteMonitorService monitor, HistoryOperatorChange change) =>
        {
            if (!RemoteEndpoints.TryGetValidToken(request, auth, out _)) return Results.Unauthorized();
            if (change.Id <= 0 || string.IsNullOrWhiteSpace(change.Member))
                return Results.BadRequest(new { detail = "请选择记录和成员。" });
            if (!monitor.TryCorrectSessionOperator(change.Id, change.Member, out var error, completedOnly: true))
                return Results.BadRequest(new { detail = error });
            Log.Information("Web admin corrected remote session operator (session={Session}, member={Member})", change.Id, change.Member);
            return Results.Ok();
        });
        api.MapPost("/compute/owner", (HttpRequest request, WebAccessService auth, ComputeMonitorService monitor, ProcessOwnerChange change) =>
        {
            if (!RemoteEndpoints.TryGetValidToken(request, auth, out _)) return Results.Unauthorized();
            if (change.Pid <= 0 || !long.TryParse(change.Start, NumberStyles.None, CultureInfo.InvariantCulture, out var start) || start <= 0
                || (!change.Clear && string.IsNullOrWhiteSpace(change.Member)) || (change.Clear && change.Member is not null))
                return Results.BadRequest(new { detail = "请选择仍在运行的进程以及要保存的归属。" });
            if (!monitor.TrySetProcessOwner(change.Pid, start, change.Member, out var error))
                return Results.BadRequest(new { detail = error });
            Log.Information("Web admin changed compute owner (pid={Pid}, start={Start}, member={Member})", change.Pid, start, change.Member);
            return Results.Ok();
        });
        api.MapDelete("/session", (HttpRequest request, WebAccessService auth) =>
        {
            if (RemoteEndpoints.TryGetValidToken(request, auth, out var token)) auth.RevokeToken(token);
            return Results.NoContent();
        });
    }

    public sealed record DeviceBindingRequest(string Tool, string Id, string? Member, bool Remove);
    public sealed record MemberChange(string? Name, bool Add);
    public sealed record HistoryOperatorChange(int Id, string? Member);
    public sealed record ProcessOwnerChange(int Pid, string? Start, string? Member, bool Clear);

    private static string BuildPage(string nonce) => $$$"""
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>设备与归属管理 · Sentinel</title>
<style nonce="{{{nonce}}}">
{{{WebStatusPageEndpoints.SharedPageStyles}}}
body {
  min-height: 100vh;
  padding: 0;
  --ease-out: cubic-bezier(0.22, 1, 0.36, 1);
  --accent: var(--blue);
  --accent-s: var(--blue-s);
}
.topbar-wrap {
  position: sticky;
  top: 0;
  z-index: 20;
  background: color-mix(in srgb, var(--bg) 84%, transparent);
  backdrop-filter: blur(18px) saturate(180%);
  border-bottom: 1px solid var(--line);
}
.topbar {
  width: min(980px, 100%);
  margin: 0 auto;
  padding: 0 24px;
  min-height: 60px;
  display: flex;
  justify-content: space-between;
  align-items: center;
  gap: 12px;
}
.brand, .top-tools { display: inline-flex; align-items: center; gap: 8px; }
.brand {
  color: var(--text);
  text-decoration: none;
  font-weight: 600;
  font-size: 15px;
  letter-spacing: -0.02em;
}
.brand-icon { width: 24px; height: 24px; border-radius: 6px; display: block; flex: none; }
.brand-sep { color: var(--line-strong); font-weight: 400; }
.brand-sub { color: var(--muted); font-size: 13px; font-weight: 500; }
.tool-sep { width: 1px; height: 14px; background: var(--line-strong); margin-inline: 4px; }
.status-link {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  min-height: 32px;
  padding: 0 10px;
  border-radius: 8px;
  color: var(--text2);
  text-decoration: none;
  font-size: 13px;
  font-weight: 500;
  white-space: nowrap;
  transition: color .15s var(--ease-out), background-color .15s var(--ease-out);
}
.status-link:hover { color: var(--text); background: var(--s2); }
.status-link svg, .icon-btn svg, .btn-ico svg { width: 15px; height: 15px; display: block; flex: none; }
.icon-btn {
  display: inline-grid;
  place-items: center;
  width: 32px;
  height: 32px;
  min-height: 32px;
  padding: 0;
  border: 1px solid transparent;
  border-radius: 8px;
  background: transparent;
  color: var(--text2);
  transition: color .15s var(--ease-out), background-color .15s var(--ease-out), border-color .15s var(--ease-out);
}
.icon-btn:hover { background: var(--s2); color: var(--text); opacity: 1; }
.icon-btn[aria-pressed="true"] {
  border-color: var(--line);
  background: var(--card);
  color: var(--text);
  box-shadow: var(--shadow);
}
.admin-page { width: min(980px, 100%); margin: 0 auto; padding: 26px 24px 88px; }

/* Login shell */
.login-card {
  max-width: 400px;
  margin: 44px auto 24px;
  padding: 28px;
}
.login-badge {
  width: 40px;
  height: 40px;
  border-radius: 11px;
  display: grid;
  place-items: center;
  margin-bottom: 16px;
  background: var(--s2);
  border: 1px solid var(--line);
  color: var(--text2);
}
.login-badge svg { width: 19px; height: 19px; }
.form-title { margin: 0 0 6px; font-size: 22px; font-weight: 650; letter-spacing: -0.025em; }
.admin-intro { margin: 0 0 22px; color: var(--muted); font-size: 13.5px; line-height: 1.55; }
.pwd-wrap { position: relative; display: flex; align-items: center; }
.pwd-wrap input { padding-right: 40px; }
.pwd-toggle {
  position: absolute;
  right: 4px;
  width: 32px;
  height: 32px;
  min-height: 32px;
  padding: 0;
  border: 0;
  border-radius: 7px;
  background: transparent;
  color: var(--muted);
  display: inline-grid;
  place-items: center;
}
.pwd-toggle:hover { background: color-mix(in srgb, var(--text) 7%, transparent); color: var(--text); opacity: 1; }
.pwd-toggle svg { width: 16px; height: 16px; }
.login-error {
  margin: 12px 0 0;
  padding: 9px 12px;
  border-radius: 9px;
  background: var(--red-s);
  color: var(--red);
  font-size: 13px;
  line-height: 1.45;
}
.login-submit { width: 100%; margin-top: 18px; }

/* Workspace header & navigation */
.ws-head {
  display: flex;
  align-items: flex-end;
  justify-content: space-between;
  gap: 12px 16px;
  flex-wrap: wrap;
  margin-bottom: 18px;
}
.ws-title { margin: 0; font-size: 24px; font-weight: 650; letter-spacing: -0.03em; line-height: 1.25; }
.ws-sub { margin: 4px 0 0; font-size: 13px; color: var(--muted); }
.ws-actions { display: inline-flex; align-items: center; gap: 8px; flex-wrap: wrap; }
.secondary-button, .danger-button, .ghost-button {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  gap: 6px;
  min-height: 34px;
  padding: 0 12px;
  border: 1px solid var(--line-strong);
  border-radius: 9px;
  background: var(--card);
  color: var(--text);
  font-size: 13px;
  font-weight: 500;
  white-space: nowrap;
  transition: background-color .14s var(--ease-out), border-color .14s var(--ease-out), color .14s var(--ease-out);
}
.secondary-button:hover:not(:disabled) { background: var(--s2); opacity: 1; }
.primary-sm {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  gap: 6px;
  min-height: 34px;
  padding: 0 14px;
  border: 0;
  border-radius: 9px;
  background: var(--btn-bg);
  color: var(--btn-fg);
  font-size: 13px;
  font-weight: 600;
  white-space: nowrap;
}
.danger-button {
  border-color: color-mix(in srgb, var(--red) 36%, var(--line));
  background: transparent;
  color: var(--red);
}
.danger-button:hover:not(:disabled) { background: var(--red-s); opacity: 1; }
.danger-button.confirming {
  border-color: var(--red);
  background: var(--red);
  color: #fff;
}
.danger-button.confirming:hover:not(:disabled) { opacity: .9; }
.ghost-button, .dismiss-button {
  min-height: 32px;
  padding: 0 10px;
  border: 1px solid transparent;
  border-radius: 8px;
  background: transparent;
  color: var(--text2);
  font-size: 13px;
  font-weight: 500;
}
.ghost-button:hover:not(:disabled), .dismiss-button:hover:not(:disabled) { background: var(--s2); color: var(--text); opacity: 1; }

/* Attention banner */
.attention-bar {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 10px 16px;
  flex-wrap: wrap;
  margin-bottom: 16px;
  padding: 10px 14px;
  border: 1px solid color-mix(in srgb, var(--amber) 34%, var(--line));
  border-radius: 12px;
  background: var(--amber-s);
  color: var(--text);
  font-size: 13px;
}
.attention-copy { display: inline-flex; align-items: center; gap: 8px; font-weight: 500; }
.attention-dot { width: 8px; height: 8px; border-radius: 50%; background: var(--amber); flex: none; }
.attention-links { display: inline-flex; align-items: center; gap: 8px; flex-wrap: wrap; }
.attention-btn {
  min-height: 28px;
  padding: 0 10px;
  border: 1px solid color-mix(in srgb, var(--amber) 35%, var(--line));
  border-radius: 7px;
  background: var(--card);
  color: var(--text);
  font-size: 12.5px;
  font-weight: 500;
}
.attention-btn:hover { background: var(--s2); opacity: 1; }

/* Tab rail */
.admin-toolbar {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 10px;
  margin-bottom: 18px;
  border-bottom: 1px solid var(--line);
  padding-bottom: 12px;
}
.quick-jump {
  display: flex;
  align-items: center;
  gap: 4px;
  padding: 4px;
  border-radius: 11px;
  background: var(--s2);
  border: 1px solid var(--line);
  overflow-x: auto;
  scrollbar-width: none;
  max-width: 100%;
}
.quick-jump::-webkit-scrollbar { display: none; }
.quick-jump a {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  min-height: 32px;
  padding: 0 12px;
  border-radius: 8px;
  color: var(--text2);
  text-decoration: none;
  font-size: 13px;
  font-weight: 500;
  white-space: nowrap;
  transition: color .14s var(--ease-out), background-color .14s var(--ease-out), box-shadow .14s var(--ease-out);
}
.quick-jump a:hover { color: var(--text); background: color-mix(in srgb, var(--card) 55%, transparent); }
.quick-jump a[aria-current="page"] {
  color: var(--text);
  background: var(--card);
  font-weight: 600;
  box-shadow: 0 1px 2px rgba(0, 0, 0, .06), 0 0 0 1px var(--line);
}
.tab-count {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  min-width: 20px;
  height: 18px;
  padding: 0 6px;
  border-radius: 999px;
  background: color-mix(in srgb, var(--text) 8%, transparent);
  color: var(--muted);
  font-family: var(--mono);
  font-size: 11px;
  font-weight: 600;
  font-variant-numeric: tabular-nums;
}
.tab-count.is-alert { background: var(--amber-s); color: var(--amber); }
.quick-jump a[aria-current="page"] .tab-count:not(.is-alert) {
  background: var(--s2);
  color: var(--text2);
}
.view-all-btn { flex: none; }
.view-all-btn[aria-pressed="true"] {
  background: var(--s2);
  border-color: var(--line-strong);
  color: var(--text);
}

/* Section cards */
#admin section { scroll-margin-top: 74px; }
.admin-card { padding: 20px 22px; }
.card-top {
  display: flex;
  align-items: flex-start;
  justify-content: space-between;
  gap: 12px 16px;
  flex-wrap: wrap;
  margin-bottom: 14px;
}
.section-title { margin: 0; font-size: 17px; font-weight: 620; letter-spacing: -0.015em; }
.section-desc { margin: 3px 0 0; color: var(--muted); font-size: 12.5px; }
.card-controls { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; }
.search-wrap { position: relative; display: inline-flex; align-items: center; }
.search-wrap svg {
  position: absolute;
  left: 10px;
  width: 14px;
  height: 14px;
  color: var(--muted);
  pointer-events: none;
}
.search-input {
  min-height: 34px;
  width: 210px;
  border: 1px solid var(--line-strong);
  border-radius: 9px;
  padding: 0 11px 0 31px;
  background: var(--s2);
  color: var(--text);
  font: inherit;
  font-size: 13px;
}
.search-input::placeholder { color: var(--muted); opacity: 1; }
.seg-filter {
  display: inline-flex;
  padding: 3px;
  border-radius: 9px;
  background: var(--s2);
  border: 1px solid var(--line);
}
.seg-filter button {
  min-height: 26px;
  padding: 0 10px;
  border: 0;
  border-radius: 6px;
  background: transparent;
  color: var(--text2);
  font-size: 12.5px;
  font-weight: 500;
}
.seg-filter button[aria-pressed="true"] {
  background: var(--card);
  color: var(--text);
  font-weight: 600;
  box-shadow: 0 1px 2px rgba(0, 0, 0, .06);
}

/* Filter chips (bound devices) */
.filter-strip {
  display: flex;
  align-items: center;
  gap: 6px;
  flex-wrap: wrap;
  margin: 0 0 12px;
}
.filter-chip {
  min-height: 28px;
  padding: 0 10px;
  border: 1px solid var(--line);
  border-radius: 999px;
  background: transparent;
  color: var(--text2);
  font-size: 12.5px;
  font-weight: 500;
}
.filter-chip:hover { background: var(--s2); color: var(--text); opacity: 1; }
.filter-chip[aria-pressed="true"] {
  border-color: var(--btn-bg);
  background: var(--btn-bg);
  color: var(--btn-fg);
}

/* Inline list rows */
.binding-list { margin: 0; padding: 0; list-style: none; }
.binding-row {
  display: grid;
  grid-template-columns: minmax(0, 1.5fr) minmax(0, 1fr) auto;
  gap: 10px 14px;
  align-items: center;
  padding: 13px 0;
  border-top: 1px solid var(--line);
  overflow-wrap: anywhere;
}
.binding-row:first-child { border-top: 1px solid var(--line); }
.binding-row:last-child { padding-bottom: 2px; }
.row-main { min-width: 0; }
.row-title-line { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; }
.row-title-line strong { font-weight: 600; font-size: 14px; color: var(--text); }
.row-meta {
  display: flex;
  align-items: center;
  gap: 6px 10px;
  flex-wrap: wrap;
  margin-top: 4px;
  color: var(--muted);
  font-size: 12.5px;
}
.pill {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  height: 21px;
  padding: 0 8px;
  border-radius: 999px;
  font-size: 11.5px;
  font-weight: 550;
  background: var(--s2);
  color: var(--text2);
  white-space: nowrap;
}
.pill.is-blue { background: var(--blue-s); color: var(--blue); }
.pill.is-amber { background: var(--amber-s); color: var(--amber); }
.pill.is-green { background: var(--green-s); color: var(--green); }
.owner-cell { display: flex; align-items: center; gap: 9px; min-width: 0; }
.avatar {
  width: 28px;
  height: 28px;
  border-radius: 50%;
  flex: none;
  display: grid;
  place-items: center;
  background: var(--blue-s);
  color: var(--blue);
  font-size: 12px;
  font-weight: 650;
}
.owner-name { font-weight: 600; font-size: 13.5px; color: var(--text); }
.row-actions { display: flex; justify-content: flex-end; align-items: center; flex-wrap: wrap; gap: 6px; }
.binding-row > .row-actions { grid-column: 3; }

/* Inline editor strip (devices, history, compute) */
.binding-editor, .inline-editor {
  grid-column: 1 / -1;
  display: grid;
  gap: 10px;
  margin-top: 4px;
  padding: 13px 14px;
  border: 1px solid var(--line-strong);
  border-radius: 12px;
  background: color-mix(in srgb, var(--s2) 55%, var(--card));
}
.editor-chips-wrap { display: flex; align-items: center; gap: 6px; flex-wrap: wrap; }
.editor-label { font-size: 12px; color: var(--muted); font-weight: 500; margin-right: 2px; }
.member-chip {
  min-height: 28px;
  padding: 0 11px;
  border: 1px solid var(--line-strong);
  border-radius: 999px;
  background: var(--card);
  color: var(--text);
  font-size: 12.5px;
  font-weight: 500;
}
.member-chip:hover { border-color: var(--blue); color: var(--blue); opacity: 1; }
.member-chip[aria-pressed="true"] {
  border-color: var(--btn-bg);
  background: var(--btn-bg);
  color: var(--btn-fg);
}
.editor-bar {
  display: flex;
  align-items: flex-end;
  justify-content: space-between;
  gap: 10px;
  flex-wrap: wrap;
}
.editor-bar .field { flex: 1 1 200px; max-width: 280px; }
.editor-bar .field select { min-height: 34px; font-size: 13px; background: var(--card); }
.editor-bar .actions { display: flex; align-items: center; gap: 6px; margin: 0; }

/* Roster grid */
.add-member-bar {
  display: flex;
  align-items: stretch;
  gap: 8px;
  margin-bottom: 14px;
}
.add-member-bar input {
  flex: 1 1 220px;
  min-height: 36px;
  border: 1px solid var(--line-strong);
  border-radius: 9px;
  padding: 0 12px;
  background: var(--s2);
  color: var(--text);
  font: inherit;
  font-size: 13.5px;
}
.add-member-bar button { min-height: 36px; padding: 0 16px; border-radius: 9px; font-size: 13px; }
.roster-grid {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 10px;
  margin: 0;
  padding: 0;
  list-style: none;
}
.roster-item {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 10px;
  padding: 11px 13px;
  border: 1px solid var(--line);
  border-radius: 12px;
  background: color-mix(in srgb, var(--s2) 32%, var(--card));
  min-width: 0;
}
.roster-who { display: flex; align-items: center; gap: 10px; min-width: 0; }
.roster-info { min-width: 0; }
.roster-info strong { display: block; font-size: 14px; font-weight: 600; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.roster-link {
  display: inline-block;
  margin-top: 2px;
  padding: 0;
  min-height: 0;
  border: 0;
  background: transparent;
  color: var(--muted);
  font-size: 12px;
  font-weight: 450;
}
.roster-link.has-dev { color: var(--blue); }
.roster-link.has-dev:hover { text-decoration: underline; text-underline-offset: 2px; opacity: 1; }
.roster-grid .empty { grid-column: 1 / -1; }
.binding-list .empty { margin-top: 4px; }

/* Notice hint */
.inline-notice {
  margin: 0 0 12px;
  padding: 10px 13px;
  border-radius: 10px;
  background: var(--amber-s);
  color: var(--amber);
  font-size: 13px;
}

/* Floating feedback toast */
#feedback {
  --feedback-color: var(--green);
  position: fixed;
  z-index: 30;
  inset: auto 16px 20px;
  margin-inline: auto;
  width: fit-content;
  max-width: min(560px, calc(100% - 32px));
  display: flex;
  align-items: center;
  gap: 12px;
  padding: 9px 10px 9px 14px;
  border: 1px solid color-mix(in srgb, var(--feedback-color) 40%, var(--line));
  border-radius: 12px;
  background: color-mix(in srgb, var(--feedback-color) 11%, var(--card));
  box-shadow: 0 10px 30px rgba(0, 0, 0, .14);
  color: var(--text);
  font-size: 13.5px;
}
#feedback[data-error="true"] { --feedback-color: var(--red); }
#message { margin: 0; overflow-wrap: anywhere; }
#dismissFeedback { min-height: 28px; padding-inline: 8px; }

@media (max-width: 700px) {
  .roster-grid { grid-template-columns: minmax(0, 1fr); }
  .binding-row { grid-template-columns: minmax(0, 1fr) auto; gap: 6px 10px; }
  .binding-row .owner-cell { grid-column: 1; }
  .binding-row > .row-actions { grid-column: 2; grid-row: 1 / span 2; align-self: center; }
  .search-wrap, .search-input { width: 100%; }
  .card-controls { width: 100%; }
}
@media (max-width: 520px) {
  .topbar { min-height: 54px; padding-inline: 14px; }
  .brand-sep, .brand-sub { display: none; }
  .admin-page { padding: 18px 14px 84px; }
  .admin-card { padding: 16px; }
  .login-card { margin-top: 16px; padding: 22px 18px; }
  .ws-title { font-size: 20px; }
  .admin-toolbar { flex-direction: column; align-items: stretch; }
  .view-all-btn { align-self: flex-end; }
  .editor-bar { flex-direction: column; align-items: stretch; }
  .editor-bar .field { max-width: none; }
  .editor-bar .actions { justify-content: flex-end; }
}
</style>
</head>
<body>
<header class="topbar-wrap">
  <div class="topbar">
    <a class="brand" href="/">
      <img class="brand-icon" src="/favicon.ico" alt="" width="24" height="24">
      <span>Sentinel</span>
      <span class="brand-sep" aria-hidden="true">/</span>
      <span class="brand-sub">管理</span>
    </a>
    <div class="top-tools">
      <a class="status-link" href="/">返回状态页</a>
      <span class="tool-sep" aria-hidden="true"></span>
      <button type="button" class="icon-btn" id="modeBtn" aria-label="切换浅色或深色模式">
        <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.5" aria-hidden="true">
          <circle cx="8" cy="8" r="5.5"/>
          <path d="M8 2.5v11a5.5 5.5 0 0 0 0-11Z" fill="currentColor" stroke="none"/>
        </svg>
      </button>
      <button type="button" class="icon-btn" id="paletteBtn" aria-label="切换纸墨或幽影配色" aria-pressed="false">
        <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" aria-hidden="true">
          <path d="M3 4.5h10M3 8h10M3 11.5h10"/>
          <circle cx="5.5" cy="4.5" r="1.2" fill="currentColor"/>
          <circle cx="10.5" cy="8" r="1.2" fill="currentColor"/>
          <circle cx="6.5" cy="11.5" r="1.2" fill="currentColor"/>
        </svg>
      </button>
    </div>
  </div>
</header>
<main class="page admin-page">
  <div id="feedback" hidden>
    <p id="message" role="status"></p>
    <button id="dismissFeedback" class="dismiss-button" type="button" aria-label="关闭操作提示">关闭</button>
  </div>
  <form id="login" class="card login-card" aria-labelledby="loginTitle">
    <div class="login-badge" aria-hidden="true">
      <svg viewBox="0 0 20 20" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round">
        <rect x="4" y="9" width="12" height="8" rx="2"/>
        <path d="M7 9V6.5a3 3 0 0 1 6 0V9"/>
      </svg>
    </div>
    <h1 id="loginTitle" class="form-title">管理员登录</h1>
    <p class="admin-intro">输入 Sentinel 管理员密码以管理设备绑定、成员名单与归属记录。</p>
    <label class="field">管理员密码
      <span class="pwd-wrap">
        <input id="password" type="password" autocomplete="current-password" placeholder="输入管理员密码" required>
        <button type="button" id="togglePwd" class="pwd-toggle" aria-label="显示密码" aria-pressed="false">
          <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
            <path d="M1.5 8s2.4-4 6.5-4 6.5 4 6.5 4-2.4 4-6.5 4-6.5-4-6.5-4Z"/>
            <circle cx="8" cy="8" r="1.8"/>
          </svg>
        </button>
      </span>
    </label>
    <p id="loginError" class="login-error" role="alert" hidden></p>
    <button id="loginSubmit" class="login-submit" type="submit">登录管理</button>
  </form>
  <div id="admin" hidden>
    <div class="ws-head">
      <div>
        <h1 class="ws-title">设备与归属管理</h1>
        <p id="wsSummary" class="ws-sub">已连接本机管理接口</p>
      </div>
      <div class="ws-actions">
        <button id="refresh" type="button" class="secondary-button">刷新</button>
        <button id="logout" type="button" class="secondary-button">退出管理</button>
      </div>
    </div>
    <div id="attentionBar" class="attention-bar" hidden>
      <span class="attention-copy"><i class="attention-dot" aria-hidden="true"></i><span id="attentionText"></span></span>
      <div id="attentionLinks" class="attention-links"></div>
    </div>
    <div class="admin-toolbar">
      <nav id="tabNav" class="quick-jump" aria-label="管理页面分区">
        <a href="#pendingSection" data-tab="pendingSection">待绑定 <span id="cntPending" class="tab-count">0</span></a>
        <a href="#boundSection" data-tab="boundSection">已绑定 <span id="cntBound" class="tab-count">0</span></a>
        <a href="#rosterSection" data-tab="rosterSection">成员名单 <span id="cntRoster" class="tab-count">0</span></a>
        <a href="#historySection" data-tab="historySection">远控记录 <span id="cntHistory" class="tab-count">0</span></a>
        <a href="#computeSection" data-tab="computeSection">计算进程 <span id="cntCompute" class="tab-count">0</span></a>
      </nav>
      <button id="toggleAllViews" type="button" class="ghost-button view-all-btn" aria-pressed="false">全部展开</button>
    </div>

    <section id="pendingSection" class="card admin-card" aria-labelledby="bindTitle">
      <div class="card-top">
        <div>
          <h2 id="bindTitle" class="section-title" tabindex="-1">待绑定设备</h2>
          <p class="section-desc">近期已识别但尚未绑定成员的远控设备，绑定后下次连接将自动识别使用人。</p>
        </div>
      </div>
      <p id="noMembers" class="inline-notice" hidden>当前还没有成员名单，请先前往「成员名单」添加成员后再绑定设备。</p>
      <ul id="pending" class="binding-list"></ul>
      <form id="bind" class="binding-editor" aria-label="设备绑定" hidden>
        <div id="bindChips" class="editor-chips-wrap"></div>
        <div class="editor-bar">
          <label class="field">选择绑定成员 <select id="member" required></select></label>
          <div class="actions">
            <button id="cancel" type="button" class="dismiss-button">取消</button>
            <button id="save" type="submit" class="primary-sm" disabled>保存绑定</button>
          </div>
        </div>
      </form>
    </section>

    <section id="boundSection" class="card admin-card" aria-labelledby="bindingsTitle">
      <div class="card-top">
        <div>
          <h2 id="bindingsTitle" class="section-title" tabindex="-1">已绑定设备</h2>
          <p class="section-desc">按设备标识自动匹配成员，支持按成员筛选或解除绑定。</p>
        </div>
        <div class="card-controls">
          <span class="search-wrap">
            <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" aria-hidden="true">
              <circle cx="7" cy="7" r="4.5"/><path d="m10.5 10.5 3 3"/>
            </svg>
            <input id="boundSearch" class="search-input" type="search" aria-label="搜索已绑定设备或成员" placeholder="搜索设备 ID 或成员">
          </span>
        </div>
      </div>
      <div id="boundMemberChips" class="filter-strip" role="group" aria-label="按成员筛选已绑定设备"></div>
      <ul id="bindings" class="binding-list"></ul>
    </section>

    <section id="rosterSection" class="card admin-card" aria-labelledby="rosterTitle">
      <div class="card-top">
        <div>
          <h2 id="rosterTitle" class="section-title" tabindex="-1">成员名单</h2>
          <p class="section-desc">仅名单内的成员可用于设备绑定与任务归属确认。</p>
        </div>
      </div>
      <form id="addMember" class="add-member-bar">
        <input id="newMember" minlength="2" maxlength="30" aria-label="新成员姓名" placeholder="输入新成员姓名（2–30 个字符）" required>
        <button type="submit">添加成员</button>
      </form>
      <ul id="roster" class="roster-grid"></ul>
    </section>

    <section id="historySection" class="card admin-card" aria-labelledby="historyTitle">
      <div class="card-top">
        <div>
          <h2 id="historyTitle" class="section-title" tabindex="-1">最近 30 条远控记录</h2>
          <p class="section-desc">仅更新单条历史记录的归属，不影响设备绑定关系。</p>
        </div>
        <div class="card-controls">
          <div class="seg-filter" role="group" aria-label="筛选远控记录">
            <button type="button" id="histAllBtn" aria-pressed="true">全部</button>
            <button type="button" id="histPendingBtn" aria-pressed="false">仅待确认</button>
          </div>
          <span class="search-wrap">
            <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" aria-hidden="true">
              <circle cx="7" cy="7" r="4.5"/><path d="m10.5 10.5 3 3"/>
            </svg>
            <input id="histSearch" class="search-input" type="search" aria-label="搜索远控记录" placeholder="搜索成员、工具或时间">
          </span>
        </div>
      </div>
      <ul id="history" class="binding-list"></ul>
    </section>

    <section id="computeSection" class="card admin-card" aria-labelledby="computeTitle">
      <div class="card-top">
        <div>
          <h2 id="computeTitle" class="section-title" tabindex="-1">计算进程归属</h2>
          <p class="section-desc">确认或清除当前运行中计算进程的使用人归属。</p>
        </div>
        <div class="card-controls">
          <div class="seg-filter" role="group" aria-label="筛选计算进程">
            <button type="button" id="compAllBtn" aria-pressed="true">全部</button>
            <button type="button" id="compPendingBtn" aria-pressed="false">仅待确认</button>
          </div>
        </div>
      </div>
      <ul id="compute" class="binding-list"></ul>
    </section>
  </div>
  <footer class="foot">Sentinel · 公用机管理系统</footer>
</main>
<script nonce="{{{nonce}}}">
const get = id => document.getElementById(id);
const path = '/api/admin/devices/';
const root = document.documentElement;
const store = {
  get(key) { try { return localStorage.getItem(key); } catch { return null; } },
  set(key, value) { try { localStorage.setItem(key, value); } catch { /* Private browsing can block storage. */ } }
};
let mode = store.get('sentinel-theme') || 'system';
let palette = store.get('sentinel-palette') === 'wraith' ? 'wraith' : 'paper';
function applyAppearance() {
  if (mode === 'light' || mode === 'dark') root.dataset.theme = mode;
  else delete root.dataset.theme;
  if (palette === 'wraith') root.dataset.palette = palette;
  else delete root.dataset.palette;
  get('modeBtn').title = mode === 'dark' ? '当前为深色' : mode === 'light' ? '当前为浅色' : '当前跟随系统';
  get('paletteBtn').setAttribute('aria-pressed', String(palette === 'wraith'));
  get('paletteBtn').title = palette === 'wraith' ? '当前为幽影配色' : '当前为纸墨配色';
}
get('modeBtn').onclick = () => {
  mode = mode === 'system' ? (matchMedia('(prefers-color-scheme: dark)').matches ? 'light' : 'dark')
    : mode === 'light' ? 'dark' : 'system';
  store.set('sentinel-theme', mode);
  applyAppearance();
};
get('paletteBtn').onclick = () => {
  palette = palette === 'paper' ? 'wraith' : 'paper';
  store.set('sentinel-palette', palette);
  applyAppearance();
};
applyAppearance();

get('togglePwd').onclick = () => {
  const input = get('password');
  const show = input.type === 'password';
  input.type = show ? 'text' : 'password';
  get('togglePwd').setAttribute('aria-pressed', String(show));
  get('togglePwd').setAttribute('aria-label', show ? '隐藏密码' : '显示密码');
};

let toastTimer = 0;
function message(value, error = false) {
  clearTimeout(toastTimer);
  const feedback = get('feedback');
  feedback.dataset.error = String(error);
  feedback.hidden = !value;
  get('message').textContent = value;
  if (value && !error) toastTimer = setTimeout(() => { feedback.hidden = true; }, 3500);
}
get('dismissFeedback').onclick = () => message('');

const labels = { uuremote: 'UU远程', todesk: 'ToDesk', sunlogin: '向日葵' };
const label = device => (labels[device.tool] || device.tool) + ' · ' + device.id;
const deviceKey = device => device.tool.toLowerCase() + ':' + device.id.trim().toLowerCase();
const sections = ['pendingSection', 'boundSection', 'rosterSection', 'historySection', 'computeSection'];
const form = get('bind');
const member = get('member');

let token = '', selection = null, working = false;
let activeTab = 'pendingSection', showAllViews = false;
let latestData = null, latestMaintenance = null;
let lastCounts = { pending: 0, compute: 0, history: 0 };
let boundQuery = '', boundMemberFilter = '';
let histFilter = 'all', histQuery = '', compFilter = 'all';
let activeInlineEditor = null;

function fmtDuration(sec) {
  if (typeof sec !== 'number' || !Number.isFinite(sec) || sec <= 0) return '';
  const h = Math.floor(sec / 3600), m = Math.floor((sec % 3600) / 60), s = Math.floor(sec % 60);
  const pad = n => String(n).padStart(2, '0');
  return h > 0 ? pad(h) + ':' + pad(m) + ':' + pad(s) : m + ' 分钟';
}
function fmtTimeShort(str) {
  if (!str) return '';
  const m = String(str).match(/^(\d{4})-(\d{2}-\d{2})\s+(\d{2}:\d{2})/);
  return m ? m[2] + ' ' + m[3] : str;
}
function avatarText(name) {
  const clean = (name || '').trim();
  return clean ? clean.slice(0, 1) : '?';
}

function applyTabVisibility(focusHeading = false) {
  for (const id of sections) {
    get(id).hidden = !showAllViews && id !== activeTab;
  }
  let currentLink = null;
  for (const link of get('tabNav').querySelectorAll('a')) {
    const on = !showAllViews && link.dataset.tab === activeTab;
    if (on) {
      link.setAttribute('aria-current', 'page');
      currentLink = link;
    } else {
      link.removeAttribute('aria-current');
    }
  }
  currentLink?.scrollIntoView({ behavior: 'instant', block: 'nearest', inline: 'center' });
  const btn = get('toggleAllViews');
  btn.setAttribute('aria-pressed', String(showAllViews));
  btn.textContent = showAllViews ? '分页视图' : '全部展开';
  updateAttentionBar(lastCounts.pending, lastCounts.compute, lastCounts.history);
  if (focusHeading && !showAllViews) {
    get(activeTab)?.querySelector('h2')?.focus({ preventScroll: true });
  }
}

function switchTab(id, focusHeading = false) {
  if (!sections.includes(id)) return;
  closeInlineEditor();
  activeTab = id;
  if (showAllViews) {
    applyTabVisibility(false);
    get(id)?.scrollIntoView({ behavior: 'smooth', block: 'start' });
    return;
  }
  applyTabVisibility(focusHeading);
}

for (const link of get('tabNav').querySelectorAll('a')) {
  link.onclick = event => {
    event.preventDefault();
    switchTab(link.dataset.tab, true);
  };
}
get('toggleAllViews').onclick = () => {
  showAllViews = !showAllViews;
  applyTabVisibility(false);
};

function renderBindChips(members) {
  const wrap = get('bindChips');
  wrap.replaceChildren();
  if (!members.length) return;
  const lbl = document.createElement('span');
  lbl.className = 'editor-label';
  lbl.textContent = '快速选择';
  wrap.append(lbl);
  for (const name of members.slice(0, 14)) {
    const chip = document.createElement('button');
    chip.type = 'button';
    chip.className = 'member-chip';
    chip.textContent = name;
    chip.setAttribute('aria-pressed', String(member.value === name));
    chip.onclick = () => {
      member.value = name;
      syncBindChipSelection();
      updateSave();
    };
    wrap.append(chip);
  }
}
function syncBindChipSelection() {
  for (const chip of get('bindChips').querySelectorAll('.member-chip')) {
    chip.setAttribute('aria-pressed', String(chip.textContent === member.value));
  }
}

function updateSave() {
  const unchanged = member.value === selection?.device.member && selection?.device.note !== '登记时记住此设备';
  get('save').disabled = working || !member.value || unchanged;
}
function closeBinding(restoreFocus = false) {
  const opener = selection?.opener;
  selection = null;
  form.hidden = true;
  get('pending').after(form);
  if (opener) opener.hidden = false;
  if (restoreFocus) opener?.focus({ preventScroll: true });
}
function openBinding(device, opener) {
  if (working) return;
  closeBinding();
  closeInlineEditor();
  selection = { device, opener };
  opener.hidden = true;
  form.setAttribute('aria-label', '为 ' + label(device) + ' 选择成员');
  opener.closest('li').append(form);
  member.value = device.member || '';
  renderBindChips(latestData?.members || []);
  syncBindChipSelection();
  form.hidden = false;
  updateSave();
  member.focus({ preventScroll: true });
}
function closeInlineEditor(restoreFocus = false) {
  if (!activeInlineEditor) return;
  const { node, opener } = activeInlineEditor;
  activeInlineEditor = null;
  node.remove();
  if (opener) opener.hidden = false;
  if (restoreFocus) opener?.focus({ preventScroll: true });
}
document.addEventListener('keydown', event => {
  if (event.key !== 'Escape') return;
  if (!form.hidden) closeBinding(true);
  else if (activeInlineEditor) closeInlineEditor(true);
});

function setWorking(value) {
  working = value;
  for (const id of ['refresh', 'cancel', 'logout']) get(id).disabled = value;
  updateSave();
}
function lock() {
  token = '';
  latestData = null;
  latestMaintenance = null;
  closeBinding();
  closeInlineEditor();
  for (const id of ['pending', 'member', 'bindings', 'roster', 'history', 'compute', 'boundMemberChips', 'attentionLinks']) get(id).replaceChildren();
  get('attentionBar').hidden = true;
  get('newMember').value = '';
  get('password').value = '';
  get('admin').hidden = true;
  get('login').hidden = false;
  get('password').focus();
}
async function api(url, method = 'GET', body) {
  const response = await fetch(url, {
    method, cache: 'no-store',
    headers: { 'Content-Type': 'application/json', ...(token ? { Authorization: 'Bearer ' + token } : {}) },
    body: body == null ? undefined : JSON.stringify(body)
  });
  if (response.status === 401 && url !== '/api/auth') {
    lock();
    throw Error('登录状态已失效，请重新登录。');
  }
  if (!response.ok) {
    const data = await response.json().catch(() => ({}));
    throw Error(data.detail || '操作失败，请重试。');
  }
  return method === 'GET' || url === '/api/auth' ? response.json() : null;
}

function makePill(text, tone = '') {
  const span = document.createElement('span');
  span.className = tone ? 'pill ' + tone : 'pill';
  span.textContent = text;
  return span;
}
function actions(row) {
  const group = document.createElement('div');
  group.className = 'row-actions';
  row.append(group);
  return group;
}
function action(group, title, description, clicked, cls = 'secondary-button') {
  const button = document.createElement('button');
  button.type = 'button';
  button.className = cls;
  button.textContent = title;
  button.setAttribute('aria-label', description);
  button.onclick = () => clicked(button);
  group.append(button);
  return button;
}
function destructiveAction(group, title, confirmation, target, clicked) {
  const opener = action(group, title, title + ' ' + target, () => {
    if (working) return;
    opener.hidden = true;
    const cancel = action(group, '取消', '取消' + title + ' ' + target, () => {
      if (working) return;
      commit.remove();
      cancel.remove();
      opener.hidden = false;
      opener.focus({ preventScroll: true });
    }, 'ghost-button');
    const commit = action(group, confirmation, confirmation + ' ' + target, clicked, 'danger-button confirming');
    cancel.focus({ preventScroll: true });
  }, 'danger-button');
  return opener;
}
function showEmpty(list, text) {
  if (list.children.length) return;
  const empty = document.createElement('li');
  empty.className = 'empty';
  empty.textContent = text;
  list.append(empty);
}

function setCount(id, count, alert = false) {
  const el = get(id);
  el.textContent = String(count);
  el.classList.toggle('is-alert', alert && count > 0);
}

function renderPending(data) {
  const pending = get('pending');
  pending.replaceChildren();
  const canBind = data.members.length > 0;
  get('noMembers').hidden = canBind;
  const legacyBindings = new Map(data.bindings.filter(b => b.note === '登记时记住此设备').map(b => [deviceKey(b), b]));
  const boundKeys = new Set(data.bindings.filter(b => b.note !== '登记时记住此设备').map(deviceKey));
  let count = 0;
  for (const device of data.observations) {
    if (boundKeys.has(deviceKey(device))) continue;
    count++;
    const legacy = legacyBindings.get(deviceKey(device));
    const entry = legacy ? { ...device, member: legacy.member, note: legacy.note } : device;
    const tool = labels[entry.tool] || entry.tool;
    const row = document.createElement('li');
    row.className = 'binding-row pending-row';
    const main = document.createElement('div');
    main.className = 'row-main';
    const titleLine = document.createElement('div');
    titleLine.className = 'row-title-line';
    const idEl = document.createElement('strong');
    idEl.className = 'numbers';
    idEl.textContent = entry.id;
    titleLine.append(idEl, makePill(tool, 'is-blue'));
    if (legacy) titleLine.append(makePill('原备注 ' + legacy.member));
    const meta = document.createElement('div');
    meta.className = 'row-meta';
    meta.textContent = entry.time ? '最近会话 ' + fmtTimeShort(entry.time) : '近期已观察到此设备';
    main.append(titleLine, meta);

    const statusCol = document.createElement('div');
    statusCol.className = 'owner-cell';
    statusCol.append(makePill(legacy ? '待复核' : '待绑定', 'is-amber'));

    row.append(main, statusCol);
    const bind = action(actions(row), legacy ? '复核绑定' : '绑定成员', '绑定 ' + label(entry), button => openBinding(entry, button), 'primary-sm');
    bind.disabled = !canBind;
    pending.append(row);
  }
  showEmpty(pending, '近期没有待绑定设备。新设备连入后会自动出现在这里。');
  return count;
}

function renderBound(data) {
  const bindings = get('bindings');
  const chips = get('boundMemberChips');
  bindings.replaceChildren();
  chips.replaceChildren();
  const canBind = data.members.length > 0;
  const observedKeys = new Set(data.observations.map(deviceKey));

  // Member filter chips
  const counts = new Map();
  for (const b of data.bindings) counts.set(b.member, (counts.get(b.member) || 0) + 1);
  if (boundMemberFilter && !counts.has(boundMemberFilter)) boundMemberFilter = '';
  if (counts.size > 1) {
    const allChip = document.createElement('button');
    allChip.type = 'button';
    allChip.className = 'filter-chip';
    allChip.textContent = '全部 ' + data.bindings.length;
    allChip.setAttribute('aria-pressed', String(!boundMemberFilter));
    allChip.onclick = () => { boundMemberFilter = ''; renderBound(data); };
    chips.append(allChip);
    for (const [name, cnt] of counts.entries()) {
      const chip = document.createElement('button');
      chip.type = 'button';
      chip.className = 'filter-chip';
      chip.textContent = name + ' ' + cnt;
      chip.setAttribute('aria-pressed', String(boundMemberFilter === name));
      chip.onclick = () => { boundMemberFilter = boundMemberFilter === name ? '' : name; renderBound(data); };
      chips.append(chip);
    }
  }

  const q = boundQuery.trim().toLowerCase();
  const filtered = data.bindings.filter(b => {
    if (boundMemberFilter && b.member !== boundMemberFilter) return false;
    if (!q) return true;
    const tool = (labels[b.tool] || b.tool).toLowerCase();
    return b.id.toLowerCase().includes(q) || (b.member || '').toLowerCase().includes(q) || tool.includes(q);
  });

  for (const binding of filtered) {
    const row = document.createElement('li');
    row.className = 'binding-row';
    const main = document.createElement('div');
    main.className = 'row-main';
    const titleLine = document.createElement('div');
    titleLine.className = 'row-title-line';
    const idEl = document.createElement('strong');
    idEl.className = 'numbers';
    idEl.textContent = binding.id;
    titleLine.append(idEl, makePill(labels[binding.tool] || binding.tool, 'is-blue'));
    if (binding.note === '登记时记住此设备' || binding.id.startsWith('name:')) {
      titleLine.append(makePill('待复核', 'is-amber'));
    }
    main.append(titleLine);

    const owner = document.createElement('div');
    owner.className = 'owner-cell';
    const av = document.createElement('span');
    av.className = 'avatar';
    av.textContent = avatarText(binding.member);
    const name = document.createElement('span');
    name.className = 'owner-name';
    name.textContent = binding.member;
    owner.append(av, name);

    row.append(main, owner);
    const group = actions(row);
    if (canBind && observedKeys.has(deviceKey(binding))) {
      action(group, '更改', '更改 ' + label(binding) + ' 的成员', button => openBinding(binding, button));
    }
    destructiveAction(group, '解除绑定', '确认解除', label(binding),
      button => change({ tool: binding.tool, id: binding.id, remove: true }, '已解除绑定。', button));
    bindings.append(row);
  }
  showEmpty(bindings, data.bindings.length ? '没有匹配筛选条件的已绑定设备。' : '暂无已绑定设备。');
}

function renderRoster(data) {
  const roster = get('roster');
  roster.replaceChildren();
  const deviceCounts = new Map();
  for (const b of data.bindings) deviceCounts.set(b.member, (deviceCounts.get(b.member) || 0) + 1);
  for (const name of data.members) {
    const item = document.createElement('li');
    item.className = 'roster-item';
    const who = document.createElement('div');
    who.className = 'roster-who';
    const av = document.createElement('span');
    av.className = 'avatar';
    av.textContent = avatarText(name);
    const info = document.createElement('div');
    info.className = 'roster-info';
    const strong = document.createElement('strong');
    strong.textContent = name;
    const count = deviceCounts.get(name) || 0;
    const sub = document.createElement('button');
    sub.type = 'button';
    sub.className = count > 0 ? 'roster-link has-dev' : 'roster-link';
    sub.textContent = count > 0 ? '已绑定 ' + count + ' 台设备' : '未绑定设备';
    sub.disabled = count === 0;
    if (count > 0) {
      sub.onclick = () => {
        boundMemberFilter = name;
        boundQuery = '';
        get('boundSearch').value = '';
        renderBound(data);
        switchTab('boundSection', true);
      };
    }
    info.append(strong, sub);
    who.append(av, info);
    item.append(who);
    destructiveAction(actions(item), '移除', '确认移除', name,
      button => change({ name, add: false }, '已移除成员。', button, 'members'));
    roster.append(item);
  }
  showEmpty(roster, '暂无成员，请在上方输入姓名添加。');
}

function openOwnerEditor(row, opener, currentOwner, detail, members, endpoint, identity) {
  if (working) return;
  closeBinding();
  closeInlineEditor();
  opener.hidden = true;

  const box = document.createElement('form');
  box.className = 'inline-editor';
  box.setAttribute('aria-label', '为 ' + detail + ' 选择使用人');

  const select = document.createElement('select');
  select.setAttribute('aria-label', '为 ' + detail + ' 选择使用人');
  select.add(new Option('请选择成员', ''));
  for (const name of members) select.add(new Option(name, name));
  select.value = members.includes(currentOwner) ? currentOwner : '';

  const chipsWrap = document.createElement('div');
  chipsWrap.className = 'editor-chips-wrap';
  const lbl = document.createElement('span');
  lbl.className = 'editor-label';
  lbl.textContent = '选择成员';
  chipsWrap.append(lbl);
  const chipButtons = [];
  for (const name of members.slice(0, 14)) {
    const chip = document.createElement('button');
    chip.type = 'button';
    chip.className = 'member-chip';
    chip.textContent = name;
    chip.setAttribute('aria-pressed', String(select.value === name));
    chip.onclick = () => {
      select.value = name;
      syncEditor();
    };
    chipButtons.push(chip);
    chipsWrap.append(chip);
  }

  const bar = document.createElement('div');
  bar.className = 'editor-bar';
  const field = document.createElement('label');
  field.className = 'field';
  field.textContent = '使用人';
  field.append(select);

  const act = document.createElement('div');
  act.className = 'actions';
  const cancelBtn = document.createElement('button');
  cancelBtn.type = 'button';
  cancelBtn.className = 'dismiss-button';
  cancelBtn.textContent = '取消';
  cancelBtn.onclick = () => closeInlineEditor(true);

  const saveBtn = document.createElement('button');
  saveBtn.type = 'submit';
  saveBtn.className = 'primary-sm';
  saveBtn.textContent = '保存归属';
  act.append(cancelBtn, saveBtn);
  bar.append(field, act);
  if (members.length > 0) box.append(chipsWrap);
  box.append(bar);

  function syncEditor() {
    for (const chip of chipButtons) chip.setAttribute('aria-pressed', String(chip.textContent === select.value));
    saveBtn.disabled = working || !select.value || select.value === currentOwner;
  }
  select.onchange = syncEditor;
  syncEditor();

  box.onsubmit = async event => {
    event.preventDefault();
    if (!select.value) return;
    await change({ ...identity, member: select.value, clear: false }, '已保存使用人。', saveBtn, endpoint);
  };

  row.append(box);
  activeInlineEditor = { node: box, opener };
  select.focus({ preventScroll: true });
}

function renderHistory(members, items) {
  const list = get('history');
  list.replaceChildren();
  const q = histQuery.trim().toLowerCase();
  const filtered = items.filter(item => {
    if (histFilter === 'pending' && item.owner) return false;
    if (!q) return true;
    const text = ((item.owner || '待确认') + ' ' + (item.tool || '') + ' ' + (item.time || '')).toLowerCase();
    return text.includes(q);
  });

  for (const item of filtered) {
    const row = document.createElement('li');
    row.className = 'binding-row';
    const detail = (item.tool || '远控') + ' · ' + item.time;
    const main = document.createElement('div');
    main.className = 'row-main';
    const titleLine = document.createElement('div');
    titleLine.className = 'row-title-line';
    const timeEl = document.createElement('strong');
    timeEl.className = 'numbers';
    timeEl.textContent = fmtTimeShort(item.time);
    titleLine.append(timeEl);
    if (item.tool) titleLine.append(makePill(item.tool, 'is-blue'));
    const dur = fmtDuration(item.duration);
    if (dur) {
      const durPill = makePill(dur);
      durPill.classList.add('numbers');
      titleLine.append(durPill);
    }
    const meta = document.createElement('div');
    meta.className = 'row-meta';
    meta.textContent = item.end ? '结束 ' + fmtTimeShort(item.end) : '记录 #' + item.id;
    main.append(titleLine, meta);

    const ownerCol = document.createElement('div');
    ownerCol.className = 'owner-cell';
    if (item.owner) {
      const av = document.createElement('span');
      av.className = 'avatar';
      av.textContent = avatarText(item.owner);
      const nm = document.createElement('span');
      nm.className = 'owner-name';
      nm.textContent = item.owner;
      ownerCol.append(av, nm);
    } else {
      ownerCol.append(makePill('待确认', 'is-amber'));
    }

    row.append(main, ownerCol);
    const group = actions(row);
    const editBtn = action(
      group,
      item.owner ? '更正' : '确认归属',
      '为 ' + detail + ' 设置使用人',
      button => openOwnerEditor(row, button, item.owner || '', detail, members, 'history/operator', { id: item.id }),
      item.owner ? 'secondary-button' : 'primary-sm'
    );
    editBtn.disabled = members.length === 0;
    list.append(row);
  }
  showEmpty(list, items.length ? '没有符合条件的远控记录。' : '暂无已结束的远控记录。');
}

function renderCompute(members, items) {
  const list = get('compute');
  list.replaceChildren();
  const filtered = items.filter(item => compFilter !== 'pending' || !item.owner);

  for (const item of filtered) {
    const row = document.createElement('li');
    row.className = 'binding-row';
    const detail = item.name + ' · PID ' + item.pid;
    const main = document.createElement('div');
    main.className = 'row-main';
    const titleLine = document.createElement('div');
    titleLine.className = 'row-title-line';
    const nameEl = document.createElement('strong');
    nameEl.textContent = item.name;
    titleLine.append(nameEl);
    if (item.editor) titleLine.append(makePill(item.editor, 'is-blue'));
    if (item.conda) titleLine.append(makePill('Conda · ' + item.conda));
    const meta = document.createElement('div');
    meta.className = 'row-meta numbers';
    const parts = ['PID ' + item.pid];
    const dur = fmtDuration(item.elapsed);
    if (dur) parts.push('已运行 ' + dur);
    meta.textContent = parts.join(' · ');
    main.append(titleLine, meta);

    const ownerCol = document.createElement('div');
    ownerCol.className = 'owner-cell';
    if (item.owner) {
      const av = document.createElement('span');
      av.className = 'avatar';
      av.textContent = avatarText(item.owner);
      const nm = document.createElement('span');
      nm.className = 'owner-name';
      nm.textContent = item.owner;
      ownerCol.append(av, nm);
    } else {
      ownerCol.append(makePill('待确认', 'is-amber'));
    }

    row.append(main, ownerCol);
    const group = actions(row);
    const editBtn = action(
      group,
      item.owner ? '更改' : '确认归属',
      '为 ' + detail + ' 设置使用人',
      button => openOwnerEditor(row, button, item.owner || '', detail, members, 'compute/owner', { pid: item.pid, start: item.start }),
      item.owner ? 'secondary-button' : 'primary-sm'
    );
    editBtn.disabled = members.length === 0;
    if (item.owner) {
      destructiveAction(group, '清除', '确认清除', detail,
        button => change({ pid: item.pid, start: item.start, clear: true }, '已清除使用人。', button, 'compute/owner'));
    }
    list.append(row);
  }
  showEmpty(list, items.length ? '当前所有计算进程均已确认归属。' : '当前没有运行中的计算进程。');
}

function updateAttentionBar(pendingCount, unconfirmedCompute, unconfirmedHistory) {
  const bar = get('attentionBar');
  const links = get('attentionLinks');
  links.replaceChildren();
  const notes = [];
  const addJump = (text, tab, prepare) => {
    const b = document.createElement('button');
    b.type = 'button';
    b.className = 'attention-btn';
    b.textContent = text;
    b.onclick = () => { if (prepare) prepare(); switchTab(tab, true); };
    links.append(b);
  };
  if (pendingCount > 0) {
    notes.push(pendingCount + ' 台设备待绑定');
    if (activeTab !== 'pendingSection') addJump('去绑定设备', 'pendingSection');
  }
  if (unconfirmedCompute > 0) {
    notes.push(unconfirmedCompute + ' 个计算进程待确认');
    if (activeTab !== 'computeSection') addJump('去确认进程', 'computeSection', () => { compFilter = 'pending'; syncFilterButtons(); if (latestData && latestMaintenance) renderCompute(latestData.members, latestMaintenance.processes); });
  }
  if (unconfirmedHistory > 0) {
    notes.push(unconfirmedHistory + ' 条远控记录待确认');
    if (activeTab !== 'historySection') addJump('去核对记录', 'historySection', () => { histFilter = 'pending'; syncFilterButtons(); if (latestData && latestMaintenance) renderHistory(latestData.members, latestMaintenance.history); });
  }
  bar.hidden = notes.length === 0;
  get('attentionText').textContent = '待处理：' + notes.join(' · ');
}

function syncFilterButtons() {
  get('histAllBtn').setAttribute('aria-pressed', String(histFilter === 'all'));
  get('histPendingBtn').setAttribute('aria-pressed', String(histFilter === 'pending'));
  get('compAllBtn').setAttribute('aria-pressed', String(compFilter === 'all'));
  get('compPendingBtn').setAttribute('aria-pressed', String(compFilter === 'pending'));
}

async function load(pickDefaultTab = false) {
  const scrollY = window.scrollY;
  const [data, maintenance] = await Promise.all([api(path), api(path + 'maintenance')]);
  if (!token) return;
  latestData = data;
  latestMaintenance = maintenance;
  closeBinding();
  closeInlineEditor();

  member.replaceChildren(new Option('请选择成员', ''));
  data.members.forEach(name => member.add(new Option(name, name)));

  const pendingCount = renderPending(data);
  renderBound(data);
  renderRoster(data);
  renderHistory(data.members, maintenance.history);
  renderCompute(data.members, maintenance.processes);

  const unconfirmedHistory = maintenance.history.filter(x => !x.owner).length;
  const unconfirmedCompute = maintenance.processes.filter(x => !x.owner).length;
  lastCounts = { pending: pendingCount, compute: unconfirmedCompute, history: unconfirmedHistory };
  setCount('cntPending', pendingCount, true);
  setCount('cntBound', data.bindings.length, false);
  setCount('cntRoster', data.members.length, false);
  setCount('cntHistory', maintenance.history.length, unconfirmedHistory > 0);
  setCount('cntCompute', maintenance.processes.length, unconfirmedCompute > 0);

  const now = new Date();
  const clock = [now.getHours(), now.getMinutes(), now.getSeconds()].map(n => String(n).padStart(2, '0')).join(':');
  get('wsSummary').textContent = data.members.length + ' 位成员 · ' + data.bindings.length + ' 台已绑定 · ' + clock + ' 更新';

  if (pickDefaultTab) {
    activeTab = pendingCount > 0 ? 'pendingSection'
      : unconfirmedCompute > 0 ? 'computeSection'
      : data.bindings.length > 0 ? 'boundSection'
      : 'pendingSection';
  }
  applyTabVisibility(false);
  if (!pickDefaultTab) window.scrollTo(0, scrollY);
}

get('boundSearch').oninput = e => { boundQuery = e.target.value; if (latestData) renderBound(latestData); };
get('histSearch').oninput = e => { histQuery = e.target.value; if (latestData && latestMaintenance) renderHistory(latestData.members, latestMaintenance.history); };
get('histAllBtn').onclick = () => { histFilter = 'all'; syncFilterButtons(); if (latestData && latestMaintenance) renderHistory(latestData.members, latestMaintenance.history); };
get('histPendingBtn').onclick = () => { histFilter = 'pending'; syncFilterButtons(); if (latestData && latestMaintenance) renderHistory(latestData.members, latestMaintenance.history); };
get('compAllBtn').onclick = () => { compFilter = 'all'; syncFilterButtons(); if (latestData && latestMaintenance) renderCompute(latestData.members, latestMaintenance.processes); };
get('compPendingBtn').onclick = () => { compFilter = 'pending'; syncFilterButtons(); if (latestData && latestMaintenance) renderCompute(latestData.members, latestMaintenance.processes); };

get('addMember').onsubmit = async event => {
  event.preventDefault();
  const input = get('newMember');
  if (await change({ name: input.value, add: true }, '已添加成员。', event.submitter, 'members'))
    input.value = '';
};

async function change(payload, success, button, endpoint = '') {
  if (working) return false;
  setWorking(true);
  if (button) button.disabled = true;
  const heading = button?.closest('section')?.querySelector('h2');
  try {
    await api(path + endpoint, 'POST', payload);
    closeBinding();
    closeInlineEditor();
    message(success);
    try {
      await load(false);
      if (token && (!button?.isConnected || button === get('save'))) heading?.focus({ preventScroll: true });
    }
    catch (error) { message(success + '列表刷新失败：' + error.message, true); }
    return true;
  } catch (error) {
    message(error.message, true);
    return false;
  }
  finally {
    if (button && button !== get('save')) button.disabled = false;
    setWorking(false);
  }
}

get('login').onsubmit = async event => {
  event.preventDefault();
  const button = get('loginSubmit');
  const errEl = get('loginError');
  errEl.hidden = true;
  button.disabled = true;
  button.textContent = '登录中…';
  const password = get('password').value;
  get('password').value = '';
  try {
    token = (await api('/api/auth', 'POST', { password })).token;
    await load(true);
    get('admin').hidden = false;
    get('login').hidden = true;
    message('');
    get(activeTab)?.querySelector('h2')?.focus({ preventScroll: true });
  } catch (error) {
    lock();
    errEl.textContent = error.message;
    errEl.hidden = false;
  }
  finally {
    button.disabled = false;
    button.textContent = '登录管理';
  }
};

member.onchange = () => { syncBindChipSelection(); updateSave(); };
get('cancel').onclick = () => closeBinding(true);
form.onsubmit = event => {
  event.preventDefault();
  if (!selection || get('save').disabled) return;
  const { tool, id } = selection.device;
  change({ tool, id, member: member.value }, '已保存绑定。', get('save'));
};
get('refresh').onclick = async () => {
  setWorking(true);
  try { await load(false); message('已刷新。'); }
  catch (error) { message(error.message, true); }
  finally { setWorking(false); }
};
get('logout').onclick = async () => {
  try { await api(path + 'session', 'DELETE'); message('已退出管理。'); }
  catch (error) { message(error.message, true); }
  finally { lock(); }
};
</script>
</body>
</html>
""";
}
