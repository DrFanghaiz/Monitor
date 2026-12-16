const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');

const source = fs.readFileSync('src/Monitor.App/Api/WebStatusPageEndpoints.cs', 'utf8');
const script = source.match(/<script\b[^>]*>([\s\S]*?)<\/script>/)[1];
const elements = new Map();
const element = tagName => ({
  tagName, textContent: '', className: '', hidden: false, value: '', checked: false, disabled: false, children: [],
  addEventListener() {},
  setAttribute(name, value) { this[name] = value; },
  appendChild(child) { this.children.push(child); },
  replaceChildren(...items) { this.children = items; },
  get firstChild() { return this.children[0]; }
});
const get = id => {
  if (!elements.has(id)) elements.set(id, element());
  return elements.get(id);
};
const document = { hidden: false, addEventListener() {}, getElementById: get, createElement: element };

const occupied = {
  status: 'occupied', is_remote: true, operator_registered: true, operator_name: 'Alice <script>',
  start_time: '2026-11-09 16:02:13', elapsed_seconds: 61
};
const idle = { status: 'idle', is_remote: false };
const computing = {
  status: 'busy', is_busy: true, cpu_usage_percent: 5, memory_usage_percent: 49,
  process_count: 3, show_system_usage: true, show_details: true,
  processes: [
    { name: 'python<script>', script_name: 'optimize.py', editor: 'VS Code', editor_icon: '/icons/vscode.png',
      conda_environment: 'research&lab', owner_name: 'Alice <script>', owner_status: 'confirmed',
      start_time: '2026-11-09 16:02:13', elapsed_seconds: 3661, cpu_percent: 4.2, memory_mb: 345 },
    { name: 'python', owner_name: 'Bob', owner_status: 'candidate',
      start_time: '2026-11-08 15:49:42', elapsed_seconds: 2470, cpu_percent: 0, memory_mb: 64 },
    { name: 'python', module_name: 'ipykernel_launcher', entry_unconfirmed: true, owner_status: 'unknown' }
  ]
};
let state = {
  timestamp: '2026-11-09 16:30:52', remote_control: occupied, compute: computing, connection_state: 'remote_and_compute',
  registration_key_required: true, show_remote_history: true, show_operator_names: true
};
let sessions = [
  { operator_name: 'Alice <script>', start_time: '2026-11-09 16:00:00', end_time: '2026-11-09 16:01:00', duration_seconds: 60 },
  { start_time: '2026-11-08 23:59:00', end_time: '2026-11-09 00:00:00', duration_seconds: 60 },
  { start_time: '2026-11-09 15:00:00', end_time: '2026-11-09 16:20:00', duration_seconds: 4800 }
];
let holdStatus, failStatus = false, failHistory = false, statusRequests = 0, registration;
let showHistory = true, showHistoryNames = true;
const context = {
  document, AbortController, clearTimeout() {},
  setTimeout() { return 1; },
  fetch: async (url, options) => {
    if (url === '/api/status/public') {
      statusRequests++;
      if (holdStatus) await holdStatus;
      if (failStatus) throw Error('fixture offline');
      return { ok: true, json: async () => state };
    }
    if (url === '/api/remote/operator/register') {
      registration = JSON.parse(options.body);
      state.remote_control = occupied;
      return { ok: true, json: async () => ({}) };
    }
    if (url === '/api/remote/operator/register/members') {
      assert.deepEqual(JSON.parse(options.body), { registration_key: 'fixture' });
      return { ok: true, json: async () => ({ members: ['Alice', 'Bob'] }) };
    }
    if (failHistory) throw Error('fixture offline');
    return { ok: true, json: async () => ({ visible: showHistory, show_operator_names: showHistoryNames, sessions }) };
  }
};
vm.runInNewContext(script, context);
const refresh = () => Promise.all([context.refreshStatus(), context.refreshHistory()]);
const title = () => get('label').textContent;

