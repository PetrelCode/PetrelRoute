const $ = (id) => document.getElementById(id);
const esc = (s) => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));

let nics = [];
let rules = [];
let takeover = { active: false, entries: [] };
let currentView = 'overview';

const VIEWS = {
  overview: { title: '概览', sub: '本机网卡状态与路由执行情况' },
  rules:    { title: '路由规则', sub: '把目标流量固定到指定网卡' },
  dns:      { title: '域名解析', sub: '域名规则依赖的解析缓存与本地代理' },
  diag:     { title: '诊断', sub: '规则是否真的写进了路由表' }
};

/* ------------------------------------------------------------ 通用 */

async function api(path, options = {}) {
  const res = await fetch(path, { headers: { 'Content-Type': 'application/json' }, ...options });
  const text = await res.text();
  const data = text ? JSON.parse(text) : null;
  if (!res.ok) throw new Error((data && (data.error || data.title)) || `HTTP ${res.status}`);
  return data;
}

let toastTimer;
function toast(msg, kind = '') {
  const t = $('toast');
  t.textContent = msg;
  t.className = 'toast show ' + kind;
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => { t.className = 'toast ' + kind; }, 3200);
}

function reportToast(report) {
  if (!report) return;
  if (report.errors && report.errors.length) {
    toast('同步出错：' + report.errors[0], 'err');
    return;
  }
  const parts = [];
  if (report.added.length) parts.push(`新增 ${report.added.length}`);
  if (report.removed.length) parts.push(`撤销 ${report.removed.length}`);
  if (report.skipped && report.skipped.length) parts.push(`待生效 ${report.skipped.length}`);
  toast(parts.length ? '已同步 · ' + parts.join(' / ') : '规则已是最新状态', 'ok');
}

/* ------------------------------------------------------------ 主题 */

function applyTheme(theme, persist = true) {
  document.documentElement.setAttribute('data-theme', theme);
  document.querySelectorAll('#theme-switch button').forEach(b => {
    b.classList.toggle('is-active', b.dataset.theme === theme);
  });
  if (persist) {
    try { localStorage.setItem('petrelroute.theme', theme); } catch (e) { }
  }
}

$('theme-switch').addEventListener('click', (e) => {
  const btn = e.target.closest('button[data-theme]');
  if (btn) applyTheme(btn.dataset.theme);
});

/* ------------------------------------------------------------ 导航 */

function switchView(name, syncHash = true) {
  if (!VIEWS[name]) return;
  currentView = name;

  if (syncHash && location.hash !== '#' + name) location.hash = name;

  document.querySelectorAll('.nav-item').forEach(el => {
    el.classList.toggle('is-active', el.dataset.view === name);
  });
  document.querySelectorAll('.view').forEach(el => {
    el.classList.toggle('is-active', el.id === 'view-' + name);
  });

  $('view-title').textContent = VIEWS[name].title;
  $('view-sub').textContent = VIEWS[name].sub;

  if (name === 'dns') loadDns().catch(() => {});
  if (name === 'diag') loadDiag().catch(() => {});
}

/* ------------------------------------------------------------ 概览 */

function speedText(bps) {
  if (!bps || bps <= 0) return '—';
  const mbps = bps / 1e6;
  return mbps >= 1000 ? (mbps / 1000).toFixed(1) + 'G' : Math.round(mbps) + 'M';
}

function nicTags(n, isPrimary) {
  let out = '';
  if (n.status !== 'Up') out += '<span class="tag tag-red">DOWN</span>';
  else if (n.isVirtual) out += '<span class="tag tag-violet">VIRT</span>';
  else out += '<span class="tag">PHYS</span>';
  if (isPrimary) out += '<span class="tag tag-amber">MAIN</span>';
  return out;
}

function renderNics() {
  const box = $('nic-list');
  const withGw = nics.filter(n => n.hasGateway).length;
  // 断开的网卡可能残留默认路由，不能参与"主路由"判定
  const primary = nics
    .filter(n => n.hasGateway && n.status === 'Up')
    .sort((a, b) => a.effectiveMetric - b.effectiveMetric)[0];

  $('nic-hint').textContent = `${nics.length} 接口 · ${withGw} 有默认网关`;
  $('stat-nics').textContent = nics.length;

  if (!nics.length) {
    box.innerHTML = '<div class="empty">未检测到网络接口</div>';
    return;
  }

  box.innerHTML = nics.map(n => {
    const isPrimary = primary && primary.index === n.index && !n.isVirtual;
    return `
      <div class="nic-row" title="${esc(n.description)}">
        <span class="idx">${n.index}</span>
        <span class="nic-name"><b>${esc(n.name)}</b>${nicTags(n, isPrimary)}</span>
        <span class="mono-strong">${esc(n.primaryIPv4 || '—')}</span>
        <span class="mono">${esc(n.gateway || '—')}</span>
        <span class="mono">${n.effectiveMetric}</span>
        <span class="mono">${speedText(n.speedBps)}</span>
      </div>`;
  }).join('');

  const sel = $('f-nic');
  const prev = sel.value;
  sel.innerHTML = '<option value="">选择出口网卡…</option>' + nics
    .filter(n => n.index > 0)
    .map(n => `<option value="${esc(n.guid)}">${esc(n.name)}${n.primaryIPv4 ? ' · ' + esc(n.primaryIPv4) : ''}${n.isVirtual ? ' (虚拟)' : ''}</option>`)
    .join('');
  if (prev) sel.value = prev;
}

