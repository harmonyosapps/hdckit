namespace HoKit.WinUI.Services;

public static class WebShareHtml
{
    public const string Page = """
<!doctype html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1,maximum-scale=1,user-scalable=no,viewport-fit=cover">
<title>hdckit 网页投屏</title>
<style>
:root{color-scheme:dark;--bg:#0b0f17;--panel:#121826;--panel2:#182133;--line:#263247;--text:#eef3ff;--muted:#8fa0bd;--accent:#4f8cff;--accent2:#7aa7ff;--ok:#3ddc97;--warn:#ffb454;--danger:#ff6b6b}
*{box-sizing:border-box}
html,body{margin:0;width:100%;height:100%;overflow:hidden;background:var(--bg);color:var(--text);font-family:-apple-system,BlinkMacSystemFont,"Segoe UI","Microsoft YaHei",sans-serif}
button,select,input{font:inherit}
#app{display:flex;flex-direction:column;height:100dvh;width:100vw;background:radial-gradient(1000px 500px at 15% -10%,rgba(79,140,255,.16),transparent 60%),var(--bg)}
.topbar{display:flex;align-items:center;justify-content:space-between;gap:10px;padding:10px 14px;background:rgba(13,18,29,.86);border-bottom:1px solid var(--line);backdrop-filter:blur(12px);flex:none;min-height:58px}
.brand{display:flex;align-items:center;gap:10px;min-width:0}
.logo{width:34px;height:34px;border-radius:10px;background:linear-gradient(135deg,#5b9bff,#2f6fe8);display:flex;align-items:center;justify-content:center;font-weight:800;font-size:18px;color:#fff;flex:none;box-shadow:0 4px 14px rgba(79,140,255,.35)}
.title{font-size:15px;font-weight:700;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;max-width:38vw}
.sub{font-size:11px;color:var(--muted);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;max-width:42vw;margin-top:2px}
.top-right{display:flex;align-items:center;gap:6px;flex:none}
.pill{font-size:11px;padding:4px 9px;border-radius:999px;border:1px solid var(--line);color:var(--muted);white-space:nowrap;background:rgba(255,255,255,.03)}
.pill.ok{color:#8ff0c0;border-color:rgba(61,220,151,.4);background:rgba(61,220,151,.1)}
.pill.warn{color:#ffd08a;border-color:rgba(255,180,84,.4);background:rgba(255,180,84,.1)}
.pill.bad{color:#ff9d9d;border-color:rgba(255,107,107,.4);background:rgba(255,107,107,.1)}
.iconbtn{width:34px;height:34px;border-radius:10px;border:1px solid var(--line);background:var(--panel);color:var(--text);cursor:pointer;font-size:16px;line-height:1}
.iconbtn:active{transform:scale(.96)}
main{position:relative;flex:1;min-height:0;display:flex;flex-direction:column}
.stage{flex:1;min-height:0;display:flex;align-items:center;justify-content:center;padding:10px;overflow:hidden}
.stage.single .wall{width:100%;height:100%;display:flex;align-items:center;justify-content:center}
.stage.group .wall{width:100%;height:100%;display:grid;gap:8px;grid-template-columns:repeat(auto-fit,minmax(220px,1fr));align-items:stretch}
.screen-card{display:flex;flex-direction:column;min-width:0;min-height:0;border:1px solid var(--line);border-radius:14px;background:#05080d;overflow:hidden;box-shadow:0 12px 40px rgba(0,0,0,.35)}
.stage.single .screen-card{max-width:100%;max-height:100%;background:transparent;border:none;box-shadow:none}
.stage.group .screen-card{cursor:pointer}
.stage.group .screen-card.target{border-color:var(--accent);box-shadow:0 0 0 2px rgba(79,140,255,.34),0 12px 40px rgba(0,0,0,.35)}
.screen-head{display:none;align-items:center;justify-content:space-between;gap:8px;padding:7px 10px;background:var(--panel);border-bottom:1px solid var(--line);font-size:12px;flex:none}
.stage.group .screen-head{display:flex}
.dev-name{font-weight:600;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
.dev-meta{font-size:10px;color:var(--muted);white-space:nowrap}
.screen-card.target .dev-meta{color:var(--accent2)}
.canvas-wrap{flex:1;min-height:0;min-width:0;display:flex;align-items:center;justify-content:center;background:#000;overflow:hidden}
.stage.single .canvas-wrap{background:transparent}
.screen-canvas{display:block;max-width:100%;max-height:100%;width:auto;height:auto;touch-action:none;user-select:none;-webkit-user-select:none;background:#000;border-radius:8px;outline:none}
.poolbar{display:flex;align-items:center;gap:8px;padding:7px 12px;background:var(--panel);border-top:1px solid var(--line);flex:none;overflow-x:auto}
.pool-title{font-size:11px;color:var(--muted);white-space:nowrap}
.pool{display:flex;gap:6px;align-items:center;flex-wrap:wrap}
.pool-item{display:inline-flex;align-items:center;gap:5px;padding:4px 8px;border-radius:999px;border:1px solid var(--line);font-size:11px;color:var(--muted);white-space:nowrap;cursor:pointer;background:rgba(255,255,255,.02)}
.pool-item.active{color:#cfe0ff;border-color:rgba(79,140,255,.55);background:rgba(79,140,255,.14)}
.pool-item input{accent-color:var(--accent);margin:0}
.controls{flex:none;background:rgba(15,21,33,.94);border-top:1px solid var(--line);padding:8px 12px calc(8px + env(safe-area-inset-bottom));backdrop-filter:blur(10px)}
.control-row{display:flex;align-items:center;gap:8px;flex-wrap:wrap;justify-content:center}
.btn-group{display:flex;gap:6px;flex-wrap:wrap;justify-content:center}
.btn-group button,.textbox button:not(.primary),.select,.primary{border:1px solid var(--line);background:var(--panel2);color:var(--text);border-radius:9px;padding:8px 11px;font-size:12px;cursor:pointer;white-space:nowrap}
.btn-group button:active,.textbox button:active,.primary:active{transform:scale(.97)}
.select{max-width:170px}
.textbox{display:flex;gap:6px;align-items:center;flex:1;min-width:230px;max-width:460px}
.textbox input{flex:1;min-width:0;border:1px solid var(--line);background:#0d1320;color:var(--text);border-radius:9px;padding:9px 11px;font-size:13px;outline:none}
.textbox input:focus{border-color:var(--accent)}
.primary{background:linear-gradient(135deg,#4f8cff,#3f79e6);border-color:transparent;color:#fff;font-weight:600}
.hidden{display:none!important}
.overlay{position:fixed;inset:0;background:rgba(5,8,13,.78);backdrop-filter:blur(8px);display:flex;align-items:center;justify-content:center;padding:20px;z-index:50}
.overlay-card{width:min(400px,92vw);border:1px solid var(--line);background:var(--panel);border-radius:18px;padding:26px 22px;text-align:center;box-shadow:0 20px 60px rgba(0,0,0,.5)}
.spinner{width:34px;height:34px;border-radius:50%;border:3px solid rgba(255,255,255,.12);border-top-color:var(--accent);margin:0 auto 14px;animation:spin 1s linear infinite}
@keyframes spin{to{transform:rotate(360deg)}}
.overlay-title{font-size:17px;font-weight:700;margin-bottom:6px}
.overlay-sub{font-size:12px;line-height:1.65;color:var(--muted);white-space:pre-wrap}
.overlay .primary{margin-top:16px;padding:9px 20px}
.toast{position:fixed;left:50%;bottom:86px;transform:translateX(-50%) translateY(10px);background:rgba(20,28,44,.96);border:1px solid var(--line);color:var(--text);font-size:12px;padding:8px 14px;border-radius:999px;opacity:0;pointer-events:none;transition:.22s;z-index:80;max-width:86vw;text-align:center}
.toast.show{opacity:1;transform:translateX(-50%) translateY(0)}
@media (max-width:640px){
  .topbar{padding:8px 10px}
  .title{max-width:44vw;font-size:14px}
  .sub{max-width:50vw}
  .pill.ghost{display:none}
  .stage{padding:4px}
  .stage.group .wall{grid-template-columns:1fr;overflow:auto}
  .stage.group .screen-card{min-height:38vh}
  .controls{padding:6px 8px calc(6px + env(safe-area-inset-bottom))}
  .btn-group button{padding:7px 9px;font-size:11px}
  .textbox{min-width:100%;order:3}
  .toast{bottom:120px}
}
</style>
</head>
<body>
<div id="app">
  <header class="topbar">
    <div class="brand">
      <div class="logo">H</div>
      <div style="min-width:0">
        <div class="title" id="groupTitle">hdckit 网页投屏</div>
        <div class="sub" id="subTitle">局域网实时投屏</div>
      </div>
    </div>
    <div class="top-right">
      <span class="pill" id="permPill">连接中…</span>
      <span class="pill ghost" id="expirePill">有效期 —</span>
      <button class="iconbtn" id="fullBtn" title="全屏">⛶</button>
    </div>
  </header>
  <main>
    <section id="stage" class="stage single"><div id="wall" class="wall"></div></section>
    <section id="poolBar" class="poolbar hidden">
      <span class="pool-title" id="poolTitle">同屏设备（最多 3 台）</span>
      <div id="pool" class="pool"></div>
    </section>
  </main>
  <footer id="controls" class="controls hidden">
    <div class="control-row">
      <select id="targetSel" class="select hidden" title="控制目标设备"></select>
      <div class="btn-group">
        <button data-key="back">◀ 返回</button>
        <button data-key="home">● 桌面</button>
        <button data-key="recent">▢ 多任务</button>
        <button data-key="volup">音量 +</button>
        <button data-key="voldown">音量 −</button>
        <button id="rotateBtn">旋转</button>
      </div>
      <div class="textbox">
        <input id="textInput" type="text" placeholder="输入要发送到设备的文字…" autocomplete="off" maxlength="2000">
        <button id="pasteBtn" title="从剪贴板粘贴">粘贴</button>
        <button id="sendTextBtn" class="primary">发送</button>
      </div>
    </div>
  </footer>
  <div id="overlay" class="overlay">
    <div class="overlay-card">
      <div class="spinner" id="spinner"></div>
      <div class="overlay-title" id="ovTitle">正在连接…</div>
      <div class="overlay-sub" id="ovSub">正在读取分享信息</div>
      <button id="retryBtn" class="primary hidden">重新连接</button>
    </div>
  </div>
  <div id="toast" class="toast"></div>
</div>
<script>
(function(){
  'use strict';
  var q = new URLSearchParams(location.search);
  var token = q.get('t') || q.get('token') || '';
  var el = function(id){ return document.getElementById(id); };
  var ws = null, info = null, readyData = null;
  var devicesMap = new Map(), activeIds = [], selectedTarget = '';
  var allowControl = false, isGroup = false, canManageActive = false;
  var status = 'loading', manualStop = false, reconnectTimer = null, reconnectAttempts = 0;
  var expiryAt = 0, expiryTimer = null, landscape = false;
  var canvases = new Map(), drawState = new Map(), toastTimer = null;
  var lastMoveSent = 0;

  function showOverlay(title, sub, opts){
    opts = opts || {};
    el('ovTitle').textContent = title || '';
    el('ovSub').textContent = sub || '';
    el('spinner').classList.toggle('hidden', opts.spinner === false);
    el('retryBtn').classList.toggle('hidden', opts.retry !== true);
    el('overlay').classList.remove('hidden');
  }
  function hideOverlay(){ el('overlay').classList.add('hidden'); }
  function toast(msg){
    var t = el('toast'); if(!t) return;
    t.textContent = msg; t.classList.add('show');
    clearTimeout(toastTimer); toastTimer = setTimeout(function(){ t.classList.remove('show'); }, 2200);
  }
  function setPermPill(text, cls){ var p = el('permPill'); p.textContent = text; p.className = 'pill ' + (cls || ''); }
  function sendJson(obj){ try { if(ws && ws.readyState === 1) ws.send(JSON.stringify(obj)); } catch(e){} }

  function startExpiry(data){
    clearInterval(expiryTimer);
    if(data && data.remainingSec !== null && data.remainingSec !== undefined){
      expiryAt = Date.now() + Math.max(0, Number(data.remainingSec)) * 1000;
    } else if(data && data.expiresAt){
      var ms = Date.parse(data.expiresAt); expiryAt = isNaN(ms) ? 0 : ms;
    } else { expiryAt = 0; }
    updateExpirePill();
    expiryTimer = setInterval(updateExpirePill, 1000);
  }
  function updateExpirePill(){
    var p = el('expirePill');
    if(!expiryAt){ p.textContent = '不过期'; p.className = 'pill ghost'; return; }
    var remain = expiryAt - Date.now();
    if(remain <= 0){
      p.textContent = '已过期'; p.className = 'pill bad';
      if(status === 'ready' || status === 'reconnecting' || status === 'pending'){
        manualStop = true; status = 'expired'; clearTimeout(reconnectTimer); closeWs();
        showOverlay('分享链接已过期', '请联系分享者在电脑端重新启动网页分享。', {spinner:false, retry:false});
        setPermPill('已过期', 'bad'); updateControls();
      }
      return;
    }
    var sec = Math.floor(remain / 1000);
    var h = Math.floor(sec / 3600), m = Math.floor((sec % 3600) / 60), s = sec % 60;
    p.textContent = '剩余 ' + (h > 0 ? h + ':' : '') + String(m).padStart(2,'0') + ':' + String(s).padStart(2,'0');
    p.className = 'pill' + (remain < 60000 ? ' warn' : ' ghost');
  }

  function closeWs(){
    if(ws){ try { ws.onclose = null; ws.onmessage = null; ws.onerror = null; ws.close(); } catch(e){} ws = null; }
  }
  function boot(){
    manualStop = false; reconnectAttempts = 0;
    clearTimeout(reconnectTimer);
    clearInterval(expiryTimer); expiryAt = 0;
    closeWs(); status = 'loading'; readyData = null;
    hideControlsAndPool();
    el('wall').innerHTML = ''; canvases.clear(); drawState.clear();
    setPermPill('连接中…', '');
    if(!token){
      showOverlay('无法打开分享', '链接缺少访问令牌，请向分享者重新获取链接。', {spinner:false, retry:false});
      return;
    }
    showOverlay('正在连接…', '正在读取分享信息', {spinner:true});
    fetch('/api/info?t=' + encodeURIComponent(token), {cache:'no-store'}).then(function(r){ return r.json(); }).then(function(data){
      if(!data || !data.ok){
        showOverlay('无法打开分享', (data && data.message) || '分享链接无效或已过期', {spinner:false, retry:false});
        setPermPill('链接无效', 'bad');
        return;
      }
      info = data;
      el('groupTitle').textContent = data.group || 'hdckit 网页投屏';
      el('subTitle').textContent = (data.isGroup ? '设备组同屏' : '单设备投屏') + (data.needApproval ? ' · 需要主机确认' : '');
      setPermPill(data.readOnly ? '仅查看' : '可控制', data.readOnly ? 'warn' : 'ok');
      startExpiry(data);
      connectWs();
    }).catch(function(){
      showOverlay('无法连接主机', '请确认电脑端网页分享仍在运行，且当前设备与电脑处于同一局域网。', {spinner:false, retry:true});
      setPermPill('连接失败', 'bad');
    });
  }

  function connectWs(){
    closeWs(); status = 'connecting';
    var proto = location.protocol === 'https:' ? 'wss:' : 'ws:';
    var u = proto + '//' + location.host + '/api/ws?t=' + encodeURIComponent(token);
    if(readyData && !isGroup && activeIds.length === 1) u += '&id=' + encodeURIComponent(activeIds[0]);
    try { ws = new WebSocket(u); } catch(e){
      showOverlay('无法连接主机', '浏览器不支持 WebSocket 或地址无效。', {spinner:false, retry:true}); return;
    }
    ws.binaryType = 'blob';
    ws.onmessage = function(ev){
      if(typeof ev.data === 'string'){
        try { handleJson(JSON.parse(ev.data)); } catch(e){}
      } else { handleBinary(ev.data); }
    };
    ws.onerror = function(){};
    ws.onclose = function(ev){ handleSocketClosed(ev); };
  }

  function showExpired(){
    manualStop = true; status = 'expired'; clearTimeout(reconnectTimer); closeWs();
    showOverlay('分享链接已过期', '请联系分享者在电脑端重新启动网页分享。', {spinner:false, retry:false});
    setPermPill('已过期', 'bad'); updateControls();
  }
  function handleSocketClosed(ev){
    if(manualStop) return;
    if(expiryAt && Date.now() >= expiryAt - 1000){ showExpired(); return; }
    var code = ev && ev.code;
    if(code === 4001 || code === 4002 || code === 4003 || code === 4004){
      manualStop = true; status = 'denied';
      var m = code === 4001 ? '分享链接无效或已过期' : code === 4002 ? '分享者拒绝了本次访问，或审批超时' : code === 4003 ? (info && info.max ? '观看人数已达上限（' + info.max + ' 人）' : '观看人数已达上限') : '设备已停止分享';
      clearTimeout(reconnectTimer); reconnectTimer = null;
      showOverlay('无法继续观看', m, {spinner:false, retry:false});
      setPermPill('已断开', 'bad'); updateControls();
      return;
    }
    if((status === 'ready' || status === 'reconnecting') && reconnectAttempts < 4){
      if(status === 'ready') reconnectAttempts = 1; else reconnectAttempts++;
      status = 'reconnecting';
      showOverlay('连接已断开', '正在尝试重新连接（第 ' + reconnectAttempts + ' 次）…', {spinner:true, retry:true});
      clearTimeout(reconnectTimer);
      reconnectTimer = setTimeout(function(){
        fetch('/api/info?t=' + encodeURIComponent(token), {cache:'no-store'}).then(function(r){ return r.json(); }).then(function(data){
          if(!data || !data.ok){
            manualStop = true; status = 'denied';
            showOverlay('无法继续观看', (data && data.message) || '分享已停止或链接已过期', {spinner:false, retry:false});
            setPermPill('已断开', 'bad'); updateControls(); return;
          }
          info = data; startExpiry(data);
          if(status === 'expired') return;
          connectWs();
        }).catch(function(){ handleSocketClosed({code:1006}); });
      }, 900 * reconnectAttempts);
      return;
    }
    if(status === 'denied' || status === 'error' || status === 'expired') return;
    var wasReconnecting = status === 'reconnecting';
    manualStop = true; status = 'denied';
    showOverlay('连接已断开', wasReconnecting ? '已尝试多次重新连接，仍无法连接到电脑端分享服务。' : '无法连接到电脑端分享服务，请确认分享仍在运行。', {spinner:false, retry:true});
    setPermPill('已断开', 'bad'); updateControls();
  }

  function handleJson(msg){
    if(!msg || !msg.type) return;
    switch(msg.type){
      case 'pending':
        status = 'pending';
        showOverlay('等待主机确认连接…', '请在电脑端 hdckit 弹窗中点击“允许”\n（' + (msg.timeoutSec || (info && info.approvalTimeoutSec) || 60) + ' 秒内有效）', {spinner:true});
        setPermPill('待确认', 'warn');
        break;
      case 'ready':
        status = 'ready'; readyData = msg;
        allowControl = msg.canControl !== false;
        isGroup = !!msg.isGroup;
        canManageActive = !!msg.canManageActive;
        devicesMap = new Map((msg.devices || []).map(function(d){ return [String(d.id), d]; }));
        activeIds = (msg.active || []).map(String);
        if(isGroup && activeIds.length === 0) activeIds = Array.from(devicesMap.keys()).slice(0, 3);
        if(!isGroup) activeIds = activeIds.slice(0, 1);
        if(activeIds.indexOf(selectedTarget) < 0) selectedTarget = activeIds[0] || '';
        el('groupTitle').textContent = msg.group || el('groupTitle').textContent;
        setPermPill(allowControl ? '完整控制' : '仅查看 · 只读', allowControl ? 'ok' : 'warn');
        el('subTitle').textContent = (isGroup ? '设备组同屏' : '单设备投屏') + ' · ' + activeIds.length + ' 台在屏' + (allowControl ? ' · 可触控操作' : ' · 不可远程控制');
        startExpiry(msg);
        if(status === 'expired'){ updateControls(); break; }
        hideOverlay();
        reconnectAttempts = 0;
        buildWall(); updatePool(); updateControls();
        break;
      case 'denied':
        manualStop = true; status = 'denied';
        showOverlay('本次访问未通过', msg.message || '分享者拒绝了本次连接请求。', {spinner:false, retry:true});
        setPermPill('已拒绝', 'bad'); closeWs(); updateControls();
        break;
      case 'error':
        if(msg.code === 'read_only' || msg.code === 'no_device'){
          toast(msg.message || '操作未允许'); break;
        }
        manualStop = true; status = 'error';
        showOverlay('无法继续观看', msg.message || '分享已结束', {spinner:false, retry:false});
        setPermPill('错误', 'bad'); updateControls();
        break;
      case 'control-denied':
        toast(msg.message || '当前为仅查看模式，不能远程控制');
        break;
    }
  }

  function stageEl(){ return el('stage'); }
  function updatePool(){
    var bar = el('poolBar'), pool = el('pool');
    if(!isGroup || !readyData || !readyData.devices || readyData.devices.length <= 1){ bar.classList.add('hidden'); return; }
    bar.classList.remove('hidden');
    el('poolTitle').textContent = '同屏设备（' + activeIds.length + '/3）' + (canManageActive ? ' · 可勾选切换' : ' · 分享者已固定画面');
    pool.innerHTML = '';
    (readyData.devices || []).forEach(function(d){
      var id = String(d.id);
      var lab = document.createElement('label');
      lab.className = 'pool-item' + (activeIds.indexOf(id) >= 0 ? ' active' : '');
      var cb = document.createElement('input'); cb.type = 'checkbox'; cb.value = id; cb.checked = activeIds.indexOf(id) >= 0; cb.disabled = !canManageActive;
      cb.onchange = function(){
        var ids = Array.from(pool.querySelectorAll('input:checked')).map(function(x){ return x.value; });
        if(ids.length === 0){ cb.checked = true; toast('至少保留一台同屏设备'); return; }
        if(ids.length > 3){ cb.checked = false; toast('最多同时展示 3 台设备'); return; }
        sendJson({type:'set-active', ids:ids});
      };
      var span = document.createElement('span'); span.textContent = d.name || id;
      lab.appendChild(cb); lab.appendChild(span); pool.appendChild(lab);
    });
  }
  function hideControlsAndPool(){
    el('controls').classList.add('hidden'); el('poolBar').classList.add('hidden');
    el('targetSel').classList.add('hidden');
  }
  function updateControls(){
    var show = status === 'ready' && allowControl;
    el('controls').classList.toggle('hidden', !show);
    var ts = el('targetSel');
    if(status === 'ready' && isGroup && activeIds.length > 1){
      ts.classList.remove('hidden'); ts.innerHTML = '';
      activeIds.forEach(function(id){
        var d = devicesMap.get(id) || {name:id};
        var o = document.createElement('option'); o.value = id; o.textContent = '控制：' + (d.name || id); ts.appendChild(o);
      });
      ts.value = selectedTarget;
    } else ts.classList.add('hidden');
    if(status === 'ready' && isGroup) updatePool(); else if(status !== 'ready') el('poolBar').classList.add('hidden');
  }
  function selectTarget(id){
    if(!id || activeIds.indexOf(id) < 0) return;
    selectedTarget = id;
    el('targetSel').value = id;
    document.querySelectorAll('.screen-card').forEach(function(c){ c.classList.toggle('target', c.dataset.id === id); });
  }
  function buildWall(){
    var wall = el('wall'); wall.innerHTML = ''; canvases.clear(); drawState.clear();
    stageEl().className = 'stage ' + (isGroup ? 'group' : 'single');
    activeIds.forEach(function(id){
      var d = devicesMap.get(id) || {id:id, name:id, mode:'jpeg'};
      var card = document.createElement('div'); card.className = 'screen-card' + (id === selectedTarget ? ' target' : ''); card.dataset.id = id;
      var head = document.createElement('div'); head.className = 'screen-head';
      var name = document.createElement('span'); name.className = 'dev-name'; name.textContent = d.name || id;
      var meta = document.createElement('span'); meta.className = 'dev-meta'; meta.textContent = (d.mode === 'h264' ? 'H.264' : 'JPEG') + ' · 点击画面可控制';
      head.appendChild(name); head.appendChild(meta);
      var wrap = document.createElement('div'); wrap.className = 'canvas-wrap';
      var canvas = document.createElement('canvas'); canvas.className = 'screen-canvas'; canvas.dataset.id = id;
      canvas.addEventListener('pointerdown', onPointerDown);
      canvas.addEventListener('pointermove', onPointerMove);
      canvas.addEventListener('pointerup', onPointerUp);
      canvas.addEventListener('pointercancel', onPointerUp);
      canvas.addEventListener('contextmenu', function(e){ e.preventDefault(); });
      wrap.appendChild(canvas); card.appendChild(head); card.appendChild(wrap);
      if(isGroup) card.addEventListener('pointerdown', function(){ selectTarget(id); });
      wall.appendChild(card); canvases.set(id, canvas); drawState.set(canvas, {busy:false, pending:null});
    });
  }

  function drawJpeg(canvas, blob){
    var st = drawState.get(canvas); if(!st) return;
    if(st.busy){ st.pending = blob; return; }
    st.busy = true;
    var finish = function(){ st.busy = false; if(st.pending){ var b = st.pending; st.pending = null; drawJpeg(canvas, b); } };
    if(window.createImageBitmap){
      createImageBitmap(blob).then(function(bmp){
        try {
          if(canvas.width !== bmp.width || canvas.height !== bmp.height){ canvas.width = bmp.width; canvas.height = bmp.height; }
          var ctx = canvas.getContext('2d', {alpha:false});
          ctx.drawImage(bmp, 0, 0);
          if(bmp.close) bmp.close();
        } catch(e){} finally { finish(); }
      }).catch(finish);
    } else {
      var url = URL.createObjectURL(blob);
      var img = new Image();
      img.onload = function(){
        try { if(canvas.width !== img.naturalWidth || canvas.height !== img.naturalHeight){ canvas.width = img.naturalWidth; canvas.height = img.naturalHeight; } canvas.getContext('2d', {alpha:false}).drawImage(img, 0, 0); } catch(e){}
        URL.revokeObjectURL(url); finish();
      };
      img.onerror = function(){ URL.revokeObjectURL(url); finish(); };
      img.src = url;
    }
  }
  function handleBinary(blob){
    if(status !== 'ready' || !readyData || !activeIds.length) return;
    if(isGroup){
      blob.arrayBuffer().then(function(buf){
        var arr = new Uint8Array(buf); if(arr.length < 2) return;
        var id = activeIds[arr[0]]; if(!id) return;
        var canvas = canvases.get(id); if(!canvas) return;
        drawJpeg(canvas, new Blob([arr.subarray(1)], {type:'image/jpeg'}));
      }).catch(function(){});
    } else {
      var canvas = canvases.get(activeIds[0]); if(canvas) drawJpeg(canvas, blob);
    }
  }

  function normPoint(e, canvas){
    var r = canvas.getBoundingClientRect();
    if(r.width <= 0 || r.height <= 0) return {x:0, y:0};
    return {x: Math.min(1, Math.max(0, (e.clientX - r.left) / r.width)), y: Math.min(1, Math.max(0, (e.clientY - r.top) / r.height))};
  }
  function targetIdFor(canvas){ return isGroup ? (selectedTarget || canvas.dataset.id) : activeIds[0]; }
  function sendTouch(action, p, canvas){
    if(!allowControl || status !== 'ready') return;
    var msg = {type:'touch', action:action, x:p.x, y:p.y};
    var tid = targetIdFor(canvas); if(isGroup && tid) msg.deviceId = tid;
    sendJson(msg);
  }
  var pointers = new WeakMap();
  var lastMoveTs = 0;
  function onPointerDown(e){
    if(!allowControl || status !== 'ready') return;
    if(e.button !== undefined && e.button !== 0) return;
    var canvas = e.currentTarget;
    if(isGroup) selectTarget(canvas.dataset.id);
    e.preventDefault();
    try { canvas.setPointerCapture(e.pointerId); } catch(err){}
    var p = normPoint(e, canvas);
    var rec = {id:e.pointerId, start:p, last:p, moved:false, downSent:false, timer:null, canvas:canvas};
    rec.timer = setTimeout(function(){
      if(!rec.moved && rec.downSent === false && pointers.get(canvas) === rec){
        rec.downSent = true; sendTouch('down', rec.start, canvas);
      }
    }, 80);
    pointers.set(canvas, rec);
  }
  function onPointerMove(e){
    var canvas = e.currentTarget; var rec = pointers.get(canvas);
    if(!rec || rec.id !== e.pointerId) return;
    e.preventDefault();
    var p = normPoint(e, canvas);
    var r = canvas.getBoundingClientRect();
    var dx = (p.x - rec.start.x) * r.width, dy = (p.y - rec.start.y) * r.height;
    rec.last = p;
    if(dx * dx + dy * dy > 64){
      if(!rec.moved){
        rec.moved = true; clearTimeout(rec.timer);
        if(!rec.downSent){ rec.downSent = true; sendTouch('down', rec.start, canvas); }
      }
      var now = Date.now();
      if(now - lastMoveTs >= 18){ lastMoveTs = now; sendTouch('move', p, canvas); }
    }
  }
  function onPointerUp(e){
    var canvas = e.currentTarget; var rec = pointers.get(canvas);
    if(!rec || rec.id !== e.pointerId) return;
    e.preventDefault(); clearTimeout(rec.timer); pointers.delete(canvas);
    var p = rec.last || rec.start;
    if(rec.downSent){
      sendTouch('up', p, canvas);
    } else if(!rec.moved){
      sendTouch('down', rec.start, canvas);
      setTimeout(function(){ sendTouch('up', rec.start, canvas); }, 35);
    }
  }

  el('targetSel').onchange = function(e){ selectTarget(e.target.value); };
  document.querySelectorAll('[data-key]').forEach(function(btn){
    btn.addEventListener('click', function(){
      if(status !== 'ready' || !allowControl) return;
      var msg = {type:'key', key: btn.dataset.key};
      var tid = isGroup ? selectedTarget : activeIds[0]; if(isGroup && tid) msg.deviceId = tid;
      sendJson(msg);
    });
  });
  el('rotateBtn').onclick = function(){
    if(status !== 'ready' || !allowControl) return;
    landscape = !landscape;
    var msg = {type:'rotate', landscape:landscape};
    var tid = isGroup ? selectedTarget : activeIds[0]; if(isGroup && tid) msg.deviceId = tid;
    sendJson(msg); toast(landscape ? '已请求横屏显示' : '已请求竖屏显示');
  };
  function sendText(){
    if(status !== 'ready' || !allowControl) return;
    var inp = el('textInput'); var text = inp.value;
    if(!text){ toast('请输入要发送的文字'); return; }
    var msg = {type:'text', text:text};
    var tid = isGroup ? selectedTarget : activeIds[0]; if(isGroup && tid) msg.deviceId = tid;
    sendJson(msg); inp.value = ''; toast('文字已发送');
  }
  el('sendTextBtn').onclick = sendText;
  el('textInput').addEventListener('keydown', function(e){ if(e.key === 'Enter'){ e.preventDefault(); sendText(); } });
  el('pasteBtn').onclick = function(){
    if(navigator.clipboard && navigator.clipboard.readText){
      navigator.clipboard.readText().then(function(t){ el('textInput').value = t || ''; }).catch(function(){ toast('浏览器限制读取剪贴板，请手动粘贴到输入框'); });
    } else toast('当前浏览器不支持读取剪贴板，请手动粘贴到输入框');
  };
  el('retryBtn').onclick = function(){ boot(); };
  el('fullBtn').onclick = function(){
    if(document.fullscreenElement){ try { document.exitFullscreen(); } catch(e){} }
    else { try { document.documentElement.requestFullscreen(); } catch(e){} }
  };
  document.addEventListener('fullscreenchange', function(){ el('fullBtn').textContent = document.fullscreenElement ? '🗗' : '⛶'; });
  document.addEventListener('contextmenu', function(e){ if(e.target && e.target.classList && e.target.classList.contains('screen-canvas')) e.preventDefault(); });
  window.addEventListener('beforeunload', function(){ manualStop = true; closeWs(); });
  boot();
})();
</script>
</body>
</html>
""";
}