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
                    .Select(session => new { id = session.Id, time = session.StartTime, tool = session.RemoteType, owner = session.OperatorName }),
                processes = processes.Where(process => process.StartTimeUtcTicks.HasValue)
                    .Select(process => new
                    {
                        pid = process.Pid,
                        start = process.StartTimeUtcTicks!.Value.ToString(CultureInfo.InvariantCulture),
                        name = process.ScriptName ?? (process.ModuleName is { } module ? $"-m {module}" : process.Name),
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
<title>管理员登录 · 设备绑定 · Sentinel</title>
<style nonce="{{{nonce}}}">
{{{WebStatusPageEndpoints.SharedPageStyles}}}
body { min-height: 100vh; padding: 0; }
.admin-page { width: min(896px, 100%); padding: 20px 20px 80px; }
.topbar-wrap {
  position: sticky;
  top: 0;
  z-index: 20;
  background: color-mix(in srgb, var(--bg) 82%, transparent);
  backdrop-filter: blur(18px) saturate(180%);
  border-bottom: 1px solid var(--line);
}
.topbar { width: min(896px, 100%); margin: 0 auto; padding: 0 20px; min-height: 60px; display: flex; justify-content: space-between; align-items: center; gap: 8px; }
.brand, .top-tools { display: flex; align-items: center; gap: 8px; }
.brand { font-weight: 600; }
.brand-mark { width: 24px; height: 24px; display: grid; place-items: center; border: 1px solid var(--line); border-radius: 7px; background: var(--card); }
.brand-mark svg, .icon-btn svg { width: 15px; height: 15px; }
.icon-btn { display: grid; place-items: center; width: 32px; min-height: 32px; padding: 0; border: 1px solid transparent; border-radius: 8px; background: transparent; color: var(--text2); }
.icon-btn:hover, .icon-btn[aria-pressed="true"] { border-color: var(--line); background: var(--s2); color: var(--text); }
.status-link { color: var(--text2); text-decoration: none; font-size: 13px; white-space: nowrap; }
.status-link:hover { color: var(--text); text-decoration: underline; text-underline-offset: 3px; }
.section-title { margin: 0 0 6px; font-size: 17px; }
.form-title { margin: 0 0 8px; font-size: 25px; letter-spacing: -.5px; }
.admin-intro { margin: 0 0 20px; color: var(--text2); line-height: 1.55; }
.login-card { max-width: 420px; margin: 20px auto 16px; }
.section-head, .admin-toolbar, .quick-jump { display: flex; align-items: center; flex-wrap: wrap; gap: 8px 12px; }
.section-head { justify-content: space-between; align-items: end; }
.admin-toolbar { justify-content: space-between; margin-bottom: 16px; }
.admin-toolbar .row-actions { margin-left: auto; }
.quick-jump { gap: 6px; }
.quick-jump a { padding: 5px 10px; border: 1px solid var(--line-strong); border-radius: 999px; color: var(--text2); text-decoration: none; font-size: 12px; }
.quick-jump a:hover { background: var(--s2); color: var(--text); }
#admin section { scroll-margin-top: 74px; }
.field { gap: 6px; min-width: 0; }
.field select { padding-right: 28px; }
.actions { display: flex; justify-content: flex-end; gap: 8px; margin-top: 16px; }
.secondary-button, .danger-button { min-height: 34px; padding: 0 12px; border: 1px solid var(--line-strong); border-radius: 8px; background: var(--s2); color: var(--text); font-size: 13px; }
.danger-button { border-color: color-mix(in srgb, var(--red) 42%, var(--line)); background: var(--red-s); color: var(--red); }
.danger-button.confirming { background: color-mix(in srgb, var(--red) 24%, var(--card)); }
.dismiss-button { background: transparent; color: var(--text2); font-size: 13px; }
#feedback {
  --feedback-color: var(--green);
  position: fixed;
  z-index: 21;
  inset: auto 16px 16px;
  margin-inline: auto;
  width: fit-content;
  max-width: min(560px, calc(100% - 32px));
  display: flex;
  align-items: center;
  gap: 12px;
  padding: 8px 10px 8px 14px;
  border: 1px solid color-mix(in srgb, var(--feedback-color) 40%, var(--line));
  border-radius: 12px;
  background: color-mix(in srgb, var(--feedback-color) 10%, var(--card));
  box-shadow: var(--shadow);
  color: var(--text);
}
#feedback[data-error="true"] { --feedback-color: var(--red); }
#message { margin: 0; overflow-wrap: anywhere; }
#dismissFeedback { min-height: 30px; padding-inline: 8px; }
.binding-list { margin: 10px 0 0; padding: 0; list-style: none; }
.binding-row { display: grid; grid-template-columns: minmax(0, 3fr) minmax(0, 2fr) auto; gap: 12px; align-items: center; padding: 12px 0; border-top: 1px solid var(--line); overflow-wrap: anywhere; }
.binding-row:last-child { padding-bottom: 0; }
.binding-row strong { font-weight: 600; }
.row-actions { display: flex; justify-content: end; flex-wrap: wrap; gap: 8px; }
.binding-row > .row-actions { grid-column: 3; }
.row-actions select { max-width: 170px; min-height: 34px; border: 1px solid var(--line-strong); border-radius: 8px; padding: 0 8px; background: var(--s2); color: var(--text); font: inherit; }
.binding-editor { grid-column: 1 / -1; display: grid; grid-template-columns: minmax(0, 1fr) auto; align-items: end; gap: 12px; margin-top: 2px; }
.binding-editor .actions { margin: 0; }
.binding-list .empty { margin-top: 14px; }
@media (max-width: 520px) {
  .topbar { min-height: 54px; padding-inline: 12px; }
  .admin-page { padding: 16px 12px 80px; }
  #admin section { scroll-margin-top: 66px; }
  .login-card { margin-top: 8px; }
  .binding-editor { grid-template-columns: minmax(0, 1fr); }
  .form-title { font-size: 22px; }
  .binding-row { grid-template-columns: minmax(0, 1fr) auto; gap: 6px 10px; }
  .binding-row > .row-actions { grid-column: 2; grid-row: 1 / span 2; }
}
</style>
</head>
<body>
<header class="topbar-wrap">
  <div class="topbar">
    <div class="brand">
      <span class="brand-mark" aria-hidden="true">
        <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round">
          <rect x="2" y="2.5" width="12" height="8.5" rx="2"/>
          <path d="M8 11v2.5M5.5 13.5h5"/>
        </svg>
      </span>
      <span>Sentinel</span>
    </div>
    <div class="top-tools">
      <a class="status-link" href="/">返回状态页</a>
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
    <h1 id="loginTitle" class="form-title">管理员登录</h1>
    <p class="admin-intro">使用 Sentinel 管理员密码登录。</p>
    <label class="field">管理员密码
      <input id="password" type="password" autocomplete="current-password" required>
    </label>
    <div class="actions"><button type="submit">登录</button></div>
  </form>
  <div id="admin" hidden>
    <div class="admin-toolbar">
      <nav class="quick-jump" aria-label="管理页面分区">
        <a href="#pendingSection">待绑定</a>
        <a href="#boundSection">已绑定</a>
        <a href="#rosterSection">成员名单</a>
        <a href="#historySection">远控记录</a>
        <a href="#computeSection">计算进程</a>
      </nav>
      <div class="row-actions">
        <button id="refresh" type="button" class="secondary-button">刷新</button>
        <button id="logout" type="button" class="secondary-button">退出管理</button>
      </div>
    </div>
    <section id="pendingSection" class="card" aria-labelledby="bindTitle">
      <h2 id="bindTitle" class="section-title" tabindex="-1">待绑定设备</h2>
      <p id="noMembers" class="meta" hidden>请先在下方的成员名单中添加成员。</p>
      <ul id="pending" class="binding-list"></ul>
      <form id="bind" class="binding-editor" aria-label="设备绑定" hidden>
        <label class="field">成员 <select id="member" required></select></label>
        <div class="actions">
          <button id="cancel" type="button" class="dismiss-button">取消</button>
          <button id="save" type="submit" disabled>保存绑定</button>
        </div>
      </form>
    </section>
    <section id="boundSection" class="card" aria-labelledby="bindingsTitle">
      <h2 id="bindingsTitle" class="section-title" tabindex="-1">已绑定设备</h2>
      <ul id="bindings" class="binding-list"></ul>
    </section>
    <section id="rosterSection" class="card" aria-labelledby="rosterTitle">
      <h2 id="rosterTitle" class="section-title" tabindex="-1">成员名单</h2>
      <form id="addMember" class="section-head">
        <label class="field">新成员 <input id="newMember" minlength="2" maxlength="30" required></label>
        <button type="submit">添加成员</button>
      </form>
      <ul id="roster" class="binding-list"></ul>
    </section>
    <section id="historySection" class="card" aria-labelledby="historyTitle">
      <h2 id="historyTitle" class="section-title" tabindex="-1">最近 30 条远控记录</h2>
      <ul id="history" class="binding-list"></ul>
    </section>
    <section id="computeSection" class="card" aria-labelledby="computeTitle">
      <h2 id="computeTitle" class="section-title" tabindex="-1">计算进程归属</h2>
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
get('dismissFeedback').onclick = () => message('');
const labels = { uuremote: 'UU远程', todesk: 'ToDesk', sunlogin: '向日葵' };
const label = device => (labels[device.tool] || device.tool) + ' · ' + device.id;
const deviceKey = device => device.tool.toLowerCase() + ':' + device.id.trim().toLowerCase();
const form = get('bind');
const member = get('member');
function message(value, error = false) {
  const feedback = get('feedback');
  feedback.dataset.error = String(error);
  feedback.hidden = !value;
  get('message').textContent = value;
}
let token = '', selection = null, working = false;
function updateSave() {
  const unchanged = member.value === selection?.device.member && selection?.device.note !== '登记时记住此设备';
  get('save').disabled = working || !member.value || unchanged;
}
function closeBinding(restoreFocus = false) {
  const opener = selection?.opener;
  selection = null;
  form.hidden = true;
  get('pending').after(form);
  if (restoreFocus) opener?.focus();
}
function openBinding(device, opener) {
  if (working) return;
  selection = { device, opener };
  form.setAttribute('aria-label', '为 ' + label(device) + ' 选择成员');
  opener.closest('li').append(form);
  member.value = device.member || '';
  form.hidden = false;
  updateSave();
  member.focus();
}
function setWorking(value) {
  working = value;
  for (const id of ['refresh', 'cancel', 'logout']) get(id).disabled = value;
  updateSave();
}
function lock() {
  token = '';
  closeBinding();
  for (const id of ['pending', 'member', 'bindings', 'roster', 'history', 'compute']) get(id).replaceChildren();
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
    throw Error('请重新登录。');
  }
  if (!response.ok) {
    const data = await response.json().catch(() => ({}));
    throw Error(data.detail || '操作失败，请重试。');
  }
  return method === 'GET' || url === '/api/auth' ? response.json() : null;
}
function deviceRow(list, entry, summary) {
    const row = document.createElement('li');
    const device = document.createElement('div'), id = document.createElement('strong'), tool = document.createElement('span');
    row.className = 'binding-row';
    id.className = 'numbers';
    id.textContent = entry.id;
    tool.className = 'meta';
    tool.textContent = summary;
    device.append(id, tool);
    row.append(device);
    list.append(row);
    return row;
}
function actions(row) {
  const group = document.createElement('div');
  group.className = 'row-actions';
  row.append(group);
  return group;
}
function action(group, title, description, clicked) {
  const button = document.createElement('button');
  button.type = 'button';
  button.className = 'secondary-button';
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
    const commit = action(group, confirmation, confirmation + ' ' + target, clicked);
    commit.classList.add('danger-button', 'confirming');
    const cancel = action(group, '取消', '取消' + title + ' ' + target, () => {
      if (working) return;
      commit.remove();
      cancel.remove();
      opener.hidden = false;
      opener.focus({ preventScroll: true });
    });
    cancel.focus({ preventScroll: true });
  });
  opener.classList.add('danger-button');
}
function showEmpty(list, text) {
  if (list.children.length) return;
  const empty = document.createElement('li');
  empty.className = 'empty';
  empty.textContent = text;
  list.append(empty);
}
async function load() {
  const [data, maintenance] = await Promise.all([api(path), api(path + 'maintenance')]);
  if (!token) return;
  closeBinding();
  member.replaceChildren(new Option('请选择成员', ''));
  data.members.forEach(name => member.add(new Option(name, name)));
  const canBind = data.members.length > 0;
  get('noMembers').hidden = canBind;

  const pending = get('pending'), bindings = get('bindings');
  pending.replaceChildren();
  bindings.replaceChildren();
  const legacyBindings = new Map(data.bindings.filter(b => b.note === '登记时记住此设备').map(b => [deviceKey(b), b]));
  const boundKeys = new Set(data.bindings.filter(b => b.note !== '登记时记住此设备').map(deviceKey));
  const observedKeys = new Set(data.observations.map(deviceKey));
  for (const device of data.observations) {
    if (boundKeys.has(deviceKey(device))) continue;
    const legacy = legacyBindings.get(deviceKey(device));
    const entry = legacy ? { ...device, member: legacy.member, note: legacy.note } : device;
    const tool = labels[entry.tool] || entry.tool;
    const meta = (entry.time ? tool + ' · 最近会话 ' + entry.time : tool) + (legacy ? ' · 原备注 ' + legacy.member + '（待复核）' : '');
    const row = deviceRow(pending, entry, meta);
    row.classList.add('pending-row');
    const bind = action(actions(row), legacy ? '复核绑定' : '绑定', '绑定 ' + label(entry), button => openBinding(entry, button));
    bind.disabled = !canBind;
  }
  showEmpty(pending, '近期没有待绑定设备。');

  for (const binding of data.bindings) {
    const row = deviceRow(bindings, binding, labels[binding.tool] || binding.tool);
    const owner = document.createElement('div'), name = document.createElement('strong');
    name.textContent = binding.member;
    owner.append(name);
    if (binding.note === '登记时记住此设备' || binding.id.startsWith('name:')) {
      const note = document.createElement('span');
      note.className = 'meta';
      note.textContent = '待复核';
      owner.append(note);
    }
    row.append(owner);
    const group = actions(row);
    if (canBind && observedKeys.has(deviceKey(binding)))
      action(group, '更改', '更改 ' + label(binding) + ' 的成员', button => openBinding(binding, button));
    destructiveAction(group, '解除绑定', '确认解除', label(binding),
      button => change({ tool: binding.tool, id: binding.id, remove: true }, '已解除绑定。', button));
  }
  showEmpty(bindings, '暂无绑定。');
  showMaintenance(data.members, maintenance);
}
function showMaintenance(members, data) {
  const roster = get('roster'), history = get('history'), compute = get('compute');
  for (const list of [roster, history, compute]) list.replaceChildren();
  for (const name of members) {
    const row = deviceRow(roster, { id: name }, '');
    destructiveAction(actions(row), '移除', '确认移除', name,
      button => change({ name, add: false }, '已移除成员。', button, 'members'));
  }
  for (const item of data.history)
    ownerRow(history, item, item.tool + ' · ' + item.time, members, 'history/operator', { id: item.id });
  for (const item of data.processes)
    ownerRow(compute, item, item.name + ' · PID ' + item.pid, members, 'compute/owner', { pid: item.pid, start: item.start });
  showEmpty(roster, '暂无成员。');
  showEmpty(history, '暂无已结束的远控记录。');
  showEmpty(compute, '暂无可确认归属的进程。');
}
function ownerRow(list, item, detail, members, endpoint, identity) {
  const row = deviceRow(list, { id: item.owner || '未确认' }, detail);
  const editor = document.createElement('div');
  editor.className = 'row-actions';
  const owner = document.createElement('select');
  owner.setAttribute('aria-label', '为 ' + detail + ' 选择使用人');
  owner.add(new Option('选择成员', ''));
  members.forEach(name => owner.add(new Option(name, name)));
  editor.append(owner);
  const save = action(editor, '保存', '保存 ' + detail + ' 的使用人', button => {
    if (owner.value) change({ ...identity, member: owner.value, clear: false }, '已保存使用人。', button, endpoint);
  });
  save.disabled = true;
  owner.onchange = () => { save.disabled = !owner.value; };
  if (endpoint === 'compute/owner' && item.owner)
    action(editor, '清除', '清除 ' + detail + ' 的使用人',
      button => change({ ...identity, clear: true }, '已清除使用人。', button, endpoint)).classList.add('danger-button');
  row.append(editor);
}
get('addMember').onsubmit = async event => {
  event.preventDefault();
  const input = get('newMember');
  if (await change({ name: input.value, add: true }, '已添加成员。', event.submitter, 'members'))
    input.value = '';
};
async function change(change, success, button, endpoint = '') {
  if (working) return;
  setWorking(true);
  button.disabled = true;
  const heading = button.closest('section')?.querySelector('h2');
  try {
    await api(path + endpoint, 'POST', change);
    closeBinding();
    message(success);
    try {
      await load();
      if (token && (!button.isConnected || button === get('save'))) heading?.focus({ preventScroll: true });
    }
    catch (error) { message(success + '列表刷新失败。' + error.message, true); }
    return true;
  } catch (error) { message(error.message, true); }
  finally {
    if (button !== get('save')) button.disabled = false;
    setWorking(false);
  }
}
get('login').onsubmit = async event => {
  event.preventDefault();
  const button = event.submitter;
  button.disabled = true;
  const password = get('password').value;
  get('password').value = '';
  try {
    token = (await api('/api/auth', 'POST', { password })).token;
    await load();
    get('admin').hidden = false;
    get('login').hidden = true;
    message('');
    get('bindTitle').focus();
  } catch (error) { lock(); message(error.message, true); }
  finally { button.disabled = false; }
};
member.onchange = updateSave;
get('cancel').onclick = () => closeBinding(true);
form.onsubmit = event => {
  event.preventDefault();
  if (!selection || get('save').disabled) return;
  const { tool, id } = selection.device;
  change({ tool, id, member: member.value }, '已保存绑定。', get('save'));
};
get('refresh').onclick = async () => {
  setWorking(true);
  try { await load(); message('已刷新。'); }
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