/* ------------------------------------------------------------ 规则 */

function detectType(v) {
  if (/^\d{1,3}(\.\d{1,3}){3}(\/\d{1,2})?$/.test(v)) return v.includes('/') ? 'cidr' : 'ip';
  return 'domain';
}

function typeTag(t) {
  if (t === 'domain') return '<span class="tag tag-violet">域名</span>';
  if (t === 'ip') return '<span class="tag tag-amber">单IP</span>';
  return '<span class="tag tag-amber">网段</span>';
}

function renderRules() {
  const box = $('rule-list');
  const on = rules.filter(r => r.enabled).length;
  $('rule-count').textContent = rules.length ? `${on} / ${rules.length} 启用` : '';

  if (!rules.length) {
    box.innerHTML = '<div class="empty">暂无规则 — 试试把 <code>30.0.16.3</code> 固定到插网线的那块网卡</div>';
    return;
  }

  box.innerHTML = rules.map((r, i) => {
    const extras = (r.extraHosts || '').split(/[,;\s]+/).filter(Boolean).length;
    const meta = [`M${r.metric}`];
    if (extras) meta.push(`+${extras} 子域`);
    if (r.note) meta.push(esc(r.note));

    return `
    <div class="rule-row ${r.enabled ? '' : 'is-off'}">
      <span class="idx">${String(i + 1).padStart(2, '0')}</span>
      <span class="rule-target">${esc(r.value)}</span>
      ${typeTag(r.type)}
      <span class="rule-arrow">→</span>
      <span class="rule-nic">${esc(r.nicName || '未选择')}</span>
      <span class="rule-meta">${meta.join(' · ')}</span>
      <span class="rule-actions">
        <label class="switch">
          <input type="checkbox" data-toggle="${r.id}" ${r.enabled ? 'checked' : ''}>
          <i></i>
        </label>
        <button class="icon-btn" data-del="${r.id}">删除</button>
      </span>
    </div>`;
  }).join('');
}

/* ------------------------------------------------------------ DNS */

function renderDns(status, cache) {
  const pill = $('dns-pill');
  if (!status.enabled) {
    pill.textContent = 'OFF';
    pill.className = 'chip';
  } else if (status.running) {
    pill.textContent = 'ACTIVE';
    pill.className = 'chip ok';
  } else {
    pill.textContent = 'STOPPED';
    pill.className = 'chip bad';
  }

  $('dns-listen').textContent = `${status.listen}:${status.port}`;
  $('dns-ratio').textContent = `${status.queries} / ${status.hits}`;
  $('dns-size').textContent = status.cacheSize;

  if (status.error) {
    $('dns-note').textContent = '⚠ ' + status.error;
    $('dns-note').style.color = 'var(--red)';
  }

  const byDomain = {};
  (cache || []).forEach(e => { (byDomain[e.domain] = byDomain[e.domain] || []).push(e); });
  const domains = Object.keys(byDomain).sort();

  $('cache-hint').textContent = domains.length ? `${domains.length} 个域名` : '';

  const box = $('dns-cache-list');
  if (!domains.length) {
    box.innerHTML = '<div class="empty">暂无解析结果</div>';
    return;
  }

  box.innerHTML = domains.map(d => {
    const list = byDomain[d];
    const v4 = list.filter(x => !x.ip.includes(':')).map(x => x.ip);
    const v6 = list.filter(x => x.ip.includes(':'));

    const all = list.map(x => x.ip);
    const head = v4[0] ?? v6[0] ?? '';
    const rest = all.length - 1;

    const bits = [head];
    if (rest > 0) bits.push(`+${rest}`);
    if (v6.length && !v4.length) bits.push('v6');

    const ttl = Math.min(...list.map(x => x.remainSeconds));
    const full = all.join('  ');

    return `<div class="row" title="${esc(full)}">
      <span class="k">${esc(d)}</span>
      <span class="v">${esc(bits.join('  '))} · ${ttl}s</span>
    </div>`;
  }).join('');
}

/* ------------------------------------------------------------ 诊断 */