(async () => {
  await refresh();
  assert.equal(title(), '远程占用 · 有计算任务');
  assert.equal(get('tip').textContent, '请先联系 Alice <script> 再连接，保留正在运行的进程。');
  assert.equal(get('remoteElapsed').textContent, '00:01:01');
  assert.equal(get('idleDetails').hidden, false);
  assert.equal(get('remoteDetails').hidden, false);
  assert.equal(get('computeState').textContent, '运行中 · 3 个进程');
  assert.equal(get('updatedAt').textContent, '最近刷新 · 11-09 16:30:52');
  assert.equal(get('gpuList').hidden, true);
  const rows = get('computeRows').children;
  assert.equal(rows[2].children[1].children[0].textContent, '-m ipykernel_launcher');
  assert.equal(rows[2].children[1].children[1].textContent, '计算入口待确认');
  assert.equal(rows.length, 3);
  assert.ok(rows.every(row => row.children.length === 6));
  const starts = rows.map(row => row.children[4]);
  const editor = rows[0].children[0].firstChild;
  assert.equal(editor.children[0].tagName, 'img');
  assert.equal(editor.children[0].src, '/icons/vscode.png');
  assert.equal(editor.children[1].textContent, 'VS Code');
  assert.deepEqual(rows[0].children[1].children.map(node => node.textContent), ['optimize.py']);
  assert.deepEqual(rows[0].children.slice(2).map(cell => cell.textContent), ['research&lab', 'Alice <script>', '', '01:01:01']);
  assert.equal(rows[1].children[0].firstChild.firstChild.textContent, '未识别');
  assert.deepEqual(rows[1].children.slice(1).map(cell => cell.textContent), ['python', '—', '未知', '', '00:41:10']);
  assert.equal(rows[1].children[2].className, 'process-missing');
  assert.equal(rows[1].children[2]['aria-label'], '未获取 Conda 环境');
  assert.equal(rows[1].children[3].className, 'process-missing');
  assert.ok(starts.every(cell => cell.className === 'process-start'));
  assert.equal(starts[0].firstChild.textContent, '16:02');
  assert.equal(starts[0].firstChild.dateTime, '2026-11-09T16:02:13');
  assert.equal(starts[0].firstChild.title, '2026-11-09 16:02:13');
  assert.equal(starts[1].firstChild.textContent, '11-08 15:49');
  assert.equal(starts[2].textContent, '—');
  assert.equal(elements.has('resourceRows'), false);
  assert.equal(rows[2].children[5].textContent, '未获取');
  assert.equal(get('computeCpu').textContent, '5');
  assert.equal(get('computeMemory').textContent, '49');
  assert.equal(get('processCount').textContent, '3');
  assert.equal(get('telemetryBody').hidden, false);
  assert.equal(get('computeSection').hidden, false);
  assert.equal(get('computeSub').textContent, '归属 Alice <script>');
  assert.equal(get('lastEnd').textContent, '上次结束 · 11-09 16:20:00');
  assert.equal(get('rows').children[0].children[0].textContent, 'Alice <script>');
  assert.equal(get('rows').children[1].children[0].textContent, '使用人未识别');
  const [historyStart, historyEnd] = get('rows').children[0].children.slice(1, 3).map(cell => cell.firstChild);
  assert.equal(historyStart.dateTime, '2026-11-09T16:00:00');
  assert.equal(historyStart.children[0].className, 'history-date');
  assert.equal(historyStart.children[0].textContent, '2026-11-09');
  assert.equal(historyStart.children[1].className, 'history-clock');
  assert.equal(historyStart.children[1].textContent, '16:00:00');
  assert.equal(historyEnd.dateTime, '2026-11-09T16:01:00');
  assert.equal(historyEnd.children[0].className, 'history-date history-date-repeat');
  assert.equal(historyEnd.children[1].textContent, '16:01:00');
  const crossDayEnd = get('rows').children[1].children[2].firstChild;
  assert.equal(crossDayEnd.children[0].className, 'history-date');
  assert.equal(crossDayEnd.children[0].textContent, '2026-11-09');

  state.remote_control = { ...occupied, conflict: true };
  state.compute = { ...computing, process_count: 1, processes: [{ ...computing.processes[0], editor: 'PyCharm', editor_icon: '/icons/pycharm.png',
    script_name: 'simulate.pyw', conda_environment: 'transport', start_time: '2025-12-31 21:07:02',
    elapsed_seconds: 135 * 3600 + 49 * 60 + 54 }] };
  await refresh();
  assert.equal(title(), '可能有多人远控 · 有计算任务');
  assert.equal(get('computeRows').children[0].children[0].firstChild.children[0].src, '/icons/pycharm.png');
  state.compute.gpus = [{ name: 'GPU <name>', free_mb: 0, total_mb: 8192 }];
  await refresh();
  assert.equal(get('gpuList').children[0].children[0].textContent, 'GPU <name>');
  assert.equal(get('gpuList').children[0].children[1].textContent, '可用 0.0 / 8.0 GB');
  assert.equal(get('computeRows').children[0].children[0].firstChild.children[1].textContent, 'PyCharm');
  assert.equal(get('computeRows').children[0].children[1].firstChild.textContent, 'simulate.pyw');
  assert.equal(get('computeRows').children[0].children[4].firstChild.textContent, '2025-12-31 21:07');
  assert.equal(get('computeRows').children[0].children[2].textContent, 'transport');
  assert.equal(get('computeRows').children[0].children[5].textContent, '5 天 15 小时');
  assert.equal(get('computeRows').children[0].children[5].title, '135:49:54');
  assert.equal(get('processCount').textContent, '1');
  state.remote_control = idle;
  state.connection_state = 'compute';
  await refresh();
  assert.equal(title(), '连接前请确认');
  assert.equal(get('tip').textContent, '有计算进程在运行。请先联系设备管理员，保留正在运行的进程。');
  assert.equal(get('computeState').textContent, '运行中 · 1 个进程');
  assert.equal(get('remoteDetails').hidden, true);
  assert.equal(get('remoteState').textContent, '未检测到远控会话');

  state.remote_control = { status: 'disabled', is_remote: false };
  state.connection_state = 'unknown';
  await refresh();
  assert.equal(title(), '当前状态无法确认');
  assert.equal(get('remoteState').textContent, '远控监测已关闭');
  state.remote_control = idle;
  state.compute = { ...computing, status: 'disabled' };
  await refresh();
  assert.equal(title(), '当前状态无法确认');
  assert.equal(get('computeDetails').hidden, true);
  assert.equal(get('computeRows').children.length, 0);
  state.compute = { status: 'stale', is_busy: false, processes: [] };
  await refresh();
  assert.equal(title(), '状态待确认');
  assert.equal(get('computeState').textContent, '计算监测数据已过期');
  state.compute = { status: 'idle', is_busy: false, cpu_usage_percent: 95, processes: [] };
  state.connection_state = 'ready';
  await refresh();
  assert.equal(title(), '可尝试连接');
  assert.equal(get('computeState').textContent, '未检测到计算进程');
  assert.equal(get('computeSection').hidden, true);
  assert.equal(get('telemetryBody').hidden, true);
  state.remote_control = { status: 'awaiting_desktop', is_remote: false };
  state.compute = { status: 'awaiting_desktop', is_busy: false };
  state.connection_state = 'unknown';
  await refresh();
  assert.equal(title(), '设备在线 · 状态待确认');
  assert.equal(get('adminEntry').hidden, true);
  state.remote_control = idle;
  state.compute = { status: 'idle', is_busy: false };
  state.connection_state = 'ready';
  await refresh();
  assert.equal(title(), '可尝试连接');
  assert.equal(get('adminEntry').hidden, false);
  failStatus = true;
  await refresh();
  assert.equal(title(), '当前状态无法确认');
  assert.match(get('tip').textContent, /上次读取的数据/);
  assert.equal(get('updatedAt').textContent, '上次成功刷新 · 11-09 16:30:52');
  failStatus = false;
  failHistory = true;
  state.timestamp = '2026-11-09 16:31:04';
  await refresh();
  assert.equal(title(), '可尝试连接');
  assert.equal(get('updatedAt').textContent, '最近刷新 · 11-09 16:31:04');
  assert.equal(get('historyError').hidden, false);
  failHistory = false;
  sessions = [];
  await refresh();
  assert.equal(get('historyError').hidden, true);
  assert.equal(get('historyTable').hidden, true);

  let release;
  holdStatus = new Promise(resolve => { release = resolve; });
  const before = statusRequests;
  const first = context.refreshStatus(), second = context.refreshStatus();
  assert.equal(statusRequests, before + 1);
  assert.equal(first, second);
  holdStatus = null;
  release();
  await first;

  state.remote_control = { status: 'occupied', is_remote: true, operator_registered: false };
  state.connection_state = 'remote';
  await refresh();
  assert.equal(title(), '正在被控');
  assert.equal(get('remoteDetails').hidden, false);
  assert.equal(get('remoteState').textContent, '已检测到远控，使用人未识别');
  state.coordination_url = 'https://team.example.org/coordinate';
  state.show_remote_history = false;
  state.show_operator_names = false;
  state.compute = { status: 'busy', is_busy: true, process_count: 2, show_system_usage: false, show_details: false, processes: [] };
  state.connection_state = 'remote_and_compute';
  showHistory = false;
  showHistoryNames = false;
  await refresh();
  assert.equal(get('coordinationLink').href, state.coordination_url);
  assert.equal(get('coordinationLink').hidden, false);
  assert.equal(get('history').hidden, true);
  assert.equal(get('remoteDetails').hidden, true);
  assert.equal(get('computeState').textContent, '运行中 · 2 个进程');
  assert.equal(get('processCount').textContent, '2');
  assert.equal(get('computeRows').children.length, 0);
  assert.equal(get('cpuMetric').hidden, true);
  assert.equal(get('telemetryBody').hidden, true);
  assert.equal(get('computeSection').hidden, true);
  assert.equal(get('computeSub').textContent, '');
  assert.equal(get('trendCpuLine').points, '');
  state.compute.gpus = [{name:'GPU', free_mb:0, total_mb:1024}];
  await refresh();
  assert.equal(get('computeSection').hidden, false);
  assert.equal(get('computeHeading').textContent, '显卡资源');
  assert.equal(get('processCount').hidden, true);
  state.compute = { ...computing, process_count: 1, processes: [{ name: 'python', script_name: 'robust_optimization_experiment.py' }] };
  await refresh();
  const longEntry = () => get('computeRows').children[0].children[1].firstChild;
  assert.equal(longEntry().tagName, 'details');
  assert.equal(longEntry().firstChild.firstChild.textContent, 'robust_optimization_experiment.py');
  longEntry().open = true;
  await refresh();
  assert.equal(longEntry().open, true);
  assert.ok(!source.includes('id="resourceDetails"'));
  assert.ok(!source.includes('id="regForm"'));
  console.log('RESULT passed (status priority, stale recovery, editor, ownership, history, request coalescing)');
})().catch(error => { console.error(error); process.exitCode = 1; });
