import { balanceHtml, balanceScript, balanceStyle } from './admin_balance_html.ts';
export const adminPanelHtml = String.raw`<!doctype html>
<html lang="zh-CN"><head>
<meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1,viewport-fit=cover">
<meta name="color-scheme" content="dark"><title>全民超神 · 管理后台</title>
<style>
*{box-sizing:border-box}
:root{--bg:#090f19;--card:#121d2c;--line:#29394e;--muted:#a2b3c9;--mint:#60e8c6;--red:#ffa1ab}
body{margin:0;color:#eff5ff;background:radial-gradient(ellipse at 20% 0,#12313c,transparent 660px),var(--bg);
 font:15px/1.55 system-ui,-apple-system,"PingFang SC","Microsoft YaHei",sans-serif;min-height:100vh}
[hidden]{display:none!important}
main{max-width:1180px;margin:auto;padding:24px 24px calc(40px + env(safe-area-inset-bottom))}
h1,h2,p{margin:0}h1{font-size:22px}h2{font-size:18px}p,small,label,.muted{color:var(--muted)}
small,label{font-size:13px;min-width:0}
nav{display:flex;gap:18px;flex-wrap:wrap;margin-top:12px}
nav a{color:#a6c8f1;text-decoration:none;padding:10px 0;font-size:14px}
nav a:hover{text-decoration:underline}section{scroll-margin-top:16px}strong,b{font-variant-numeric:tabular-nums}
input,textarea,button{font:inherit;border:1px solid var(--line);color:inherit;border-radius:9px;padding:10px 12px;min-width:0}
input,textarea{display:block;width:100%;background:#0b1422;color:#f1f6ff}
label input{margin-top:6px;font-size:15px}textarea{resize:vertical;font:14px/1.6 monospace}
button{cursor:pointer;background:#1c2b40;min-height:42px;touch-action:manipulation;font-weight:600}
button:hover{border-color:#7d9dbf;filter:brightness(1.12)}button:active{transform:translateY(1px)}
button:disabled{opacity:.6;cursor:wait}button.primary{background:var(--mint);border-color:transparent;color:#092622}
:focus-visible{outline:2px solid var(--mint);outline-offset:2px}
.row,.between,header,.actions,.tabs{display:flex;align-items:center;gap:10px;flex-wrap:wrap}
header,.between{justify-content:space-between}header{margin:0 0 22px}
.brand{display:flex;align-items:center;gap:12px;font-weight:750;letter-spacing:1px}
.logo{width:30px;height:30px;background:var(--mint);clip-path:polygon(0 10%,25% 10%,36% 52%,50% 25%,64% 52%,75% 10%,100% 10%,75% 90%,50% 67%,25% 90%)}
.brand small{font-weight:500;border-left:1px solid #44616b;padding-left:12px}
.panel{background:var(--card);border:1px solid var(--line);border-radius:16px;padding:22px;min-width:0}
#gate{display:grid;place-items:center;min-height:100vh;min-height:100dvh;padding:18px}
#login{width:min(100%,398px);padding:30px;box-shadow:0 25px 80px #0005;background:linear-gradient(155deg,#193341,#121d2c 55%)}
#login h1{margin:32px 0 6px;font-size:26px}#login label{display:block;margin:24px 0 16px}
#login button,#login input{width:100%;min-height:48px}#login input{font-size:16px}
.stats{display:grid;grid-template-columns:1fr 1fr 2.1fr 1fr 1.2fr;gap:16px}
.stats div{display:grid;align-content:start;gap:3px}.stats b{font-size:26px;line-height:1.35}
.stats div+div{padding-left:18px;border-left:1px solid var(--line)}
#signature{font-size:18px;margin-top:5px}.active,.good{color:var(--mint)}.unclaimed{color:#94beff}.disabled,.danger{color:var(--red)}
.pair,.fields{display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:16px}
.pair,main>section+section{margin-top:16px}.fields{margin:16px 0;gap:12px}
.triple{grid-template-columns:minmax(0,1fr) minmax(0,1.45fr) minmax(0,1fr)}.wide{grid-column:1/-1}
.result{margin-top:14px;background:#0b2427;border:1px solid #24504d;padding:14px;border-radius:10px;overflow-wrap:anywhere}
.result button{margin-top:10px}.result strong{white-space:pre-wrap;display:block}
#search{max-width:320px}.tabs{gap:5px;margin:16px 0}.tabs button{font-size:14px;color:var(--muted);background:transparent;border-color:transparent}
.tabs button[aria-pressed=true]{background:#203f44;color:var(--mint)}
.entry{padding:18px 0;display:grid;grid-template-columns:minmax(0,1fr) auto;align-items:center;gap:12px;border-top:1px solid var(--line)}
.entry p,.entry strong{overflow-wrap:anywhere}.entry p{font-size:14px;margin-top:5px}
.entry small{display:block;overflow-wrap:anywhere;margin-top:5px}.entry:last-child{padding-bottom:0}
.badge{font-weight:600;font-size:12px;padding:2px 9px;border-radius:20px}
.badge.active{background:#133c39}.badge.disabled{background:#462834}.badge.unclaimed{background:#20395c}
.copy{font-size:13px;background:transparent;color:#a8cafa;min-height:34px;padding:4px 9px}
.actions{gap:6px}.actions button{font-size:14px;padding:9px 11px}
#inspect p{margin:6px 0 16px;font-size:14px}#dll{flex:1;min-width:200px}
#toast{position:fixed;bottom:calc(20px + env(safe-area-inset-bottom));left:50%;transform:translateX(-50%);
 background:#203c43;padding:12px 18px;border:1px solid #49847d;box-shadow:0 6px 32px #0006;border-radius:12px;
 width:max-content;max-width:92vw;overflow-wrap:anywhere;pointer-events:none}
#toast.error{background:#502839;border-color:#b76879}#more{margin:16px auto 0;display:block}
@media(max-width:900px){
 .stats{grid-template-columns:1fr 1fr 1fr 1.4fr}.stats div:nth-child(3){order:5;grid-column:1/-1;border:0;padding:0;border-top:1px solid var(--line);padding-top:12px}
 .entry{grid-template-columns:minmax(0,1fr)}.actions{justify-content:start}
}
@media(max-width:740px){
 main{padding:16px 12px 40px}.pair{grid-template-columns:1fr}.panel{padding:16px;border-radius:13px}
 header{margin-bottom:16px}header .brand small{display:none}header button{font-size:14px;padding:9px}
 .stats{grid-template-columns:1fr 1fr;gap:12px}.stats div:nth-child(4){border:none;padding:0}
 .stats b{font-size:22px}.stats small{font-size:12px}input,label input,textarea{font-size:16px}
 .fields{gap:10px}.triple{grid-template-columns:minmax(0,1fr) minmax(0,1.2fr) minmax(0,1fr)}input{padding:10px 8px}
 .panel form>button,#inspect button,.result button{width:100%}
 #search{max-width:none}nav{justify-content:space-between;gap:8px}
 .tabs{display:grid;grid-template-columns:repeat(4,1fr);gap:2px}.tabs button{padding:8px 0;font-size:13px}
 .actions{display:grid;grid-template-columns:repeat(4,1fr)}.actions button{padding:10px 0;font-size:13px;min-height:44px}
 .copy{min-height:40px}.entry{background:#0d1725;border:1px solid var(--line);padding:12px;border-radius:12px;margin-top:10px}
 .entry:last-child{padding-bottom:12px}#login{padding:24px}
}
@media(max-width:375px){.actions{grid-template-columns:1fr 1fr}.fields:not(.triple){grid-template-columns:1fr}}
${balanceStyle}
</style></head><body>
<div id="gate">
<form class="panel" id="login" method="post">
 <div class="brand"><span class="logo"></span>全民超神<small>管理后台</small></div>
 <h1>管理员登录</h1><p>管理游戏账号、设备绑定与热更水印</p>
 <label>管理密码<input id="password" required type="password" autocomplete="current-password" placeholder="请输入管理密码"></label>
 <button class="primary">登录管理后台</button>
</form></div>
<main id="dashboard" hidden>
<header><div class="brand"><span class="logo"></span><h1>全民超神</h1><small>管理后台</small></div>
 <div class="row"><button id="refresh">刷新</button><button id="logout">退出登录</button></div></header>
<section class="panel stats" aria-label="服务器概况">
 <div><small>在线连接</small><b id="clients" class="good"></b></div>
 <div><small>活跃房间</small><b id="rooms"></b></div>
 <div><small>账号总数</small><b id="total"></b><small id="counts"></small></div>
 <div><small>默认设备上限</small><b id="limit"></b></div>
 <div><small>APK 签名白名单</small><b id="signature"></b></div>
</section>
<nav aria-label="管理功能"><a href="#issue">快捷发号</a><a href="#accounts">账号管理</a><a href="#watermark">水印反查</a><a id="open-balance" href="#balance">数值与装备热更</a></nav>
${balanceHtml}
<section class="pair" id="issue" style="margin-top:0">
 <div class="panel"><h2>单个发号</h2><form id="single">
  <div class="fields">
   <label>账号名<input id="account" required minlength="4" maxlength="32" autocapitalize="none" placeholder="4–32 位账号"></label>
   <label>激活码（可选）<input id="claim" maxlength="256" autocomplete="off" placeholder="留空即可直接激活"></label>
   <label class="wide">备注<input id="note" maxlength="512" placeholder="例如群昵称、发放日期"></label>
  </div><button class="primary">创建账号</button>
 </form><div class="result" id="created" hidden><strong id="invite"></strong><button id="copyInvite">复制发给群友</button></div></div>
 <div class="panel"><h2>批量发号</h2><form id="batch">
  <div class="fields triple">
   <label>数量<input id="count" type="number" inputmode="numeric" required min="1" max="200" value="10"></label>
   <label>前缀<input id="prefix" maxlength="28" autocapitalize="none" value="qmcs_"></label>
   <label>随机长度<input id="length" type="number" inputmode="numeric" required min="4" max="32" value="8"></label>
   <label class="wide">备注<input id="batchNote" maxlength="512" placeholder="为整批账号添加备注"></label>
  </div><button class="primary">批量生成</button>
 </form><div class="result" id="generated" hidden><textarea readonly rows="5" id="codes" aria-label="新账号列表"></textarea>
 <button id="copyAll">一键复制全部账号</button></div></div>
</section>
<section class="panel" id="accounts">
 <div class="between"><h2>账号管理 <small id="matches"></small></h2><input type="search" id="search" placeholder="搜索账号或备注" aria-label="搜索账号或备注"></div>
 <div class="tabs" id="tabs"></div><div id="list"></div><button id="more" hidden>显示更多</button>
</section>
<section class="panel" id="watermark"><h2>泄露 DLL 水印反查</h2>
 <form id="inspect"><p>选择不超过 4 MB 的 DLL 文件。文件仅在服务器内存中解析。</p>
 <div class="row"><input type="file" accept=".dll" required id="dll" aria-label="选择 DLL 文件"><button class="primary">反查泄露源头</button></div>
 </form><div class="result" id="trace" aria-live="polite" hidden></div>
</section></main>
<div id="toast" role="status" hidden></div>
<script>
'use strict';
const $ = id => document.getElementById(id);
const labels = {all:'全部', active:'已激活', unclaimed:'未激活', disabled:'已封禁'};
let data, filter = 'all', visible = 50, timer, revision = 0;
function toast(message, error = false) {
  clearTimeout(timer);
  $('toast').textContent = message;
  $('toast').className = error ? 'error' : '';
  $('toast').hidden = false;
  timer = setTimeout(() => $('toast').hidden = true, 3200);
}
async function run(button, fn) {
  button.disabled = true;
  try { await fn(); }
  catch (error) { toast(error.message, true); }
  finally { button.disabled = false; }
}
function submit(id, fn) {
  $(id).onsubmit = event => {
    event.preventDefault();
    const button = $(id).querySelector('button');
    if (!button.disabled) run(button, fn);
  };
}
function lock() {
  balanceUI.clear();
  revision++;
  $('dashboard').hidden = true;
  $('gate').hidden = false;
  if (location.hash) history.replaceState(null, '', location.pathname);
  data = null;
  for (const id of ['single','batch','inspect','login']) $(id).reset();
  for (const id of ['list','invite','trace']) $(id).textContent = '';
  for (const id of ['created','generated','trace']) $(id).hidden = true;
  $('search').value = $('codes').value = '';
  filter = 'all';
}
async function api(path, input) {
  const binary = input instanceof File;
  const headers = {'x-admin-ui':'1'};
  if (input) headers['Content-Type'] = binary ? 'application/octet-stream' : 'application/json';
  const response = await fetch('/admin/' + path, {
    method:input ? 'POST' : 'GET', headers, credentials:'same-origin',
    body:binary ? input : JSON.stringify(input)
  });
  const result = await response.json();
  if (response.status === 401 && path !== 'login') {
    lock();
    return null;
  }
  if (!response.ok || !result.ok) throw new Error(result.message || '操作失败，请重试');
  return result;
}
async function copy(value) {
  if (navigator.clipboard && navigator.clipboard.writeText) {
    try { await navigator.clipboard.writeText(value); toast('已复制到剪贴板'); return; }
    catch { /* Non-secure intranet browsers may only support selected text. */ }
  }
  const area = document.createElement('textarea');
  area.value = value;
  area.readOnly = true;
  area.style.cssText = 'position:fixed;left:0;top:0;opacity:0';
  document.body.append(area);
  area.focus(); area.select(); area.setSelectionRange(0,value.length);
  try {
    if (document.execCommand('copy')) toast('已复制到剪贴板');
    else prompt('请长按复制', value);
  } catch { prompt('请长按复制', value); }
  finally { area.remove(); }
}
function element(tag, text, className = '') {
  const node = document.createElement(tag);
  node.textContent = text;
  node.className = className;
  return node;
}
function button(text, fn, cls) {
  const node = element('button', text, cls);
  node.onclick = () => run(node, fn);
  return node;
}
function date(ms) { return new Date(ms).toLocaleString('zh-CN', {hour12:false}); }
function change(row, action, label, warning, cls) {
  return button(label, async () => {
    const input = {account:row.account};
    if (action === 'set-max-devices') {
      const n = prompt('设置 ' + row.account + ' 的设备上限（1–20 台）', String(row.max_devices ?? data.max_devices_default));
      if (n === null) return;
      if (!/^([1-9]|1[0-9]|20)$/.test(n.trim())) throw new Error('请输入 1 到 20 的整数');
      input.max_devices = Number(n);
    } else if (!confirm('确认对账号 ' + row.account + ' 执行「' + label + '」？\n' + warning)) return;
    if (!await api('api/accounts/' + action, input)) return;
    toast(row.account + ' · ' + label + '成功');
    await refresh();
  }, cls);
}
function entry(row) {
  const card = element('article','','entry');
  const info = element('div','');
  const line = element('div','','row');
  line.append(element('strong',row.account),button('复制',() => copy(row.account),'copy'),
    element('span',labels[row.status],'badge ' + row.status),
    element('small','设备 ' + row.bound_devices.length + ' / ' + (row.max_devices ?? data.max_devices_default)));
  info.append(line,element('p',row.note || '暂无备注'),element('small',
    '最后登录　' + (row.last_login_at_ms ? date(row.last_login_at_ms) : '暂无') + '　IP　' + (row.last_ip || '—')));
  const actions = element('div','','actions');
  actions.append(change(row,'unbind-devices','解绑设备','将清空全部绑定设备并强制重新登录。'),
    change(row,'set-max-devices','改上限'),
    change(row,'reset','重置密码',(row.status === 'disabled' ? '此操作还会解除封禁。' : '') +
      '原密码和票据将失效，账号将恢复未激活状态，可重新认领。'),
    row.status === 'disabled' ? change(row,'enable','解封','将允许该账号重新使用。','good')
      : change(row,'disable','封禁','将立即断开连接并禁止登录。','danger'));
  card.append(info,actions);
  return card;
}
function render() {
  const term = $('search').value.trim().toLowerCase();
  const rows = data.accounts.filter(row => (filter === 'all' || row.status === filter) &&
    (row.account.includes(term) || row.note.toLowerCase().includes(term)));
  $('matches').textContent = rows.length + ' 个';
  $('list').textContent = '';
  for (const row of rows.slice(0,visible)) $('list').append(entry(row));
  if (!rows.length) $('list').append(element('p',data.accounts.length ? '没有匹配的账号' : '暂无账号，可在上方创建'));
  $('more').hidden = rows.length <= visible;
  for (const tab of $('tabs').children) tab.setAttribute('aria-pressed',String(tab.dataset.key === filter));
}
for (const [key,label] of Object.entries(labels)) {
  const tab = button(label, () => { filter = key; visible = 50; render(); });
  tab.dataset.key = key;
  $('tabs').append(tab);
}
$('search').oninput = () => { visible = 50; render(); };
$('more').onclick = () => { visible += 50; render(); };
async function refresh() {
  const current = ++revision;
  const overview = await api('api/overview');
  if (!overview || current !== revision) return;
  data = overview;
  data.accounts.reverse();
  $('clients').textContent = data.connected_clients;
  $('rooms').textContent = data.active_rooms;
  $('total').textContent = data.accounts.length;
  $('limit').textContent = data.max_devices_default + ' 台';
  $('signature').textContent = data.apk_sig_enforced ? '已启用' : '仅记录';
  $('signature').className = data.apk_sig_enforced ? 'good' : 'muted';
  $('counts').textContent = ['active','unclaimed','disabled'].map(key =>
    labels[key] + ' ' + data.accounts.filter(a => a.status === key).length).join(' · ');
  render();
  $('gate').hidden = true;
  $('dashboard').hidden = false;
  if (location.hash === '#balance') await balanceUI.open();
  if (location.hash && current === 1) document.getElementById(location.hash.slice(1))?.scrollIntoView();
}
submit('login', async () => {
  await api('login',{password:$('password').value});
  $('password').value = '';
  await refresh();
  if (!data) throw new Error('登录未生效，请允许浏览器保存 Cookie');
});
$('refresh').onclick = () => run($('refresh'),refresh);
$('logout').onclick = () => run($('logout'),async () => { await api('logout',{}); lock(); location.reload(); });
submit('single',async () => {
  const code = $('claim').value.trim();
  if ($('claim').value && !code) throw new Error('激活码不能只包含空格');
  const result = await api('api/accounts/add',{account:$('account').value.trim(),claim_code:code || undefined,note:$('note').value});
  if (!result) return;
  $('invite').textContent = '账号：' + result.account + (code ? '\n激活码：' + code : '');
  $('created').hidden = false;
  $('single').reset();
  toast('账号已创建，可以复制发给群友');
  await refresh();
});
$('copyInvite').onclick = () => copy($('invite').textContent);
submit('batch',async () => {
  const input = {count:Number($('count').value),prefix:$('prefix').value.trim(),length:Number($('length').value),note:$('batchNote').value};
  if (input.prefix.length + input.length > 32) throw new Error('前缀与随机长度合计不能超过 32 位');
  const result = await api('api/accounts/batch',input);
  if (!result) return;
  $('codes').value = result.accounts.map(a => a.account).join('\n');
  $('generated').hidden = false;
  toast('已生成 ' + result.accounts.length + ' 个账号');
  await refresh();
});
$('copyAll').onclick = () => copy($('codes').value);
$('dll').onchange = () => $('trace').hidden = true;
submit('inspect',async () => {
  const file = $('dll').files[0];
  $('trace').hidden = true;
  if (!file || file.size > 4194304) throw new Error('请选择不超过 4 MB 的 DLL 文件');
  const result = await api('api/inspect-watermark',file);
  if (!result || $('dll').files[0] !== file) return;
  $('trace').textContent = '';
  if (result.found) {
    $('trace').append(element('strong','源头账号　' + result.account_id,'good'),
      element('p','下载时间　' + date(result.issued_at_ms) + '　水印模式　' +
        (result.mode === 'slot' ? '内嵌槽位 (slot)' : '尾部追加 (overlay)')));
  } else $('trace').textContent = result.message;
  $('trace').hidden = false;
});
${balanceScript}
run($('login').querySelector('button'),refresh);
</script></body></html>`;