function renderDiag(d) {
  const ruleRows = (d.rules || []).map(r => {
    let v, cls = '';
    if (r.error) { v = r.error; cls = 'bad'; }
    else if (!r.nicExists) { v = '网卡不存在'; cls = 'bad'; }
    else if (!r.enabled) { v = '已停用'; }
    else if (r.applied) {
      v = r.type === 'domain'
        ? `${r.appliedCount}/${(r.ips || []).length} IP · IF ${r.ifIndex}`
        : `${r.nextHop} · IF ${r.ifIndex}`;
      cls = 'ok';
    } else {
      v = r.type === 'domain' ? '等待解析' : '未生效';
      cls = 'bad';
    }
    return `<div class="row"><span class="k">${esc(r.value)}</span><span class="v ${cls}">${esc(v)}</span></div>`;
  }).join('') || '<div class="empty">无规则</div>';
  $('diag-rules').innerHTML = ruleRows;

  const gwRows = (d.defaultRoutes || []).map(n =>
    `<div class="row"><span class="k">${esc(n.name)}</span><span class="v">${esc(n.gateway)} · M${n.effectiveMetric}</span></div>`
  ).join('') || '<div class="empty">没有带网关的接口</div>';
  $('diag-gw').innerHTML = gwRows;

  const routeRows = (d.routes || []).slice(0, 16).map(r =>
    `<div class="row"><span class="k">${esc(r.cidr)}</span><span class="v">${esc(r.nextHop)} · IF ${r.ifIndex} · M${r.metric}</span></div>`
  ).join('') || '<div class="empty">尚未写入静态路由</div>';
  $('diag-routes').innerHTML = routeRows;
}

/* ------------------------------------------------------------ 加载 */

async function loadNics() {
  nics = await api('/api/nics');
  renderNics();
}

async function loadRules() {
  rules = await api('/api/rules');
  renderRules();
}

async function loadStatus() {
  const s = await api('/api/status');

  const elev = $('rail-elev');
  if (s.elevated) {
    elev.textContent = 'ADMIN';
    elev.className = 'readout-v ok';
    $('banner').classList.add('hidden');
  } else {
    elev.textContent = 'USER';
    elev.className = 'readout-v bad';
    const b = $('banner');
    b.textContent = '当前进程没有管理员权限，修改路由会失败。请以管理员身份重新启动 PetrelRoute。';
    b.classList.remove('hidden');
  }

  const svc = $('rail-service');
  const state = (s.serviceState || '').trim();
  if (state === '运行中') { svc.textContent = 'RUNNING'; svc.className = 'readout-v ok'; }
  else if (state === '未安装') { svc.textContent = 'N/A'; svc.className = 'readout-v'; }
  else { svc.textContent = 'STOPPED'; svc.className = 'readout-v warn'; }

  $('rail-routes').textContent = s.managedCount;

  $('stat-rules').textContent = s.ruleCount;
  $('stat-managed').textContent = s.managedCount;
  $('stat-cache').textContent = s.dns ? s.dns.cacheSize : 0;

  return s;
}

function renderTakeover() {
  const box = $('takeover-box');
  const btn = $('btn-takeover');

  if (takeover.active) {
    box.classList.add('is-on');
    btn.textContent = '还原';
    const names = (takeover.entries || []).map(e => e.alias).filter(Boolean).join('、');
    $('takeover-desc').textContent = names ? `已接管：${names}` : '已接管';
  } else {
    box.classList.remove('is-on');
    btn.textContent = '接管';
    $('takeover-desc').textContent = '把各网卡 DNS 指向 127.0.0.1，未预解析的域名也能命中规则';
  }
}

async function loadDns() {
  const [status, cache, tk] = await Promise.all([
    api('/api/dns/status'),
    api('/api/dns/cache'),
    api('/api/dns/takeover')
  ]);
  takeover = tk;
  renderTakeover();
  renderDns(status, cache);
  $('stat-cache').textContent = status.cacheSize;
}

async function loadDiag() {
  renderDiag(await api('/api/diagnose'));
}

async function refreshAll() {
  await Promise.all([loadNics(), loadRules(), loadStatus()]);
  await Promise.all([loadDns(), loadDiag()]);
}

/* ------------------------------------------------------------ 事件 */

$('nav').addEventListener('click', (e) => {
  const btn = e.target.closest('.nav-item');
  if (btn) switchView(btn.dataset.view);
});

