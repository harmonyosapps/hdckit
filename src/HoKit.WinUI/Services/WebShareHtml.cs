namespace HoKit.WinUI.Services;

internal static class WebShareHtml
{
    public const string Page = """
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1,maximum-scale=1,user-scalable=no">
<title>hdckit 网页投屏</title>
<style>
*{box-sizing:border-box;-webkit-tap-highlight-color:transparent}
html,body{margin:0;height:100%;background:#0b0e14;color:#e8ecf4;font-family:-apple-system,"Segoe UI","PingFang SC","Microsoft YaHei",sans-serif;overflow:hidden}
#app{display:flex;flex-direction:column;height:100%}
header{display:flex;align-items:center;gap:10px;padding:8px 12px;background:#121826;border-bottom:1px solid #232c3d;font-size:13px;flex:none}
header .logo{width:22px;height:22px;border-radius:6px;background:#4F8CFF;display:flex;align-items:center;justify-content:center;font-weight:700;color:#fff;font-size:13px}
header .grow{flex:1}
select,button{background:#1b2334;color:#e8ecf4;border:1px solid #2c3750;border-radius:7px;padding:6px 10px;font-size:12px}
button:active{background:#2a3a5a}
#status{font-size:11px;color:#8b96ab}
#stage{flex:1;position:relative;display:flex;align-items:center;justify-content:center;overflow:hidden;touch-action:none;background:radial-gradient(circle at 50% 40%,#141b2c,#090c12 70%)}
canvas{max-width:100%;max-height:100%;object-fit:contain;border-radius:6px;box-shadow:0 8px 40px rgba(0,0,0,.55);touch-action:none;background:#000}
#overlay{position:absolute;inset:0;display:flex;align-items:center;justify-content:center;background:rgba(8,11,18,.82);flex-direction:column;gap:14px;font-size:14px;text-align:center;padding:24px}
#overlay.hidden{display:none}
.spinner{width:28px;height:28px;border:3px solid #2c3750;border-top-color:#4F8CFF;border-radius:50%;animation:spin 1s linear infinite}
@keyframes spin{to{transform:rotate(360deg)}}
footer{display:flex;gap:8px;align-items:center;justify-content:center;flex-wrap:wrap;padding:8px 10px;background:#121826;border-top:1px solid #232c3d;flex:none}
footer button{padding:8px 13px;font-size:13px}
footer input{background:#1b2334;color:#e8ecf4;border:1px solid #2c3750;border-radius:7px;padding:7px 10px;font-size:13px;width:150px;outline:none}
footer input:focus{border-color:#4F8CFF}
.pill{font-size:11px;padding:3px 8px;border-radius:10px;background:#1e3a2b;color:#6ee7a0}
@media (max-width:560px){footer{gap:6px;padding:6px}footer button{padding:7px 9px;font-size:12px}footer input{width:110px}}
</style>
</head>
<body>
<div id="app">
  <header>
    <div class="logo">H</div>
    <b>hdckit 网页投屏</b>
    <span id="group" style="color:#8b96ab"></span>
    <span class="grow"></span>
    <select id="device"></select>
    <span class="pill" id="status">连接中…</span>
  </header>
  <div id="stage">
    <canvas id="cv" width="1080" height="2340"></canvas>
    <div id="overlay"><div class="spinner"></div><div id="overlayText">正在连接设备…</div><button id="reconnect" style="display:none">重新连接</button></div>
  </div>
  <footer>
    <button data-key="back">◀ 返回</button>
    <button data-key="home">● 主页</button>
    <button data-key="recent">▣ 最近</button>
    <button data-key="power">⏻ 电源</button>
    <button data-key="volup">音量＋</button>
    <button data-key="voldown">音量－</button>
    <button id="rotate">⟳ 旋转</button>
    <input id="textbox" placeholder="输入文字发送" enterkeyhint="send">
    <button id="sendText">发送</button>
  </footer>
</div>
<script>
const q=new URLSearchParams(location.search);
const token=q.get('t')||'';
const cv=document.getElementById('cv'), ctx=cv.getContext('2d');
const overlay=document.getElementById('overlay'), overlayText=document.getElementById('overlayText'), recon=document.getElementById('reconnect');
const statusEl=document.getElementById('status'), deviceSel=document.getElementById('device');
let ws=null, img=new Image(), pendingFrame=false, lastUrl=null, deviceId=q.get('id')||'', devices=[], landscape=false, connected=false;
function setStatus(t){statusEl.textContent=t}
async function loadInfo(){
  try{
    const r=await fetch('/api/info?t='+encodeURIComponent(token));
    const info=await r.json();
    document.getElementById('group').textContent=info.group?('· '+info.group):'';
    if(!info.ok||!info.devices||info.devices.length===0){showOverlay('分享链接无效或已结束',true);return false;}
    devices=info.devices;
    deviceSel.innerHTML='';
    devices.forEach(d=>{const o=document.createElement('option');o.value=d.id;o.textContent=d.name;deviceSel.appendChild(o);});
    if(!deviceId||!devices.some(d=>d.id===deviceId)) deviceId=devices[0].id;
    deviceSel.value=deviceId;
    return true;
  }catch(e){showOverlay('无法连接分享服务：'+e.message,true);return false;}
}
function showOverlay(t,retry){overlay.classList.remove('hidden');overlayText.textContent=t;recon.style.display=retry?'inline-block':'none';document.querySelector('.spinner').style.display=retry?'none':'block';}
function hideOverlay(){overlay.classList.add('hidden');}
function drawFrame(blob){
  const url=URL.createObjectURL(blob);
  img.onload=function(){ if(cv.width!==img.naturalWidth||cv.height!==img.naturalHeight){cv.width=img.naturalWidth;cv.height=img.naturalHeight;} ctx.drawImage(img,0,0); URL.revokeObjectURL(url); pendingFrame=false; hideOverlay(); };
  img.onerror=function(){URL.revokeObjectURL(url);pendingFrame=false;};
  img.src=url;
}
function connectWs(){
  try{if(ws){ws.onclose=null;ws.close();}}catch(e){}
  connected=false; showOverlay('正在连接设备…',false);
  const proto=location.protocol==='https:'?'wss://':'ws://';
  ws=new WebSocket(proto+location.host+'/api/ws?t='+encodeURIComponent(token)+'&id='+encodeURIComponent(deviceId));
  ws.binaryType='blob';
  ws.onopen=function(){setStatus('等待画面…');};
  ws.onmessage=function(ev){
    if(typeof ev.data==='string'){
      try{const m=JSON.parse(ev.data);
        if(m.type==='ready'){connected=true;setStatus('已连接 · '+(m.device||''));}
        else if(m.type==='denied'){showOverlay('分享者拒绝了本次访问',true);setStatus('已拒绝');}
      }catch(e){}
    }else{
      if(pendingFrame) return; pendingFrame=true; drawFrame(ev.data);
    }
  };
  ws.onclose=function(){ if(connected){setStatus('连接已断开');} connected=false; setTimeout(()=>{ if(!ws||ws.readyState>1) connectWs(); },1500); };
  ws.onerror=function(){setStatus('连接异常');};
}
function send(obj){ if(ws&&ws.readyState===1) ws.send(JSON.stringify(obj)); }
function pos(ev){
  const r=cv.getBoundingClientRect();
  const cx=(ev.clientX-r.left)/r.width, cy=(ev.clientY-r.top)/r.height;
  return {x:Math.min(1,Math.max(0,cx)), y:Math.min(1,Math.max(0,cy))};
}
let touching=false, downTime=0, downPos=null, moved=false, dragTimer=null;
cv.addEventListener('pointerdown',function(ev){ if(!connected)return; ev.preventDefault(); cv.setPointerCapture(ev.pointerId); touching=true; moved=false; downTime=Date.now(); downPos=pos(ev); clearTimeout(dragTimer); dragTimer=setTimeout(()=>{ if(touching&&!moved&&downPos){ send({type:'touch',action:'down',x:downPos.x,y:downPos.y}); } },90); });
cv.addEventListener('pointermove',function(ev){ if(!touching||!connected)return; const p=pos(ev); if(downPos&&(Math.abs(p.x-downPos.x)*cv.clientWidth+Math.abs(p.y-downPos.y)*cv.clientHeight)>8){ if(!moved){ moved=true; clearTimeout(dragTimer); send({type:'touch',action:'down',x:downPos.x,y:downPos.y}); } send({type:'touch',action:'move',x:p.x,y:p.y}); } });
cv.addEventListener('pointerup',function(ev){ if(!touching)return; touching=false; clearTimeout(dragTimer); const p=pos(ev); if(!connected)return; if(moved){ send({type:'touch',action:'up',x:p.x,y:p.y}); } else if(downPos){ // 轻点
    const dx=Math.abs(p.x-downPos.x)*cv.clientWidth, dy=Math.abs(p.y-downPos.y)*cv.clientHeight;
    if(dx+dy>18){ send({type:'swipe',x1:downPos.x,y1:downPos.y,x2:p.x,y2:p.y}); }
    else if(Date.now()-downTime<90){ send({type:'touch',action:'down',x:p.x,y:p.y}); setTimeout(()=>send({type:'touch',action:'up',x:p.x,y:p.y}),40); }
    else { send({type:'touch',action:'up',x:p.x,y:p.y}); }
  } });
cv.addEventListener('pointercancel',function(){ touching=false; clearTimeout(dragTimer); });
cv.addEventListener('contextmenu',e=>e.preventDefault());
document.querySelectorAll('footer button[data-key]').forEach(b=>b.addEventListener('click',()=>send({type:'key',key:b.dataset.key})));
document.getElementById('rotate').addEventListener('click',()=>{landscape=!landscape;send({type:'rotate',landscape});});
document.getElementById('sendText').addEventListener('click',()=>{const el=document.getElementById('textbox');if(el.value){send({type:'text',text:el.value});el.value='';}});
document.getElementById('textbox').addEventListener('keydown',e=>{if(e.key==='Enter'){e.preventDefault();document.getElementById('sendText').click();}});
deviceSel.addEventListener('change',()=>{deviceId=deviceSel.value;connectWs();});
recon.addEventListener('click',async()=>{ if(await loadInfo()) connectWs(); });
(async function(){ if(await loadInfo()) connectWs(); })();
</script>
</body>
</html>
""";
}