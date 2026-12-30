'use strict';
const $ = id => document.getElementById(id);
const all = selector => Array.from(document.querySelectorAll(selector));
const bridge = window.chrome.webview;
const send = (type, data = {}) => bridge.postMessage({type,...data});
const icons = {
  pause:'M8 5v14M16 5v14',
  tiles:'M3 3h7v7H3z M14 3h7v7h-7z M3 14h7v7H3z M14 14h7v7h-7z',
  route:'M3 6h6m6 12h6 M6 3l3 3-3 3 M18 15l3 3-3 3 M9 6h5a4 4 0 0 1 0 8H8a4 4 0 0 0 0 8',
  mic:'M9 5a3 3 0 0 1 6 0v7a3 3 0 0 1-6 0z M5 10v2a7 7 0 0 0 14 0v-2 M12 19v3 M9 22h6',
  speakers:'M5 2h14a1 1 0 0 1 1 1v18a1 1 0 0 1-1 1H5a1 1 0 0 1-1-1V3a1 1 0 0 1 1-1 M12 11a4 4 0 1 1-.01 0z M12 6a.6.6 0 1 1-.01 0z',
  sliders:'M3 5h4m4 0h10M3 12h10m4 0h4M3 19h5m4 0h9 M7 3h4v4H7z M13 10h4v4h-4z M8 17h4v4h-4z',
  terminal:'M3 4h18v16H3z M7 9l3 3-3 3m6 0h4',
  wifi:'M2 8a16 16 0 0 1 20 0M5 12a11 11 0 0 1 14 0M8.5 16a6 6 0 0 1 7 0M12 20h.01',
  power:'M12 2v10 M6 5a9 9 0 1 0 12 0',
  play:'M6 4v16l14-8z',stop:'M5 5h14v14H5z',search:'M18 10a7.5 7.5 0 1 1-15 0 7.5 7.5 0 1 1 15 0 M16 16l5 5',
  wave:'M2 11v2M6 7v10M10 3v18M14 8v8M18 6v12M22 11v2',
  ping:'M2 12h20M7 7l-5 5 5 5M17 7l5 5-5 5',stack:'M2 7l10-5 10 5-10 5z M2 12l10 5 10-5M2 17l10 5 10-5',
  aim:'M21 12a9 9 0 1 1-18 0 9 9 0 1 1 18 0 M12 1v5 M12 18v5 M1 12h5 M18 12h5 M12 12h.1',
  pulse:'M2 12h5l3-9 4 18 3-9h5',laptop:'M4 5h16v12H4z M2 20h20',
  reset:'M3 10a9 9 0 1 1 2 8 M3 4v6h6',refresh:'M3 10a9 9 0 0 1 16-4l2 3m0-6v6h-6M21 14a9 9 0 0 1-16 4l-2-3m0 6v-6h6',
  arrow:'M3 12h18m-6-6 6 6-6 6',shield:'M12 2l8 3v7q0 6-8 10-8-4-8-10V5zM8 12l3 3 5-6',
  copy:'M8 8h13v13H8zM4 16H3V3h13v1',x:'M5 5l14 14M19 5 5 19',add:'M5 12h14M12 5v14'
};
function el(tag, text='', cls=''){
  const e=document.createElement(tag);e.className=cls;e.textContent=text;return e;
}
function symbol(name){
  const ns='http://www.w3.org/2000/svg', svg=document.createElementNS(ns,'svg'), p=document.createElementNS(ns,'path');
  for (const [a,v] of Object.entries({viewBox:'0 0 24 24',fill:['play','stop'].includes(name)?'currentColor':'none',stroke:'currentColor','stroke-width':1.7,'stroke-linecap':'round','stroke-linejoin':'round','aria-hidden':'true'}))svg.setAttribute(a,v);
  p.setAttribute('d',icons[name]);svg.append(p);return svg;
}
function label(node, name, text){
  if(node.dataset.icon===name && node.textContent===text)return;
  node.dataset.icon=name;node.replaceChildren(symbol(name),document.createTextNode(text));
}
all('[data-icon]').forEach(n=>n.prepend(symbol(n.dataset.icon)));
const number=(v,d=0)=>Number.isFinite(v)?v.toFixed(d):'—';
const signed=n=>n>0?'+'+n:String(n);
const active=()=>state.routes.find(r=>r.key===$('target').value)||state.routes[0];
let config={lastMode:'Host',profiles:[],knownHosts:[]}, devices=[], mics=[], found=null;
let state={running:false,routes:[],link:{}}, busy=false, scanning=false, page='overview', plot='peak';
let toastTimer, graphCache='', lastRoutes='', lastPeers='', points=[], dragging=false, pending=null, resultKey='';
let addressSet=false;
function showPage(id){
  page=id;
  all('section').forEach(s=>s.hidden=s.id!==id);
  all('nav button').forEach(b=>{
    const selected=b.dataset.page===id;
    b.classList.toggle('active',selected); b.setAttribute('aria-current',selected?'page':'false');
    if(selected)$('title').textContent=b.textContent;
  });
  $('listening').hidden=!state.measuring||id==='calibration';
  document.querySelector('main').scrollTop=0;
  if(id==='overview')draw(true);
  if(id==='activity')$('log').scrollTop=$('log').scrollHeight;
}
all('[data-page]').forEach(b=>{b.title=b.title||b.textContent;b.onclick=()=>showPage(b.dataset.page);});
all('[data-mode]').forEach(b=>b.onclick=()=>{send('set',{key:'lastMode',value:b.dataset.mode});showPage('overview');});
all('[data-refresh]').forEach(b=>b.onclick=()=>send('devices'));
all('[data-plot]').forEach(b=>b.onclick=()=>{plot=b.dataset.plot;draw(true);});
for(const id of ['firewall','logs','diagnostics','scan'])$(id).onclick=()=>send(id);
$('exit').onclick=()=>send('quit');
$('start').onclick=()=>{
  if(state.running)return send('stop');
  if(config.lastMode==='Client'&&!$('address').value.trim()){
    showPage('overview');$('address').focus();send('scan');return;
  }
  send('start',{host:$('address').value.trim()});
};
$('address').onkeydown=ev=>{if(ev.key==='Enter')$('start').click();};
$('test').onclick=()=>send(state.measuring?'cancel':'measure');
$('toast').querySelector('button').onclick=()=>$('toast').hidden=true;
function note(message,bad=false){
  $('toast').hidden=false;$('toast').classList.toggle('bad',bad);
  $('toast').querySelector('span').textContent=message;
  clearTimeout(toastTimer);toastTimer=setTimeout(()=>$('toast').hidden=true,bad?11000:4500);
}
all('[data-set]').forEach(n=>{
  n.onchange=()=>{
    if(n.type==='number'&&!n.checkValidity()){n.reportValidity();n.value=config[n.dataset.set];return;}
    const value=n.type==='checkbox'?n.checked:['number','range'].includes(n.type)?Math.round(+n.value):n.value;
    send('set',{key:n.dataset.set,value});
  };
  if(n.dataset.set==='volumePercent')n.oninput=()=>$('volume').textContent=n.value+'%';
});
const nativeMode=()=>config.sourceMode==='Player'||config.sourceMode==='Tab';
const duration=seconds=>Math.floor(seconds/60)+':'+String(Math.floor(seconds%60)).padStart(2,'0');
all('[data-source]').forEach(b=>b.onclick=()=>send('set',{key:'sourceMode',value:b.dataset.source}));
all('[data-browser]').forEach(b=>b.onclick=()=>send('browser',{value:b.dataset.browser}));
$('file').onclick=()=>send('file');
$('play').onclick=()=>send('play',{value:!state.host?.native?.playing});
let seeking=false;
$('seek').oninput=()=>{
  seeking=true;
  $('time').textContent=duration(+$('seek').value)+' / '+duration(+$('seek').max);
};
$('seek').onchange=()=>{seeking=false;send('seek',{value:+$('seek').value});};
$('seek').onblur=()=>seeking=false;
function renderSource(run,h,locked){
  const mode=config.sourceMode||'System', n=h?.native, test=config.testSignal&&config.testSignal!=='Off';
  for(const b of all('[data-source]')){
    b.classList.toggle('active',mode===b.dataset.source);
    b.setAttribute('aria-pressed',mode===b.dataset.source);
    b.disabled=busy||run;
    b.title=run?'Stop sharing to switch sources.':'';
  }
  $('fileDeck').hidden=mode!=='Player'||!!test;
  $('tabDeck').hidden=mode!=='Tab'||!!test;
  let help;
  if(test&&nativeMode()){
    help=config.testSignal+' selected. In Routing, set Test signal to Off to use this source.';
  }else if(mode==='Player'){
    const name=n?.name||state.trackName;
    $('track').textContent=name||'No file selected';$('track').title=name||'';
    $('file').disabled=busy;
    $('play').disabled=$('seek').disabled=busy||!run||!n?.name;
    label($('play'),n?.playing?'pause':'play',n?.playing?'Pause':'Play');
    if(!seeking){
      $('seek').max=n?.duration||1;$('seek').value=n?.position||0;
      $('time').textContent=duration(n?.position||0)+' / '+duration(n?.duration||0);
    }
    help=n?.error||(!run?'Open a file and start sharing. Both laptops buffer together without a virtual cable.':
      !n?.name?'Choose a local audio file on this laptop.':!locked?'Wait for Clock locked on both laptops before playing.':
      n.playing?'Pause or seek here to control both speakers.':'Press Play to start both speakers together.');
  }else if(mode==='Tab'){
    const live=n?.tabActive;
    all('[data-browser]').forEach(b=>b.disabled=busy||!run||!!live);
    $('tabStatus').textContent=live?'Tab live · '+n.bufferedMs+' ms buffered':'Share one tab';
    help=live?'Use the original tab to pause or seek. Keep the DualSync browser page open.':
      !run?'Start sharing, then open the browser that has your audio tab. No virtual cable needed.':
      'Open Edge or Chrome here. Choose Share tab audio, then select another tab with audio enabled.';
  }else{
    help=config.hostPlaysLocally?'Delayed playback uses a separate capture device. Check both devices in Routing.':
      'Shared Windows sound plays here first. Choose Audio file or Browser tab to delay both speakers without a virtual cable.';
  }
  $('sourceHelp').textContent=help;
  $('sourceHelp').classList.toggle('issue',!!n?.error||!!test);
}
function renderOptions(){
  for(const sel of all('[data-set$="DeviceId"],[data-set="microphoneId"]')){
    const key=sel.dataset.set, source=key==='microphoneId'?mics:key==='nativeDeviceId'?devices.filter(d=>!d.isVirtual):devices;
    const explicit=config.lastMode==='Host'&&!nativeMode()&&config.hostPlaysLocally&&['captureDeviceId','outputDeviceId'].includes(key);
    const def=source.find(x=>x.isDefault)?.name;
    sel.replaceChildren(new Option(explicit?'Select device…':key==='nativeDeviceId'?'Automatic · physical speakers':def?'Default · '+def:'Windows default',''));
    for(const d of source)sel.append(new Option(d.name,d.id));
    if(config[key]&&!source.some(d=>d.id===config[key]))sel.append(new Option('Unavailable · select a device',config[key]));
    sel.value=config[key]||'';
  }
}
function settings(){
  const host=config.lastMode==='Host';
  all('[data-mode]').forEach(b=>{b.classList.toggle('active',b.dataset.mode===config.lastMode);b.setAttribute('aria-pressed',b.dataset.mode===config.lastMode);});
  all('[data-host]').forEach(n=>n.hidden=!host);
  all('[data-client]').forEach(n=>n.hidden=host);
  $('remember').hidden=!nativeMode()||!config.autoDelay;
  $('systemPath').hidden=nativeMode();$('nativePath').hidden=!nativeMode();
  $('delayed').hidden=!config.hostPlaysLocally;$('directInfo').hidden=config.hostPlaysLocally;
  $('channelInfo').textContent=nativeMode()||config.hostPlaysLocally?'Left pairs with right. A receiver can override its side.':'Direct mode sends the opposite side to the receiver. Use Windows balance for this laptop.';
  $('volume').textContent=config.volumePercent+'%';
  $('routingTitle').textContent=host?'Host audio path':'Receiver audio path';
  label($('pathStart'),'laptop',host?(config.sourceMode==='Player'?'Audio file':config.sourceMode==='Tab'?'Browser tab':'Windows audio'):'Host');
  label($('pathMiddle'),'wave',host&&!nativeMode()&&config.hostPlaysLocally?'Capture':'DualSync');
  label($('pathEnd'),'speakers',host?(nativeMode()?'Both speakers':'Receivers'):'Your speaker');
  if(!addressSet){$('address').value=config.manualHost||'';addressSet=true;}
  renderOptions();
  for(const n of all('[data-set]')){
    const value=config[n.dataset.set];
    if(n.type==='checkbox')n.checked=value;
    else if(value!==undefined)n.value=value;
  }
  renderSaved();renderFound();render();
}
function renderFound(){
  const list=$('found');list.replaceChildren();
  if(scanning){list.textContent='Looking for hosts on your network…';return;}
  const seen=new Set();
  for(const h of [...(found||[]),...config.knownHosts]){
    const addr=(h.address.includes(':')?'['+h.address+']':h.address)+(h.port===config.port?'':':'+h.port);
    if(seen.has(addr))continue;
    const live=(found||[]).includes(h);seen.add(addr);
    const b=el('button',(live?'':'Recent · ')+h.name+(h.name===addr?'':' · '+addr));
    b.onclick=()=>{$('address').value=addr;$('start').focus();};
    list.append(b);
    if(seen.size===1&&live&&!$('address').value)$('address').value=addr;
  }
  if(found&&!found.length)list.prepend(el('span','No hosts found. Check the host is sharing or enter its IP.'));
}
function adjust(value){
  const r=active();if(!r||busy)return;
  value=Math.max(-300,Math.min(300,Math.round(value*10)/10));
  pending={key:r.key,value,time:Date.now()};
  send('trim',{key:r.key,value});$('trim').value=value;$('offset').textContent=signed(value);
}
$('target').onchange=()=>{pending=null;points=[];render();};
$('earlier').onclick=()=>adjust(+$('trim').value-.1);
$('later').onclick=()=>adjust(+$('trim').value+.1);
$('less').onclick=()=>adjust(+$('trim').value-1);
$('more').onclick=()=>adjust(+$('trim').value+1);
$('reset').onclick=()=>adjust(0);
$('trim').oninput=()=>{dragging=true;$('offset').textContent=signed(+$('trim').value);};
$('trim').onchange=()=>{dragging=false;adjust(+$('trim').value);};
$('trim').onblur=()=>dragging=false;
function renderSaved(){
  const list=$('saved');list.replaceChildren();
  if(!config.profiles.length)list.append(el('p','No saved timings yet. Connect a receiver and use Fine tuning or Calibration.','note'));
  for(const item of config.profiles){
    const row=el('div','','profile'),left=el('div','','grow');
    const desc=el('strong',item.label);desc.title=item.label;
    const path=item.key.startsWith('pair')?(item.key.includes('native')?'Native host':item.key.includes('buffered')?'Delayed host':'Direct host')+(item.key.endsWith('cable')?' · Ethernet':' · Wi-Fi / router'):'Receiver output';
    left.append(desc,el('small',path+' · '+new Date(item.updatedUtc).toLocaleDateString()));
    if(Number.isFinite(item.learnedMs))left.append(el('small','Stable delay · '+item.learnedMs+' ms at a '+item.selectedMs+' ms starting delay'));
    if(Number.isFinite(item.lastGapMs))left.append(el('small','Last test before correction · '+signed(item.lastGapMs)+' ms · '+item.pairs+' pairs'));
    const number=el('input');number.type='number';number.min=-300;number.max=300;number.step=0.1;number.value=item.trimMs;
    number.setAttribute('aria-label','Offset in milliseconds for '+item.label);
    number.onchange=()=>{if(number.checkValidity()) send('trim',{key:item.key,value:+number.value});else number.reportValidity();};
    const remove=el('button','Forget','bare');
    remove.onclick=()=>{
      if(remove.textContent==='Forget'){remove.textContent='Confirm';setTimeout(()=>remove.textContent='Forget',3500);}
      else send('forget',{key:item.key});
    };
    row.append(left,number,el('span','ms','muted'));
    if(Number.isFinite(item.previousTrimMs)){
      const undo=el('button','Undo test','bare');undo.onclick=()=>undoTest(item.key);row.append(undo);
    }
    row.append(remove);list.append(row);
  }
}
function undoTest(key){send('undo',{key});$('result').hidden=true;note('Previous timing restored.');}
function measured(m){
  const result=$('result');result.hidden=false;resultKey=active()?.key;
  const gap=Math.abs(m.gapMs);
  const text=gap<0.5?'Speakers within 0.5 ms':('Receiver was '+gap.toFixed(1)+' ms '+(m.gapMs>0?'late':'early'));
  result.replaceChildren(el('h3',text),el('p',m.pairs+' consistent pairs · '+m.spreadMs.toFixed(1)+' ms spread · Timing changed from '+signed(m.before)+' ms to '+signed(m.trimMs)+' ms.'));
  if(m.limited)result.append(el('p','Correction limited by available buffer or trim range. Use delayed host playback for more room.','warn'));
  const back=el('button','Undo correction');back.onclick=()=>undoTest(resultKey);result.append(back);
  if(page!=='calibration')note(text+'. Saved '+signed(m.trimMs)+' ms.');
}
function metric(id,n,d,warn=false){
  $(id).textContent=number(n,d);$(id).classList.toggle('warn',warn);
}
function line(name,detail,tag,empty=false){
  const row=el('div','','device'+(empty?' empty':'')), icon=el('i'), text=el('div','','grow');
  icon.append(symbol(empty?'add':'laptop'));text.append(el('strong',name),el('small',detail));text.title=name+' · '+detail;
  row.append(icon,text);if(tag)row.append(el('em',tag));return row;
}
function peers(h,c){
  const host=config.lastMode==='Host', card=$('peers');
  const sig=JSON.stringify([host,h?.clients.map(x=>[x.name,x.endpoint]),c?.connected,config.manualHost]);
  if(sig===lastPeers)return;
  lastPeers=sig;card.replaceChildren();
  if(host&&h?.clients.length){
    for(const pc of h.clients)card.append(line(pc.name,pc.endpoint,'Receiver'));
  }else if(!host&&c)card.append(line(config.manualHost,c.connected?'Connected':'Looking for host…','Host'));
  else card.append(host?line('Waiting for a receiver','Join from a second laptop on the same network.','',true):
      line('Choose a host','Find a host or enter an address above.','',true));
}
function details(data){
  const panel=$('liveDetails');
  if(panel.childElementCount!==data.length){
    panel.replaceChildren(...data.map(()=>{const box=el('div');box.append(el('small'),el('strong'));return box;}));
  }
  data.forEach(([k,v],i)=>{
    const row=panel.children[i];
    if(row.firstChild.textContent!==k)row.firstChild.textContent=k;
    if(row.lastChild.textContent!==String(v))row.lastChild.textContent=v;
  });
}
function render(){
  const host=config.lastMode==='Host', h=state.host, c=state.receiver, run=state.running, link=state.link;
  const routes=state.routes, routeSig=routes.map(r=>r.key).join();
  if(lastRoutes!==routeSig){
    const sel=$('target'), old=sel.value;lastRoutes=routeSig;points=[];
    sel.replaceChildren(...routes.map(r=>new Option(r.label,r.key)));
    if(routes.some(r=>r.key===old))sel.value=old;
    dragging=false;pending=null;
  }
  const r=active(),peer=r?.peer;
  const problem=run&&(h?.audioProblem||c?.audioProblem);
  const warning=problem?problem+' Retrying automatically.':run&&h?.bufferLimited?
    'Automatic delay reached its limit. Check host and receiver headroom in Overview. If audio keeps cutting out, increase the delay in Routing.':'';
  $('audioWarning').hidden=!warning;
  if($('audioWarning').textContent!==warning)$('audioWarning').textContent=warning;
  const locked=!problem&&(host?peer?.locked:c?.connected&&c?.playing&&c?.clockLocked);
  const err=locked?(host?peer.errorMs:c.syncErrorMs):null;
  const speed=locked?(host?peer.ratePpm:c.speedPpm):null;
  const head=run&&(!c||c.connected)?(r?.headroomMs??(h||c)?.headroomMs):null;
  const rtt=locked?(host?peer.rttMs:c.rttMs):null;
  if(host)renderSource(run,h,locked);
  const outputId=host?(nativeMode()?config.nativeDeviceId:config.hostPlaysLocally?config.outputDeviceId:''):config.outputDeviceId;
  const activeDevice=devices.find(d=>outputId?d.id===outputId:d.isDefault&&(!host||!nativeMode()||!d.isVirtual));
  const device=h?.outputDevice||h?.device||c?.device||activeDevice?.name||'Windows default output';

  $('net').textContent=({DirectCable:'Ethernet',CablePending:'Connecting',WiredNetwork:'Wired LAN',WiFi:'Wi-Fi',None:'Offline'})[link.kind]||'Local network';
  label($('neticon'),link.kind==='WiFi'?'wifi':'route','');
  $('ip').textContent=link.address||'No address';$('ip').title=link.address||'';
  $('addresses').textContent=state.addresses?.join('\n')||'No local addresses found';
  $('sharing').hidden=!link.icsSuspected;
  $('simple').hidden=host||config.syncEnabled;
  $('join').hidden=host||run;
  $('start').disabled=busy||(!host&&scanning);
  label($('start'),run?'stop':'play',run?(host?'Stop sharing':'Disconnect'):host?'Start sharing':'Connect');
  $('start').classList.toggle('stop',run);
  $('scan').disabled=busy||scanning;
  all('[data-mode]').forEach(b=>b.disabled=busy||run||scanning);
  all('[data-set]').forEach(n=>{
    n.disabled=busy||(n.hasAttribute('data-offline')&&run);
    n.title=n.disabled&&run?'Stop the session to change this setting.':'';
  });
  all('#saved button,#saved input').forEach(n=>n.disabled=busy);
  $('firewall').disabled=busy;
  $('listening').hidden=!state.measuring||page==='calibration';
  $('reason').textContent=state.measuring?'Listening for four pairs of sweeps…':state.blocker||'Ready. A reliable result will update the speaker profile automatically.';
  $('progress').hidden=!state.measuring;
  $('test').disabled=!state.measuring&&(busy||!!state.blocker);
  label($('test'),state.measuring?'x':'mic',state.measuring?'Cancel test':'Measure & apply');
  $('test').classList.toggle('stop',!!state.measuring);
  if(resultKey&&r?.key!==resultKey)$('result').hidden=true;
  $('target').hidden=routes.length<2;
  for(const id of ['earlier','later','less','more','trim','reset','target'])$(id).disabled=!r||busy;
  if(pending&&(pending.key!==r?.key||r?.trimMs===pending.value||Date.now()-pending.time>650))pending=null;
  if(!dragging&&!pending){$('trim').value=r?.trimMs||0;$('offset').textContent=signed(r?.trimMs||0);}
  $('less').disabled||=+$('trim').value<=-300;
  $('more').disabled||=+$('trim').value>=300;
  $('earlier').disabled=$('less').disabled;$('later').disabled=$('more').disabled;
  $('reset').disabled||=+$('trim').value===0;
  $('badge').textContent=!run?'Standby':problem?'Retrying':locked?'Clock locked':h?'On air':c?.connected?'Connected':'Connecting';
  $('status').className='status'+(run?(!problem&&(locked||h)?' live':' wait'):'');
  $('headline').textContent=!run?host?'Ready to share':'Ready to listen':problem?'Audio interrupted':h?state.measuring?'Measuring gap':'Sharing audio':
    !c?.connected?'Finding host':c.playing?'Playing audio':'Syncing clocks';
  if(h?.native&&run&&!problem&&!state.measuring&&config.testSignal==='Off')
    $('headline').textContent=config.sourceMode==='Tab'?(h.native.tabActive?'Sharing tab':'Waiting for tab'):(h.native.playing?'Playing audio':h.native.name?'Ready to play':'Waiting for file');
  $('source').textContent=device;$('source').title=device;
  $('channels').textContent=host?(nativeMode()||config.hostPlaysLocally?config.hostRole:'Stereo'):(c?.role||config.clientRole||'Stereo');
  $('localName').textContent='This laptop';$('localDetail').textContent=device;$('localDetail').title=device;
  $('localTag').textContent=host?'Host':'Receiver';
  $('connectionHelp').textContent=host?(run?'Host address  ·  '+(link.address||'See Routing')+'  /  UDP '+config.port:
    'Start sharing, then select Receiver on the other laptop.'):(c?.error||'Play audio from a host on the same network.');
  peers(h,c);
  if(r && !host && c?.hostDelayMs > 0 && Math.abs(r.targetMs-c.hostDelayMs-r.trimMs)>.01)
    $('connectionHelp').textContent='Trim limited by the current host delay. Increase the delay in Routing on the host.';
  if(r && host && !h?.playsLocally && Math.abs(r.targetMs-h?.syncDelayMs-r.trimMs)>.01)
    $('connectionHelp').textContent='Trim limited by direct playback. For more range, delay the host in Routing.';
  metric('rtt',rtt,1,rtt>30);metric('headroom',head,0,Number.isFinite(head)&&head<6);
  metric('error',err,2,Math.abs(err)>3);metric('speed',speed,0);
  $('session').hidden=!run;
  if(run){
    const jitter=host?peer?.jitterMs:c?.jitterMs;
    const values=[['Target delay',number(r?.targetMs??h?.syncDelayMs??c?.hostDelayMs,1)+' ms'],['Jitter',number(jitter,2)+' ms'],
      ['Late',number(r?.late||c?.late||0)],['Lost',number(r?.lost||c?.lost||0)],['Underruns',number(peer?.underruns??c?.underruns??h?.localUnderruns)]];
    if(h?.native?.tabActive)values.push(['Tab buffer',h.native.bufferedMs+' ms'],['Tab dropouts',h.native.dropouts]);
    if(h?.playsLocally)values.push(['Host headroom',number(h.localHeadroomMs,0)+' ms']);
    if(h)values.push(['Host extra',state.cushion+' ms'],['Packets sent',h.packetsSent],['Bitrate',number(h.kbps)+' kb/s']);
    if(c)values.push(['Buffered',number(c.bufferedMs,1)+' ms'],['Clock offset',c.clockLocked?number(c.offsetMs,1)+' ms':'—'],['Resyncs',c.skips]);
    details(values);
    $('latency').textContent=[h?.outputLatency||c?.outputLatency,h?.format,host&&!h?.playsLocally?'Host plays directly.':'','Timing error estimates playback against the clock. Use Calibration for the audible gap.'].filter(Boolean).join('  ·  ');
  }
  if(!run)points=[];
  $('plotControl').hidden=!run;$('axis').hidden=!run;
  if(page==='overview')draw();
}
function draw(force=false){
  const canvas=$('scope'), ratio=window.devicePixelRatio||1;
  const w=canvas.clientWidth,h=canvas.clientHeight;
  if(!w||!h)return;
  const sig=[w,h,ratio,state.running,plot].join('/');
  if(!force&&!state.running&&sig===graphCache)return;
  graphCache=sig;
  const ctx=canvas.getContext('2d');
  if(canvas.width!==Math.round(w*ratio)||canvas.height!==Math.round(h*ratio)){
    canvas.width=Math.round(w*ratio);canvas.height=Math.round(h*ratio);
  }
  ctx.setTransform(ratio,0,0,ratio,0,0);ctx.clearRect(0,0,w,h);
  const left=state.running?w*.52:w*.28, full=w-left, mid=h/2;
  ctx.save();
  const fade=ctx.createLinearGradient(left,0,w,0);
  fade.addColorStop(0,'#ffffff00');fade.addColorStop(.33,'#ffffff0d');fade.addColorStop(1,'#ffffff0a');
  ctx.strokeStyle=fade;ctx.lineWidth=1;
  ctx.beginPath();
  for(let x=Math.round(left);x<w;x+=36){ctx.moveTo(x+.5,0);ctx.lineTo(x+.5,h);}
  for(let y=mid%32;y<=h;y+=32){ctx.moveTo(left,y+.5);ctx.lineTo(w,y+.5);}
  ctx.stroke();
  if(!state.running){
    // Decorative interference pattern, replaced by measured data once sharing starts.
    for(const [center,ink] of [[.52,'#b6ff6711'],[.79,'#9572ff14']]){
      const glow=ctx.createRadialGradient(left+center*full,mid,0,left+center*full,mid,h*.8);
      glow.addColorStop(0,ink);glow.addColorStop(1,'#13171900');ctx.fillStyle=glow;ctx.fillRect(left,0,full,h);
    }
    for(let band=0;band<2;band++)for(let i=0;i<38;i++){
      const k=i/37;
      const color=band?'#bffa84':'#b39bff';
      const grad=ctx.createLinearGradient(left,0,w,0);
      grad.addColorStop(0,color+'00');grad.addColorStop(.28,color+'55');
      grad.addColorStop(.54,color+'ee');grad.addColorStop(1,color+'80');
      ctx.strokeStyle=grad;ctx.globalAlpha=.28+.56*Math.pow(Math.abs(k-.5)*2,2);ctx.lineWidth=band?1.02:.88;
      ctx.beginPath();
      for(let j=0;j<=380;j++){
        const t=j/380,x=left+full*t;
        const env=.13+.86*Math.exp(-Math.pow((t-.56)/.29,2))+.28*t;
        const phase=2*Math.PI*(1.94*t+.095*Math.sin(5.6*t));
        const y=mid+h*.34*env*(band?
          Math.sin(phase-1.56+k*1.66)*(.68+.32*k)+.1*Math.sin(24*t-2*k):
          Math.sin(phase+1.08+k*1.95)*(.98-.48*k)-.06*Math.cos(22*t+k));
        if(j===0)ctx.moveTo(x,y);else ctx.lineTo(x,y);
      }
      ctx.stroke();
    }
  }else{
    const signal=plot==='peak', data=points.slice(-120);
    const gap=(full-26)/120, color=signal?'#c0f781':'#baa6ff';
    const v=data.at(-1);
    $('axis').textContent=signal?(v?.level>0?number(20*Math.log10(v.level),1)+' dBFS':'−∞ dBFS'):number(v?.error,2)+' ms';
    all('[data-plot]').forEach(b=>b.classList.toggle('active',b.dataset.plot===plot));
    ctx.fillStyle='#ffffff24';ctx.fillRect(left,mid,full-20,1);
    ctx.lineWidth=signal?Math.max(1,gap*.58):2;ctx.lineCap='round';
    ctx.strokeStyle=color;ctx.beginPath();
    let prev=false;
    data.forEach((p,i)=>{
      const x=w-22-gap*(data.length-i);
      if(signal){
        const peak=Math.min(1,Math.pow(p.level||0,.6))*h*.34;
        ctx.moveTo(x,mid-peak);ctx.lineTo(x,mid+peak+.5);
      }else if(Number.isFinite(p.error)){
        const y=mid-Math.max(-1,Math.min(1,p.error/5))*h*.33;
        if(prev)ctx.lineTo(x,y);else ctx.moveTo(x,y);prev=true;
      }else prev=false;
    });
    ctx.stroke();ctx.fillStyle='#9ca4ae';ctx.font='11px Segoe UI, sans-serif';ctx.textAlign='right';
    ctx.fillText(signal?'Peak level   /   15 s':'Clock error   /   ±5 ms   /   15 s',w-20,h-14);
  }
  ctx.restore();
}
new ResizeObserver(()=>draw(true)).observe($('scope'));
bridge.addEventListener('message',({data:msg})=>{
  const {type,data}=msg;
  switch(type){
    case 'config':config=data;settings();break;
    case 'devices':devices=data.outputs;mics=data.inputs;renderOptions();render();break;
    case 'state':{
      state=data;
      const r=active();
      if(data.running){
        const error=data.host?(r?.peer?.locked?r.peer.errorMs:null):
          data.receiver?.connected&&data.receiver?.playing&&data.receiver?.clockLocked?data.receiver.syncErrorMs:null;
        points.push({level:(data.host||data.receiver)?.peak,error});if(points.length>120)points.shift();
      }
      render();break;
    }
    case 'scanning':scanning=data;renderFound();render();break;
    case 'found':found=data;renderFound();break;
    case 'started':points=[];showPage('overview');break;
    case 'log':{
      const box=$('log'),follow=box.scrollTop+box.clientHeight>=box.scrollHeight-8;
      box.textContent=((box.textContent?box.textContent+'\n':'')+data).split('\n').slice(-500).join('\n');
      if(follow)box.scrollTop=box.scrollHeight;break;
    }
    case 'busy':busy=data;render();break;
    case 'measured':measured(data);break;
    case 'error':case 'notice':note(data,type==='error');break;
  }
});
showPage('overview');send('ready');