$('rule-form').addEventListener('submit', async (e) => {
  e.preventDefault();
  const value = $('f-target').value.trim();
  const nicGuid = $('f-nic').value;
  if (!value) return;
  if (!nicGuid) { toast('请先选择出口网卡', 'err'); return; }

  const nic = nics.find(n => n.guid === nicGuid);
  const type = detectType(value);
  const btn = $('btn-add');
  btn.disabled = true;
  btn.textContent = type === 'domain' ? '解析中' : '写入中';

  try {
    const res = await api('/api/rules', {
      method: 'POST',
      body: JSON.stringify({
        id: '', enabled: true, type, value,
        nicGuid, nicName: nic ? nic.name : '',
        metric: parseInt($('f-metric').value || '1', 10),
        note: $('f-note').value.trim(),
        extraHosts: $('f-extra').value.trim()
      })
    });
    $('f-target').value = '';
    $('f-note').value = '';
    $('f-extra').value = '';
    $('extra-wrap').classList.add('hidden');
    await Promise.all([loadRules(), loadStatus()]);
    await Promise.all([loadDns(), loadDiag()]);
    reportToast(res.report);
  } catch (err) {
    toast(err.message, 'err');
  } finally {
    btn.disabled = false;
    btn.textContent = '添加';
  }
});

$('rule-list').addEventListener('click', async (e) => {
  const delId = e.target.getAttribute('data-del');
  if (!delId) return;
  try {
    const res = await api('/api/rules/' + delId, { method: 'DELETE' });
    await Promise.all([loadRules(), loadStatus()]);
    await Promise.all([loadDns(), loadDiag()]);
    reportToast(res.report);
  } catch (err) { toast(err.message, 'err'); }
});

$('rule-list').addEventListener('change', async (e) => {
  const id = e.target.getAttribute('data-toggle');
  if (!id) return;
  try {
    const res = await api(`/api/rules/${id}/toggle`, { method: 'POST' });
    await Promise.all([loadRules(), loadStatus()]);
    await Promise.all([loadDns(), loadDiag()]);
    reportToast(res.report);
  } catch (err) { toast(err.message, 'err'); }
});

$('btn-apply').addEventListener('click', async () => {
  try {
    const res = await api('/api/apply', { method: 'POST' });
    await Promise.all([loadStatus(), loadDns(), loadDiag()]);
    reportToast(res.report);
  } catch (err) { toast(err.message, 'err'); }
});

$('btn-cleanup').addEventListener('click', async () => {
  if (!confirm('将撤销本工具写入的全部静态路由，确定吗？')) return;
  try {
    const res = await api('/api/cleanup', { method: 'POST' });
    await Promise.all([loadStatus(), loadDiag()]);
    toast(res.removed.length ? `已撤销 ${res.removed.length} 条路由` : '没有需要撤销的路由', 'ok');
  } catch (err) { toast(err.message, 'err'); }
});

// 通配符规则才需要填额外子域
$('f-target').addEventListener('input', () => {
  $('extra-wrap').classList.toggle('hidden', !$('f-target').value.includes('*'));
});

$('btn-takeover').addEventListener('click', async () => {
  const btn = $('btn-takeover');
  const active = takeover.active;

  if (!active && !confirm(
    '将把所有带默认网关网卡的 IPv4 DNS 改为 127.0.0.1。\n\n' +
    '· 期间所有域名解析都会经过本地代理\n' +
    '· 服务停止时会自动还原\n' +
    '· IPv6 DNS 不受影响\n\n确定接管吗？')) return;

  btn.disabled = true;
  try {
    const res = await api('/api/dns/takeover/' + (active ? 'disable' : 'enable'), { method: 'POST' });
    toast(res.message, 'ok');
    await Promise.all([loadDns(), loadStatus()]);
  } catch (err) {
    toast(err.message, 'err');
    await loadDns().catch(() => {});
  } finally {
    btn.disabled = false;
  }
});

$('btn-resolve').addEventListener('click', async () => {
  const btn = $('btn-resolve');
  btn.disabled = true;
  btn.textContent = '解析中…';
  try {
    const res = await api('/api/dns/resolve', { method: 'POST' });
    await Promise.all([loadDns(), loadDiag()]);
    reportToast(res.report);
  } catch (err) {
    toast(err.message, 'err');
  } finally {
    btn.disabled = false;
    btn.textContent = '立即解析';
  }
});

$('btn-refresh').addEventListener('click', () => refreshAll().catch(e => toast(e.message, 'err')));
$('btn-diag').addEventListener('click', () => loadDiag().catch(e => toast(e.message, 'err')));

window.addEventListener('hashchange', () => {
  const name = location.hash.replace('#', '');
  if (name !== currentView) switchView(name, false);
});

const initialView = location.hash.replace('#', '');
if (initialView && VIEWS[initialView] && initialView !== 'overview') {
  switchView(initialView, false);
}

applyTheme(document.documentElement.getAttribute('data-theme') || 'dark', false);

refreshAll().catch(e => toast(e.message, 'err'));
setInterval(() => { loadDns().catch(() => {}); }, 15000);
