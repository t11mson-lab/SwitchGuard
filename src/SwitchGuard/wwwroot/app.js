'use strict';
const $ = (s, root = document) => root.querySelector(s);
const esc = value => String(value ?? '').replace(/[&<>"']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
const names = {overview:'Обзор', devices:'Коммутаторы', traffic:'Нагрузка и кабели', terminals:'Терминалы', topology:'Топология', clients:'Клиенты', audit:'Журнал действий', report:'Отчёт', settings:'Настройки'};
const pendingPorts=new Set(); let confirmingPort=false;
// Load and cable health: page data, the open port's history, running cable tests, Telegram status.
let trafficView=null, trafficWindow=60, trafficAll=false, portTraffic=null, telegram=null, telegramChats=[];
const cableRunning=new Set();
// Terminals: console endpoints of devices and the single Telnet session.
let rediscovering=false;
let consoles=null, consolesProbed=false, probingConsoles=false, consoleEdit='', term=null, termFit=null, termSocket=null, termInfo={state:'idle'};
let token='', state={devices:[],topology:{nodes:[],edges:[]}}, settings={}, setup={}, audit=[], selected='172.30.99.12', filter='all', query='', busy=false, zoom=1, dialogPort=null, toastTimer;
const page = () => names[location.hash.slice(1)] ? location.hash.slice(1) : 'overview';
const date = value => value ? new Date(value).toLocaleString('ru-RU',{day:'2-digit',month:'2-digit',hour:'2-digit',minute:'2-digit',second:'2-digit'}) : 'Ещё не выполнялся';
const statusText = (d) => d.status==='online' ? 'В сети' : d.status==='offline' ? 'Недоступен' : 'Нет свежих данных';
// A quarantined port is closed although it stays enabled: it sits in the isolated VLAN.
const portStatus = p => p.quarantined?'quarantine':p.admin==='unknown'||p.oper==='unknown'?'unknown':p.admin==='down'?'disabled':p.oper==='up'?'up':p.candidate?'candidate':'down';
const portText = p => p.quarantined?(p.oper==='up'?'Закрыт · что-то подключено':'Закрыт · карантин'):p.admin==='unknown'||p.oper==='unknown'?'Неизвестно':p.admin==='down'?'Отключён':p.oper==='up'?'Линк активен':'Нет линка';
const portClosed = p => p.admin==='down'||p.quarantined;
const currentDevice = () => state.devices.find(d=>d.address===selected) || state.devices.find(d=>d.profile!=='router') || state.devices[0];
const chip = (text,kind='') => `<span class="chip ${kind}">${esc(text)}</span>`;
const stpNames={forwarding:'пересылает',blocking:'блокирован',listening:'прослушивание',learning:'обучение',disabled:'STP выкл.',broken:'сбой',['stp-off']:'STP выключен'};
const stpText = s => s?stpNames[s]||s:'нет данных';
// Vendor and IP come from the server topology (offline IEEE table, router ARP).
function macInfo(mac){const n=state.topology.nodes.find(n=>n.mac&&n.mac.toUpperCase()===String(mac).toUpperCase());return {vendor:n?.vendor||'',ip:n?.ip||'',name:n?.hostName||''};}
const automationMode = () => !settings.automationEnabled?'off':settings.automationDryRun?'dry':'on';
function toast(text,error=false){const t=$('#toast');t.textContent=text;t.className='toast'+(error?' error':'');t.hidden=false;clearTimeout(toastTimer);toastTimer=setTimeout(()=>t.hidden=true,error?7000:4000);}
async function api(path,method='GET',body){
 const response=await fetch('/api/'+path,{method,headers:method==='GET'?{}:{'Content-Type':'application/json','X-SwitchGuard-Token':token},body:body===undefined?undefined:JSON.stringify(body)});
 const data=await response.json().catch(()=>({error:'Сервер вернул некорректный ответ.'}));
 if(!response.ok){const error=new Error(data.error||`Ошибка ${response.status}`);error.code=data.code;throw error;}return data;
}
async function refresh(renderPage=true){
 const previous=JSON.stringify([state.devices,state.topology,state.alerts,settings,setup.credentials,page()==='clients'?clients:0,page()==='terminals'?consoles:0,page()==='traffic'?trafficView:0]);
 [state,setup,audit,clients]=await Promise.all([api('state'),api('settings'),api('audit'),api('clients')]);settings=setup.settings;
 if(page()==='terminals')consoles=await api('consoles');
 if(page()==='traffic')await loadTraffic();
 if(page()==='settings'&&!telegram)telegram=await api('telegram').catch(()=>null);
 if($('#port-dialog').open&&dialogPort){await loadPortTraffic();const chart=$('#port-chart');if(chart&&portTraffic)chart.innerHTML=lineChart(portTraffic.samples);}
 const issueCount=state.devices.flatMap(d=>d.ports).filter(p=>p.issue).length;const issueBadge=$('#issue-count');if(issueBadge){issueBadge.textContent=issueCount;issueBadge.hidden=issueCount===0;}
 announceQuarantine();
 const clientCount=$('#client-count');if(clientCount)clientCount.textContent=clients.length;
 if($('#client-dialog')?.open)renderClientDialog();
 $('#mode-badge').textContent=state.mode==='demo'?'ДЕМО':'СТЕНД';$('#device-count').textContent=state.devices.filter(d=>d.profile!=='router').length;
 $('#footer-scope').textContent=state.mode==='demo'?'Демонстрационный стенд · сетевые запросы выключены':`${settings.discoveryCidr} · источник ${settings.localAddress}`;
 if(renderPage&&previous!==JSON.stringify([state.devices,state.topology,state.alerts,settings,setup.credentials,page()==='clients'?clients:0,page()==='traffic'?trafficView:0]))render();else updateJobs();
}
async function run(action,message){

 try{await action();await refresh();if(dialogPort)renderPortDialog();if(message)toast(message);}
 catch(error){toast(error.message,true);}
 finally{document.querySelectorAll('[data-action="scan"]').forEach(b=>{b.disabled=false;b.innerHTML='⟳ <span>Опросить сейчас</span>';});}
}
function heading(title,description,actions=true){return `<div class="page-heading"><div><span class="eyebrow">NETWORK WORKSPACE</span><h1>${title}</h1><p class="subtitle">${description}</p></div>${actions?`<div class="heading-actions"><a class="button" href="/api/export" download>↓ Экспорт</a><button class="button" data-action="rediscover" ${rediscovering?'disabled':''} title="Просканировать диапазон стенда заново, включая известные адреса">⌕ <span>${rediscovering?'Переобнаружение…':'Переобнаружить сеть'}</span></button><button class="button primary" data-action="scan">⟳ <span>Опросить сейчас</span></button></div>`:''}</div><div id="background-jobs">${jobsMarkup()}</div>`;}
function jobsMarkup(){
 const poll=state.poll||{},discovery=state.discovery||{};
 const job=(value,label,idle,kind)=>`<div class="job-item"><span class="job-icon ${value.running?'working':''}">${value.running?'⟳':'✓'}</span><div><strong>${label}</strong><span>${value.running?`${value.completed||0} / ${value.total||0} · в фоне`:value.error?esc(value.error):idle}</span></div>${value.running?`<progress max="${Math.max(value.total||1,1)}" value="${value.completed||0}" aria-label="${label}"></progress>`:`<span class="job-check">${value.durationSeconds!=null?Number(value.durationSeconds).toFixed(1)+' с':kind}</span>`}</div>`;
 return `<section class="jobs-strip" aria-label="Фоновые задачи">${job(poll,'Состояние портов',state.lastScan?'Обновлено '+date(state.lastScan):'Ожидание первого опроса','Чтение')}${job(discovery,'Поиск оборудования',settings.discoveryEnabled?'Автоматически · каждые '+Math.round((settings.discoveryIntervalSeconds||300)/60)+' мин':'Поиск по подсети выключен','LLDP + SNMP')}<span class="jobs-hint">Управление портами доступно во время опроса</span></section>`;
}
function updateJobs(){const element=$('#background-jobs');if(element)element.innerHTML=jobsMarkup();}
// Something was plugged into a closed (quarantined) port.
function quarantineNotice(){
 const fresh=(state.alerts||[]).filter(a=>a.kind==='quarantine'&&!a.acknowledged);if(!fresh.length)return'';
 return `<section class="card alerts-card quarantine-card"><div class="card-head"><div><h2>Подключение к закрытому порту · ${fresh.length}</h2><p>Устройство получило линк в карантинном VLAN ${esc(settings.quarantineVlan)}. В сеть оно не попадает.</p></div><button class="button small" data-action="ack-alerts">Принять все</button></div><div class="alert-list">${fresh.slice(-8).reverse().map(a=>`<div class="alert-row"><span class="alert-dot quarantine"></span><div><strong>${esc(a.vendor||(a.mac?'Производитель неизвестен':'Устройство (MAC ещё не получен)'))}</strong> ${a.mac?`<span class="mono">${esc(a.mac)}</span>`:''}<span class="table-sub">${esc(a.deviceName)} · порт ${esc(a.port)} · ${date(a.at)}</span></div><button class="button small" data-open-port="${a.ifIndex}" data-address="${esc(a.device)}">Порт</button><button class="button small" data-ack-alert="${a.id}">Известно</button></div>`).join('')}</div></section>`;
}
let seenQuarantineAlerts=null;
// A toast for each new quarantine alert, also when the page is not the overview.
function announceQuarantine(){
 const ids=(state.alerts||[]).filter(a=>a.kind==='quarantine').map(a=>a.id);
 if(seenQuarantineAlerts){const fresh=(state.alerts||[]).filter(a=>a.kind==='quarantine'&&!a.acknowledged&&!seenQuarantineAlerts.has(a.id));
  if(fresh.length){const a=fresh[fresh.length-1];toast(`Подключение к закрытому порту ${a.port} на ${a.deviceName}${a.mac?' · '+a.mac:''}${a.vendor?' · '+a.vendor:''}`,true);}}
 seenQuarantineAlerts=new Set(ids);
}
function alertsNotice(){
 const fresh=(state.alerts||[]).filter(a=>a.kind!=='quarantine'&&!a.acknowledged);if(!fresh.length)return'';
 return `<section class="card alerts-card"><div class="card-head"><div><h2>Новые устройства · ${fresh.length}</h2><p>На клиентских портах появились MAC-адреса, которых там раньше не было</p></div><button class="button small" data-action="ack-alerts">Принять все</button></div><div class="alert-list">${fresh.slice(-8).reverse().map(a=>`<div class="alert-row"><span class="alert-dot"></span><div><strong>${esc(a.vendor||'Производитель неизвестен')}</strong> <span class="mono">${esc(a.mac)}</span>${a.ip?` · <span class="mono">${esc(a.ip)}</span>`:''}<span class="table-sub">${esc(a.deviceName)} · порт ${esc(a.port)}${a.vlan?' · VLAN '+a.vlan:''} · ${date(a.at)}</span></div><button class="button small" data-ack-alert="${a.id}">Известно</button></div>`).join('')}${fresh.length>8?`<p class="micro">И ещё ${fresh.length-8}. Полный список — в журнале действий.</p>`:''}</div></section>`;
}
// Result of the last full rescan: new devices and listed devices that did not answer.
function rediscoveryNotice(){
 const r=state.rediscovery;if(!r)return'';
 const added=r.added||[],missing=r.missing||[];
 return `<section class="card alerts-card"><div class="card-head"><div><h2>Переобнаружение сети · ${date(r.at)}</h2><p>${added.length?`Добавлено новых устройств: ${added.length}. Им назначен профиль наблюдения, профиль управления задаётся в настройках.`:'Новых устройств не найдено.'}${missing.length?` Не отвечают: ${missing.length}.`:' Все устройства из списка отвечают.'}</p></div><div class="console-actions">${missing.length>1?`<button class="button small" data-remove-devices="${esc(missing.map(m=>m.address).join(','))}">Убрать все не отвечающие</button>`:''}<button class="button small" data-action="dismiss-rediscovery">Скрыть</button></div></div><div class="alert-list">${added.map(a=>`<div class="alert-row"><span class="alert-dot found"></span><div><strong class="mono">${esc(a)}</strong><span class="table-sub">Новое устройство · добавлено в список и опрашивается</span></div></div>`).join('')}${missing.map(m=>`<div class="alert-row"><span class="alert-dot"></span><div>${m.name&&m.name!==m.address?`<strong>${esc(m.name)}</strong> `:''}<span class="mono">${esc(m.address)}</span><span class="table-sub">${esc(m.profile)} · ${m.lastSeen?'последний ответ '+date(m.lastSeen):'ни разу не ответило'} · ${m.discovered?'найдено поиском':'добавлено вручную'}</span></div><button class="button small" data-remove-devices="${esc(m.address)}">Убрать из списка</button></div>`).join('')}</div></section>`;
}
// Offline devices usually mean the stand changed: point to the rescan.
function staleNotice(){
 if(state.mode!=='network'||state.rediscovery||rediscovering)return'';
 const off=state.devices.filter(d=>d.status==='offline');if(!off.length)return'';
 return `<div class="notice warning"><span>!</span><span><strong>Не отвечают: ${off.length} из ${state.devices.length}.</strong> ${esc(off.slice(0,4).map(d=>d.name||d.address).join(', '))}${off.length>4?'…':''}. Если оборудование стенда менялось, переобнаружьте сеть: программа заново просканирует ${esc(settings.discoveryCidr)}, добавит новые устройства и предложит убрать пропавшие.</span><button class="button small" data-action="rediscover">Переобнаружить сеть</button></div>`;
}
function notices(){return `${quarantineNotice()}${rediscoveryNotice()}${staleNotice()}${alertsNotice()}${state.mode==='demo'?'<div class="notice"><span>◈</span><span><strong>Демонстрационный стенд.</strong> Попробуйте управление портами, затем подключите свою сеть.</span><a href="#settings">Подключить оборудование</a></div>':''}${state.scanError?`<div class="notice error">${esc(state.scanError)}</div>`:''}`;}
function metrics(){
 const ports=state.devices.flatMap(d=>d.ports);const online=state.devices.filter(d=>d.status==='online').length;
 const cards=[['Устройства в сети',online,`из ${state.devices.length} обнаруженных`,'⌘'],['Активные порты',ports.filter(p=>p.admin==='up'&&p.oper==='up').length,'подключения с поднятым линком','▦'],['Кандидаты на отключение',ports.filter(p=>p.candidate).length,`порог простоя ${settings.inactiveMinutes} мин`,'◷'],['Защищённые порты',ports.filter(p=>p.protected).length,'магистрали, управление, исключения','◇']];
 return `<section class="metrics" aria-label="Состояние сети">${cards.map(([label,value,caption,icon])=>`<div class="metric"><div><div class="metric-label">${label}</div><div class="metric-value">${value}</div><div class="metric-caption">${caption}</div></div><div class="metric-icon">${icon}</div></div>`).join('')}</section>`;
}
function shortPort(value){
 const text=String(value||'').trim();
 const number=text.match(/^(?:eth(?:ernet)?\s*)?(?:\d+\/){0,2}(\d+)$/i);
 if(number)return number[1];
 const ethernet=text.match(/^ether(\d+)$/i);if(ethernet)return ethernet[1];
 return /^sfp\d+$/i.test(text)?text.toUpperCase():text;
}
function topologyTitle(n){
 if(n.kind==='phone')return 'Телефон';
 if(n.kind==='computer')return 'Этот компьютер';
 if(n.kind==='pc')return n.hostName||n.label||'Компьютер';
 if(n.kind==='endpoint')return n.vendor&&!/Случайный/.test(n.vendor)?n.vendor:'Устройство';
 const device=state.devices.find(d=>d.address===n.deviceAddress);
 if(n.kind==='router'&&/MikroTik|RouterOS|RB760/i.test(device?.model||''))return 'MikroTik';
 const model=(device?.model||'').match(/DGS-\d+/i);
 return model?model[0]:n.label;
}
function topologySubtitle(n){
 if(n.kind==='phone')return /GXP1620/i.test(n.label)?'Grandstream GXP1620':n.label;
 if(n.kind==='computer')return n.label.replace(/\s*—\s*этот компьютер$/,'');
 if(n.kind==='pc')return n.ip||n.vendor||n.mac||'Компьютер';
 if(n.kind==='endpoint')return n.ip||(/Случайный/.test(n.vendor)?'Случайный MAC':n.mac||'Имя пока неизвестно');
 return n.label;
}
function topologyIcon(kind){
 const shape={
 router:'<rect x="0" y="15" width="32" height="14" rx="4"/><path d="M7 15V3m18 12V3M7 8l-3-3m21 3 3-3"/><path d="M7 22h2m5 0h2m5 0h2"/>',
 switch:'<rect x="0" y="7" width="32" height="23" rx="4"/><path d="M6 13h20"/><path d="M6 20h4v4H6zm8 0h4v4h-4zm8 0h4v4h-4z"/>',
 phone:'<rect x="8" y="1" width="21" height="31" rx="4"/><rect x="12" y="6" width="13" height="10" rx="1"/><path d="M13 22h2m5 0h2m-9 5h2m5 0h2M4 7Q-2 16 4 26"/>',
 computer:'<rect x="0" y="2" width="32" height="23" rx="3"/><path d="M16 25v7m-8 0h16M4 20h24"/>',
 pc:'<rect x="0" y="2" width="32" height="23" rx="3"/><path d="M16 25v7m-8 0h16M4 20h24"/>',
 endpoint:'<rect x="5" y="1" width="24" height="31" rx="4"/><path d="M13 12a4 4 0 1 1 5 4c-2 1-2 2-2 4m0 5v1"/>',
 neighbor:'<rect x="5" y="1" width="24" height="31" rx="4"/><path d="M11 8h12m-12 6h12m-12 6h8"/>'
 }[kind]||'<circle cx="16" cy="16" r="12"/>';
 return `<g class="simple-device-icon">${shape}</g>`;
}
let topologyDetailed=localStorage.getItem('switchguard-topology-details')==='true';
let selectedRoute='';
function topologyRoutes(){
 const a=state.topology.analysis||{};
 return [...(a.parallel||[]),...(a.circuits||[]),...(a.chains||[])];
}
function chainAnalysis(){
 const a=state.topology.analysis;if(!a)return'';
 const title=id=>{const n=state.topology.nodes.find(n=>n.id===id);return n?topologyTitle(n):id;};
 const hop=e=>`${title(e.source)} [${e.sourcePort}] ↔ ${title(e.target)} [${e.targetPort||'?'}]`;
 const verdict=r=>r.state?`<div class="circuit-verdict ${esc(r.state)}">${chip({blocked:'Петли нет · STP',loop:'Вероятная петля',unknown:'STP: нет данных'}[r.state]||r.state,{blocked:'success',loop:'error',unknown:'warning'}[r.state])} <span>${esc(r.explanation)}</span></div>`:'';
 const row=(r,label)=>`${verdict(r)}<div class="route-row"><button class="button small ${selectedRoute===r.id?'active':''}" data-route="${esc(r.id)}" aria-pressed="${selectedRoute===r.id}">${esc(label)}</button><div>${r.edgeIds.map(id=>{const e=state.topology.edges.find(e=>e.id===id);return e?`<span>${esc(hop(e))}</span>`:'';}).join('')}</div></div>`;
 const labels={lldp:'Сосед подтверждён LLDP',mac:'MAC виден, прямой кабель не подтверждён',unidentified:'Линк есть, сосед не определён',disabled:'Порт отключён',down:'Нет линка',unavailable:'Нет свежих данных'};
 const ports=a.ports||[];
 return `<section class="card chain-analysis"><div class="card-head"><div><h2>Автообнаружение цепей</h2><p>Пересчитывается после каждого опроса всех портов</p></div>${selectedRoute?'<button class="button small" data-route="">Снять выделение</button>':''}</div><div class="chain-summary"><span><strong>${a.devicesChecked}</strong> устройств опрошено</span><span><strong>${a.portsChecked} / ${ports.length}</strong> портов проверено</span><span><strong>${(a.parallel||[]).length}</strong> параллельных соединений</span><span><strong>${a.independentCircuitCount}</strong> независимых контуров</span></div><div class="chain-body"><p class="micro">Контур — замкнутая физическая схема. По состоянию STP на портах контура программа определяет, разорван ли он; VLAN и агрегация каналов отдельно не учитываются. Обнаружение не отключает соединения.</p>${(a.parallel||[]).length?`<h3>Параллельные соединения</h3>${a.parallel.map((r,i)=>row(r,`Кабели ${i+1} · ${r.edgeIds.length} связи`)).join('')}`:''}${(a.circuits||[]).length?`<h3>Замкнутые контуры</h3>${a.circuits.map((r,i)=>row(r,`Контур ${i+1} · ${r.edgeIds.length} связи`)).join('')}`:'<p class="micro">В подтверждённых связях замкнутые контуры не обнаружены.</p>'}${a.circuitsTruncated?'<p class="micro">Показаны первые 128 независимых контуров. Полное число указано выше.</p>':''}<details><summary>Последовательные цепи · ${(a.chains||[]).length}</summary><p class="micro">Цепь идёт от конца или развилки до следующей развилки. Нажмите, чтобы выделить её на схеме.</p>${(a.chains||[]).map((r,i)=>row(r,`Цепь ${i+1} · ${r.edgeIds.length} связи`)).join('')||'<p class="micro">Подтверждённых цепей пока нет.</p>'}</details><details><summary>Проверка всех портов · ${ports.length}</summary><div class="coverage-counts">${Object.entries(labels).map(([key,label])=>`${chip(ports.filter(p=>p.state===key).length)} ${label}`).join(' · ')}</div><div class="table-wrap"><table><thead><tr><th>Устройство</th><th>Порт</th><th>Результат</th></tr></thead><tbody>${ports.map(p=>`<tr><td>${esc(title(p.address))} <span class="micro">${esc(p.address)}</span></td><td>${esc(p.port)}</td><td>${esc(labels[p.state]||p.state)}</td></tr>`).join('')}</tbody></table></div></details>${(a.warnings||[]).map(w=>`<p class="micro coverage-warning">${esc(w)}</p>`).join('')}</div></section>`;
}
function topology(full=false){
 const nodes=state.topology.nodes,edges=state.topology.edges;
 const devices=nodes.filter(n=>n.kind==='switch'||n.kind==='router'||n.kind==='neighbor');
 const clients=nodes.filter(n=>!devices.includes(n));const ids=new Set(devices.map(n=>n.id));
 const adjacency=new Map(devices.map(n=>[n.id,[]]));
 for(const e of edges)if(ids.has(e.source)&&ids.has(e.target)){adjacency.get(e.source).push(e.target);adjacency.get(e.target).push(e.source);}
 const ordered=[],seen=new Set();
 for(const root of [...devices].sort((a,b)=>(a.kind==='router'?-1:b.kind==='router'?1:0)||a.label.localeCompare(b.label))){
  const queue=[root.id];while(queue.length){const id=queue.shift();if(seen.has(id))continue;seen.add(id);ordered.push(nodes.find(n=>n.id===id));for(const next of adjacency.get(id)||[])if(!seen.has(next))queue.push(next);}
 }
 const children=new Map(ordered.map(n=>[n.id,[]]));const detached=[];
 for(const n of clients){
  const links=edges.filter(e=>(e.source===n.id&&ids.has(e.target))||(e.target===n.id&&ids.has(e.source))).sort((a,b)=>Number(b.confirmed)-Number(a.confirmed));
  const parent=links[0]?(links[0].source===n.id?links[0].target:links[0].source):null;
  if(parent)children.get(parent).push(n);else detached.push(n);
 }
 const pairKey=e=>JSON.stringify([e.source,e.target].sort());
 const pairCounts=new Map();for(const e of edges)pairCounts.set(pairKey(e),(pairCounts.get(pairKey(e))||0)+1);
 const routed=edges.filter(e=>ids.has(e.source)&&ids.has(e.target)&&(e.source===e.target||pairCounts.get(pairKey(e))>1||Math.abs(ordered.findIndex(n=>n.id===e.source)-ordered.findIndex(n=>n.id===e.target))>1));
 const lanes=new Map(routed.map((e,i)=>[e.id,28+i*40]));
 const route=topologyRoutes().find(r=>r.id===selectedRoute),highlighted=new Set(route?.edgeIds||[]);
 const cardWidth=214,cardHeight=topologyDetailed?108:86,gap=72,margin=38,top=lanes.size?106+lanes.size*40:106;
 const positions=new Map();let cursor=margin;
 for(const n of ordered){const group=children.get(n.id),width=Math.max(270,group.length*cardWidth+Math.max(0,group.length-1)*28);const center=cursor+width/2;positions.set(n.id,{x:center,y:top});group.forEach((child,i)=>positions.set(child.id,{x:center+(i-(group.length-1)/2)*(cardWidth+28),y:top+208}));cursor+=width+gap;}
 const width=Math.max(720,cursor-gap+margin,detached.length*242+margin*2);
 const height=clients.length?top+208+cardHeight/2+58:top+cardHeight/2+64;
 detached.forEach((n,i)=>positions.set(n.id,{x:margin+cardWidth/2+i*242,y:top+208}));
 const isPhysical=(e)=>ids.has(e.source)&&ids.has(e.target);
 const lines=edges.map((e,index)=>{
  const a=positions.get(e.source),b=positions.get(e.target);if(!a||!b)return'';
  const horizontal=isPhysical(e),left=a.x<b.x;
  let x1=a.x,y1=a.y,x2=b.x,y2=b.y,path,labelX,labelY;
  if(horizontal){x1+=left?cardWidth/2:-cardWidth/2;x2+=left?-cardWidth/2:cardWidth/2;
   if(lanes.has(e.id)){const lane=lanes.get(e.id),offset=(routed.findIndex(r=>r.id===e.id)-(routed.length-1)/2)*12,ax=a.x+offset,bx=e.source===e.target?a.x+offset+54:b.x+offset;path=`M${ax} ${a.y-cardHeight/2}V${lane}H${bx}V${b.y-cardHeight/2}`;labelX=(ax+bx)/2;labelY=lane;}
   else{path=`M${x1} ${y1}H${x2}`;labelX=(x1+x2)/2;labelY=y1;}
  }else{
   const down=b.y>a.y;y1+=down?cardHeight/2:-cardHeight/2;y2+=down?-cardHeight/2:cardHeight/2;
   const siblings=edges.filter(r=>pairKey(r)===pairKey(e)),offset=(siblings.findIndex(r=>r.id===e.id)-(siblings.length-1)/2)*36;x1+=offset;x2+=offset;
   const middle=(y1+y2)/2;path=Math.abs(x1-x2)<1?`M${x1} ${y1}V${y2}`:`M${x1} ${y1}V${middle}H${x2}V${y2}`;labelX=x2;labelY=middle;
  }
  const sourceLabel=topologyDetailed?e.sourcePort:shortPort(e.sourcePort);
  const target=nodes.find(n=>n.id===e.target);
  const targetLabel=topologyDetailed?e.targetPort:target?.kind==='phone'?'LAN':shortPort(e.targetPort);
  const label=horizontal?(left?sourceLabel+' ↔ '+targetLabel:targetLabel+' ↔ '+sourceLabel):e.confirmed?sourceLabel+(targetLabel?' ↔ '+targetLabel:''):sourceLabel;
  const badgeWidth=Math.max(40,label.length*7.2+20);
  return `<g class="topology-link ${highlighted.has(e.id)?'route-highlight':route?'route-muted':''}" data-edge-id="${esc(e.id)}"><title>${esc(e.sourcePort+' ↔ '+(e.targetPort||'неизвестен')+' · '+e.evidence)}</title><path class="graph-edge ${e.confirmed?'':'inferred'}" d="${path}"/><g class="connection-label" transform="translate(${labelX},${labelY})"><rect x="${-badgeWidth/2}" y="-14" width="${badgeWidth}" height="28" rx="7"/><text text-anchor="middle" y="5">${esc(label)}</text></g></g>`;
 }).join('');
 const shapes=nodes.map(n=>{const p=positions.get(n.id);if(!p)return'';const type={router:'Маршрутизатор',switch:'Коммутатор',phone:'Клиент',computer:'Клиент',pc:'Компьютер',endpoint:'Клиент',neighbor:'Сосед'}[n.kind]||'Устройство';
  const title=topologyTitle(n),subtitle=topologySubtitle(n),detail=n.kind==='computer'||n.kind==='pc'?n.detail.split(' · ')[0]:n.detail;
  return `<g class="graph-node simple-node ${n.deviceAddress===selected?'selected':''} ${n.status!=='online'?'graph-offline':''}" transform="translate(${p.x-cardWidth/2},${p.y-cardHeight/2})" tabindex="0" role="button" aria-label="${esc(n.label+' '+n.detail)}" data-node="${esc(n.deviceAddress||'')}" data-node-id="${esc(n.id)}"><title>${esc(n.label+' · '+n.detail)}</title><rect width="${cardWidth}" height="${cardHeight}" rx="12"/><g transform="translate(16,28)">${topologyIcon(n.kind)}</g><circle class="node-status ${n.status==='online'?'online':'offline'}" cx="197" cy="16" r="3.5"/><text class="simple-node-type" x="65" y="21">${type}</text><text class="simple-node-title" x="65" y="44">${esc(title.length>20?title.slice(0,19)+'…':title)}</text><text class="simple-node-subtitle" x="65" y="65">${esc(subtitle.length>23?subtitle.slice(0,22)+'…':subtitle)}</text>${topologyDetailed?`<text class="simple-node-detail" x="16" y="93">${esc(detail.length>28?detail.slice(0,27)+'…':detail)}</text>`:''}</g>`;
 }).join('');
 return `<section class="card simple-topology ${full?'topology-full':''}"><div class="card-head"><div><h2>Схема подключения</h2><p>Нажмите на устройство, чтобы открыть сведения и порты</p></div><div class="card-tools"><button class="button small ${topologyDetailed?'active':''}" data-action="topology-details" aria-pressed="${topologyDetailed}">IP и детали</button>${!full?'<a class="button small" href="#topology">Развернуть ⛶</a>':''}</div></div><div class="topology-area">${nodes.length?`<svg class="topology-svg" viewBox="0 0 ${width} ${height}" role="img" aria-label="Автоматическая схема подключения сети"><g class="graph-content">${lines}${shapes}</g></svg>`:'<div class="empty">После опроса здесь появится схема подключённых устройств.</div>'}<div class="graph-zoom"><button class="icon-button" data-action="zoom-out" aria-label="Уменьшить схему">−</button><button class="icon-button" data-action="zoom-reset" aria-label="Сбросить масштаб">⛶</button><button class="icon-button" data-action="zoom-in" aria-label="Увеличить схему">+</button></div></div><div class="graph-legend"><span><i class="legend-line"></i>Подтверждённая связь</span><span><i class="legend-line dashed"></i>Устройство видно за портом</span><span class="simple-graph-tip">На линиях — номера портов</span></div></section>`;
}
function showNodeDetails(id){
 const n=state.topology.nodes.find(n=>n.id===id);if(!n)return;
 const d=state.devices.find(d=>d.address===n.deviceAddress);
 const links=state.topology.edges.filter(e=>e.source===id||e.target===id);
 const mac=n.detail.match(/(?:[0-9A-F]{2}:){5}[0-9A-F]{2}/i)?.[0]||d?.chassisId||'—';
 const ip=d?.address||n.ip||'Неизвестен (нет в ARP-таблице)';
 $('#node-content').innerHTML=`<div class="dialog-head"><div><h2 id="node-title">${esc(topologyTitle(n))}</h2><p>${esc(n.label)}</p></div><button class="icon-button" data-action="close-node" aria-label="Закрыть сведения">×</button></div><div class="dialog-body"><dl class="detail-grid"><div><dt>Состояние</dt><dd>${n.status==='online'?'Обнаружен в сети':'Нет свежих данных'}</dd></div><div><dt>IP-адрес</dt><dd>${esc(ip)}</dd></div><div><dt>MAC-адрес</dt><dd class="mono">${esc(mac)}</dd></div><div><dt>Производитель</dt><dd>${esc(n.vendor||'Не определён')}</dd></div>${d?'':`<div><dt>Имя</dt><dd>${n.hostName?esc(n.hostName)+` <span class="micro">· ${esc(n.nameSource)}</span>`:'Не определено <span class="micro">· не ответил на NetBIOS/mDNS и не передал имя по LLDP</span>'}</dd></div>`}<div><dt>Модель / имя</dt><dd>${esc(d?.model||topologySubtitle(n))}</dd></div></dl><div class="dialog-section"><h3>Подключения</h3>${links.map(e=>{const other=state.topology.nodes.find(node=>node.id===(e.source===id?e.target:e.source));return `<div class="node-connection"><strong>${esc(other?topologyTitle(other):'Устройство')}</strong><span>${esc(e.sourcePort)} ↔ ${esc(e.targetPort||'порт неизвестен')}</span><small>${e.confirmed?'Подтверждено LLDP':'MAC виден за портом; точный путь не установлен'}</small></div>`;}).join('')||'<p>Подключения пока не обнаружены.</p>'}</div></div><div class="dialog-actions">${!d&&clients.some(c=>c.mac===n.mac)?`<button class="button primary" data-client="${esc(n.mac)}" data-action="close-node">Карточка устройства</button>`:''}${d?`<button class="button primary" data-inspect-device="${esc(d.address)}">Открыть порты устройства</button>`:''}<button class="button" data-action="close-node">Готово</button></div>`;
 if(!$('#node-dialog').open)$('#node-dialog').showModal();
}
function matches(p){return (filter==='all'||filter==='up'&&p.admin==='up'&&p.oper==='up'||filter==='down'&&p.admin==='up'&&p.oper==='down'||filter==='disabled'&&portClosed(p)||filter==='candidates'&&p.candidate||filter==='protected'&&p.protected)&&(!query||JSON.stringify(p).toLowerCase().includes(query.toLowerCase()));}
function portRows(d){
 const ports=d.ports.filter(matches);
 return ports.length?ports.map(p=>{
 const neighbor=d.neighbors.filter(n=>n.localIfIndex===p.ifIndex).map(n=>n.remoteName).join(', ');
 return `<tr class="port-row" data-port="${p.ifIndex}" data-address="${esc(d.address)}" tabindex="0" aria-label="Порт ${esc(p.name)}, ${portText(p)}"><td><strong>${esc(p.name)}</strong><span class="table-sub">ifIndex ${p.ifIndex}${p.alias?' · '+esc(p.alias):''}</span></td><td><span class="cell-status"><span class="dot ${p.quarantined?'violet':p.oper==='up'&&p.admin==='up'?'green':p.admin==='down'?'amber':'slate'}"></span>${portText(p)}</span><span class="table-sub">Admin: ${esc(p.admin)} · Link: ${esc(p.oper)}${p.stpState&&!(p.stpState==='disabled'&&p.oper!=='up')?' · STP: '+esc(stpText(p.stpState)):''}</span>${p.inBps!=null&&p.oper==='up'?`<span class="table-sub">↓ ${rate(p.inBps)} · ↑ ${rate(p.outBps)}${p.loadPercent!=null&&p.loadPercent>=1?' · '+p.loadPercent+' %':''}</span>`:''}${p.issue?`<span class="table-sub issue-text">▲ ${esc(p.issue)}</span>`:''}</td><td>${p.pvid?chip(p.pvid):'—'}${p.taggedVlans.length?`<span class="table-sub">tagged ${p.taggedVlans.join(', ')}</span>`:''}</td><td>${neighbor?`<strong>${esc(neighbor)}</strong>`:p.macs.length?`<span class="mono">${esc(p.macs[0].address)}</span>${(i=>i.name||i.vendor||i.ip?`<span class="table-sub">${esc([i.name,i.vendor,i.ip].filter(Boolean).join(' · '))}</span>`:'')(macInfo(p.macs[0].address))}`:'<span class="micro">Нет обнаруженных устройств</span>'}${p.macs.length?`<span class="table-sub">${p.macs.length} MAC · ${[...new Set(p.macs.map(m=>m.vlan).filter(Boolean))].map(v=>'VLAN '+v).join(', ')}</span>`:''}</td><td><span class="${p.candidate?'candidate-text':p.protected?'protected-text':''}">${p.protected?'◇ ':p.candidate?'◷ ':''}${esc(p.decision)}</span>${p.manualUntil&&new Date(p.manualUntil)>new Date()?`<span class="table-sub">До ${date(p.manualUntil)}</span>`:''}</td><td><button class="button small" data-open-port="${p.ifIndex}" data-address="${esc(d.address)}">Управление</button></td></tr>`;
 }).join(''):'<tr><td class="empty" colspan="6">Нет портов, соответствующих фильтру.</td></tr>';
}
function portPanel(){
 const d=currentDevice();if(!d)return'<section class="card"><div class="empty">Устройства ещё не обнаружены. Запустите опрос.</div></section>';
 const filters=[['all','Все порты'],['up','Активные'],['down','Без линка'],['disabled','Отключённые'],['candidates','Кандидаты'],['protected','Защищённые']];
 return `<div class="section-title"><h2>Устройства и порты</h2><div class="device-tabs">${state.devices.map(n=>`<button class="device-tab ${n.address===d.address?'active':''}" data-device="${esc(n.address)}"><span class="dot ${n.status==='online'?'green':'amber'}"></span>${esc(n.name)}</button>`).join('')}</div></div><section class="card" id="device-panel"><div class="card-head"><div class="device-info"><div class="device-icon">▤</div><div><h2>${esc(d.name)} <span class="micro mono">${esc(d.address)}</span></h2><p class="device-model" title="${esc(d.model)}">${esc(d.model||'Модель не определена')}</p></div></div><div class="device-meta">${chip(statusText(d),d.status==='online'?'success':'error')}<span class="micro">${d.ports.length} портов</span>${d.unsavedChanges?chip('Есть несохранённые изменения','warning'):''}${['dlink1210','dlink1250'].includes(d.profile)?`<button class="button small" data-save-config="${esc(d.address)}" title="${d.lastConfigSave?'Последнее сохранение '+date(d.lastConfigSave):'Записать текущую конфигурацию в энергонезависимую память свича'}">⤓ Сохранить конфигурацию</button>`:''}${state.mode==='demo'?`<button class="button small" data-demo-device="${esc(d.address)}" data-value="${d.status!=='online'}">${d.status==='online'?'Имитировать сбой':'Восстановить связь'}</button>`:''}</div></div>${d.error?`<div class="notice error">${esc(d.error)}</div>`:''}${d.warnings.length?`<div class="notice warning">${d.warnings.map(esc).join(' · ')}</div>`:''}<div class="ports-panel"><div class="port-grid">${d.ports.map(p=>`<button class="port-tile ${portStatus(p)} ${pendingPorts.has(d.address+':'+p.ifIndex)?'pending':''}" data-port="${p.ifIndex}" data-address="${esc(d.address)}" title="${esc(p.name+' · '+portText(p)+' · '+p.decision)}" aria-label="Порт ${esc(p.name)}, ${portText(p)}">${p.protected?'<span class="protect-mark">◆</span>':''}<span class="jack"></span><span>${p.number??esc(p.name)}</span></button>`).join('')}</div><div class="port-legend"><span><i class="legend-square"></i>Активен</span><span><i class="legend-square down"></i>Нет линка</span><span><i class="legend-square disabled"></i>Отключён</span><span><i class="legend-square quarantine"></i>Карантин</span><span><i class="legend-square candidate"></i>Кандидат</span><span>◆ Защищён</span><span class="micro">Нажмите на порт для управления</span></div></div><div class="filterbar"><div class="filters">${filters.map(([value,label])=>`<button class="filter ${filter===value?'active':''}" data-filter="${value}">${label}</button>`).join('')}</div><label class="search"><input id="port-search" placeholder="Поиск по порту, MAC, VLAN…" aria-label="Поиск портов" value="${esc(query)}"></label></div><div class="table-wrap"><table><thead><tr><th>Порт</th><th>Состояние</th><th>VLAN</th><th>Подключение</th><th>Автоматика</th><th></th></tr></thead><tbody id="port-rows">${portRows(d)}</tbody></table></div><div class="auto-strip"><div><strong>◇ Автоматическое отключение свободных портов</strong><p>${settings.requiredDownObservations} успешных опроса · простой ${settings.inactiveMinutes} мин · защита магистралей${automationMode()==='dry'?' · <b>пробный режим: порты не закрываются, решения пишутся в журнал</b>':''}</p></div><div class="segmented" role="group" aria-label="Режим автоматики">${[['off','Выключено'],['dry','Пробный'],['on','Боевой']].map(([v,l])=>`<button class="${automationMode()===v?'active '+v:''}" data-automation="${v}" aria-pressed="${automationMode()===v}">${l}</button>`).join('')}</div></div></section>`;
}
function deviceCards(){return `<section class="device-cards">${state.devices.map(d=>`<article class="card device-card" data-device="${esc(d.address)}" tabindex="0" role="button" aria-label="Открыть ${esc(d.name)}"><div class="card-tools">${chip(d.profile==='router'?'Маршрутизатор':'Коммутатор')}${chip(statusText(d),d.status==='online'?'success':'error')}<button class="icon-button rename-button" data-rename="${esc(d.address)}" title="Переименовать устройство" aria-label="Переименовать ${esc(d.name)}">✎</button></div><h2>${esc(d.name)}</h2><div class="device-model">${esc(d.model)}</div><p class="mono">${esc(d.address)}</p><hr><div class="device-card-stats"><div><strong>${d.ports.length}</strong>портов</div><div><strong>${d.ports.filter(p=>p.admin==='up'&&p.oper==='up').length}</strong>активных</div><div><strong>${d.ports.filter(p=>p.protected).length}</strong>защищённых</div></div></article>`).join('')}</section>`;}
const actions={'scan':'Опрос сети','settings':'Настройки','discovery':'Обнаружение','open':'Открытие порта','close':'Закрытие порта','auto-close':'Автоотключение','protection':'Защита порта','simulation':'Демонстрация','auto-close-dryrun':'Пробный режим','save-config':'Сохранение конфигурации','access-test':'Проверка доступа','new-device':'Новое устройство'};
const results={success:'Выполнено',failed:'Ошибка',pending:'Отправка',skipped:'Только запись',warning:'Внимание'};
function auditTable(){return `<section class="card"><div class="card-head"><h2>История операций</h2><span class="micro">Последние ${audit.length} записей · локальная SQLite</span></div><div class="table-wrap"><table><thead><tr><th>Время</th><th>Действие</th><th>Устройство / порт</th><th>Причина</th><th>Результат</th><th>Режим</th></tr></thead><tbody>${audit.length?audit.map(e=>`<tr><td class="mono">${date(e.at)}</td><td><strong>${esc(actions[e.action]||e.action)}</strong></td><td class="mono">${esc(e.device||'—')}${e.port?`<span class="table-sub">Порт ${esc(e.port)}</span>`:''}</td><td>${esc(e.reason)}</td><td><span class="audit-result ${esc(e.result)}">${results[e.result]||esc(e.result)}</span></td><td>${chip(e.mode==='demo'?'Демо':'Стенд')}</td></tr>`).join(''):'<tr><td class="empty" colspan="6">Здесь появятся результаты опросов и управления портами.</td></tr>'}</tbody></table></div></section>`;}
function settingsForm(){
 const s=settings;
 return `<form id="settings-form"><div class="settings-layout"><div><section class="card"><div class="card-head"><div><h2>Подключение к сети</h2><p>Выберите интерфейс стенда. Команды портам и фоновое обновление работают независимо.</p></div>${chip(s.mode==='demo'?'Демонстрация':'Учебный стенд',s.mode==='demo'?'':'success')}</div><div class="settings-body"><div class="form-grid"><label class="field">Режим работы<select name="mode"><option value="demo" ${s.mode==='demo'?'selected':''}>Демонстрационный стенд</option><option value="network" ${s.mode==='network'?'selected':''}>Реальное оборудование</option></select><small>В деморежиме запросы к сети не отправляются.</small></label><label class="field">Диапазон стенда<input name="discoveryCidr" value="${esc(s.discoveryCidr)}" required><small>Частная IPv4-подсеть /22–/30. Для /22 полный поиск проверяет 1022 адреса и занимает несколько минут.</small></label><label class="field full">Локальный адрес интерфейса стенда<select name="localAddress"><option value="">Выберите подключённый к стенду интерфейс</option>${setup.interfaces.map(n=>`<option value="${esc(n.address)}" ${s.localAddress===n.address?'selected':''}>${esc(n.name)} · ${esc(n.address)}/${n.prefix}</option>`).join('')}${s.localAddress&&!setup.interfaces.some(n=>n.address===s.localAddress)?`<option value="${esc(s.localAddress)}" selected>${esc(s.localAddress)} · сейчас отсутствует</option>`:''}</select><small>Для сетевого режима адрес должен принадлежать подсети стенда. Мобильная раздача и ZeroTier для этого не подходят.</small></label><label class="field full">Устройства и профили<textarea name="targets" rows="4" spellcheck="false">${esc(s.targets.map(t=>t.address+' '+t.profile).join('\n'))}</textarea><small>Одна строка на устройство: IP и профиль. Профили: dlink1210, dlink1250, router, observe. Новые устройства обнаруживаются в режиме observe.</small></label></div><label class="check-field"><input type="checkbox" name="discoveryEnabled" ${s.discoveryEnabled?'checked':''}><span>Автоматически находить коммутаторы<small>SNMP-проверка адресов только внутри диапазона стенда, до 8 одновременно. Фоновый поиск только добавляет новые адреса; если стенд пересобран, нажмите «Переобнаружить сеть».</small></span></label><div class="form-grid"><label class="field">Забывать не отвечающие найденные устройства, часов<input type="number" name="forgetDiscoveredHours" min="0" max="8760" value="${s.forgetDiscoveredHours??24}" required><small>Только устройства, добавленные поиском, с профилем observe. 0 — не забывать. Добавленные вручную и с назначенным профилем не удаляются.</small></label><div class="field">Переобнаружение<button class="button small" type="button" data-action="rediscover" ${rediscovering?'disabled':''}>⌕ Переобнаружить сеть</button><small>Сканирует сохранённый диапазон заново, включая известные адреса. Сначала сохраните изменённые настройки.</small></div></div><div class="form-divider"></div><h3>Топология без логина и пароля</h3><p class="micro">Используется доступное чтение SNMP и данные LLDP. В вашем стенде чтение public уже включено.</p><label class="check-field"><input type="checkbox" name="automaticReadAccess" ${s.automaticReadAccess!==false?'checked':''}><span>Автоматическое чтение public<small>Логин администратора не нужен. Если свич запрещает public, укажите свою community чтения ниже. Без доступа к данным точные соединения определить нельзя.</small></span></label><div class="form-grid credentials-fields"><label class="field">Community для чтения<input type="password" name="readCommunity" autocomplete="off" placeholder="${setup.credentials.readConfigured?'Настроена · оставить без изменений':'Не настроена'}"><small>${setup.credentials.readConfigured?'Чтение настроено':'Для сетевого режима нужен доступ на чтение'}</small></label><label class="field">Community для записи<input type="password" name="writeCommunity" autocomplete="off" placeholder="${setup.credentials.writeConfigured?'Настроена · оставить без изменений':'Не настроена'}"><small>${setup.credentials.writeConfigured?'Запись настроена':'Для изменения ifAdminStatus нужен доступ на запись'}</small></label></div><label class="check-field"><input type="checkbox" name="replaceCredentials"><span>Сохранить новые community<small>Без этой галочки введённые значения не сохраняются и программа продолжает работать со старыми. Сохраняются только заполненные поля. Пустое поле оставляет прежнее значение.</small></span></label><div class="access-test"><button class="button small" type="button" data-action="test-access">Проверить доступ к устройствам</button><span class="micro">Один SNMP-запрос на устройство с каждой сохранённой community, без подстановки public.</span><div id="access-results"></div></div><div class="form-divider"></div><h3>Сохранение конфигурации свича</h3><p class="micro">Команда <span class="mono">save</span> (DGS-1210) или <span class="mono">copy running-config startup-config</span> (DGS-1250) по Telnet. Нужна учётная запись администратора свича. Без сохранения закрытые порты могут открыться после перезагрузки свича.</p><div class="form-grid credentials-fields"><label class="field">Логин администратора<input name="adminUser" autocomplete="off" value="${esc(setup.credentials.adminUser||'')}" placeholder="admin"></label><label class="field">Пароль администратора<input type="password" name="adminPassword" autocomplete="new-password" placeholder="${setup.credentials.adminConfigured?'Настроен · оставить без изменений':'Не настроен'}"></label></div>${setup.credentials.adminLoginRejected?'<div class="notice error">Свич отклонил логин или пароль администратора. Автосохранение конфигурации остановлено, чтобы не заблокировать учётную запись. Укажите верные данные ниже.</div>':''}<label class="check-field"><input type="checkbox" name="replaceAdmin"><span>Сохранить логин и пароль администратора<small>Хранятся в secrets.json рядом с базой, не в настройках и не в экспорте. Telnet передаёт пароль открытым текстом — только для изолированной сети.</small></span></label><label class="check-field"><input type="checkbox" name="saveConfigAfterChange" ${s.saveConfigAfterChange?'checked':''}><span>Сохранять конфигурацию после каждого изменения порта<small>Иначе изменения отмечаются как несохранённые, кнопка «Сохранить конфигурацию» — на панели устройства.</small></span></label><div class="form-divider"></div><h3>Терминалы</h3><p class="micro">Консоль Telnet открывается прямо в программе. Для MikroTik можно запустить установленный WinBox: он откроется с IP устройства.</p><div class="form-grid"><label class="field full">Путь к WinBox<input name="winBoxPath" value="${esc(s.winBoxPath||'')}" placeholder="C:\\Tools\\winbox64.exe" spellcheck="false" autocomplete="off"><small>Полный путь к winbox.exe или winbox64.exe. Пустое поле выключает кнопку WinBox.</small></label></div></div></section><section class="card"><div class="card-head"><div><h2>Политика портов</h2><p>Кандидаты доступны в предпросмотре при выключенной автоматике</p></div></div><div class="settings-body"><div class="form-grid"><label class="field">Обновлять состояние портов, секунды<input type="number" name="scanIntervalSeconds" min="10" max="3600" value="${s.scanIntervalSeconds}" required></label><label class="field">Искать новые устройства, секунды<input type="number" name="discoveryIntervalSeconds" min="30" max="86400" value="${s.discoveryIntervalSeconds||300}" required><small>Долгий поиск выполняется отдельно от управления портами.</small></label><label class="field">Порог простоя, минуты<input type="number" name="inactiveMinutes" min="1" max="10080" value="${s.inactiveMinutes}" required></label><label class="field">Успешных опросов подряд<input type="number" name="requiredDownObservations" min="2" max="100" value="${s.requiredDownObservations}" required></label><label class="field">Защита после открытия, минуты<input type="number" name="manualOpenGraceMinutes" min="1" max="1440" value="${s.manualOpenGraceMinutes}" required></label></div><label class="check-field"><input type="checkbox" name="networkWritesEnabled" ${s.networkWritesEnabled?'checked':''}><span>Разрешить изменение реальных портов<small>Команды выполняются через SNMP SET с последующей проверкой. После перезапуска разрешение выключается.</small></span></label><label class="check-field"><input type="checkbox" name="automationEnabled" ${s.automationEnabled?'checked':''}><span>Автоматически закрывать подходящие порты<small>Только после выдержки времени, повторных опросов и проверки отсутствия устройств.</small></span></label><label class="check-field"><input type="checkbox" name="automationDryRun" ${s.automationDryRun?'checked':''}><span>Пробный режим автоматики<small>Порты не закрываются: в журнал пишется, какой порт и когда был бы закрыт. Пробный режим сохраняется после перезапуска, боевой — нет.</small></span></label><label class="check-field"><input type="checkbox" name="resolveClientNames" ${s.resolveClientNames!==false?'checked':''}><span>Определять имена компьютеров<small>По IP из ARP-таблиц стенда программа спрашивает у самого компьютера его имя: NetBIOS (UDP 137, Windows) и mDNS (UDP 5353, Linux/macOS). По одному пакету на адрес, только частные адреса, повтор — раз в час.</small></span></label><label class="check-field"><input type="checkbox" name="readHostInventory" ${s.readHostInventory!==false?'checked':''}><span>Читать характеристики компьютеров по SNMP<small>Процессор, память, диски, ОС и программы (HOST-RESOURCES-MIB) с компьютеров, где включён SNMP-агент. Используется отдельная community для компьютеров (ниже); community свичей компьютерам не отправляется. Один опрос на компьютер раз в 30 минут.</small></span></label><div class="form-grid credentials-fields"><label class="field">Community для компьютеров<input type="password" name="hostCommunity" autocomplete="off" placeholder="${setup.credentials.hostCommunityConfigured?'Настроена · оставить без изменений':'Не задана · используется public'}"><small>Задайте, если на компьютерах настроена не public. Сохраняется сразу при заполнении поля.</small></label></div><label class="check-field"><input type="checkbox" name="alertNewDevices" ${s.alertNewDevices!==false?'checked':''}><span>Оповещать о новых устройствах на клиентских портах<small>Первый опрос каждого порта запоминает уже подключённые устройства без оповещений.</small></span></label><div class="form-divider"></div><h3>Закрытие порта</h3><div class="form-grid"><label class="field">Способ закрытия<select name="closePortMode"><option value="quarantine" ${s.closePortMode!=='shutdown'?'selected':''}>Карантинный VLAN — порт видит подключения</option><option value="shutdown" ${s.closePortMode==='shutdown'?'selected':''}>Отключение порта</option></select><small>В карантине порт остаётся включённым, но изолирован: если в него что-то воткнут, программа сразу сообщит. Порт с VLAN с тегом (например, голосовым для IP-телефона) всегда закрывается отключением.</small></label><label class="field">VLAN карантина<input type="number" name="quarantineVlan" min="2" max="4094" value="${s.quarantineVlan??999}" required><small>Создаётся на свиче автоматически. Не добавляйте его на магистрали и на роутер. Номер нельзя менять, пока есть закрытые в карантин порты.</small></label></div></div><div class="form-footer"><span class="save-state">Действует на этом компьютере</span><button class="button primary" type="submit">Сохранить настройки</button></div></section>${telegramSettings(s)}</div><aside class="card settings-aside"><h3>Защита соединений</h3><p>Нулевой трафик не означает, что порт свободен. Автоматика учитывает состояние линка, соседей и MAC-таблицы.</p><dl><dt>LAB-SW1</dt><dd>Порты 7–10 защищены профилем. Клиентские — 1–6.</dd><dt>LAB-SW2</dt><dd>Порт 1 — магистраль. 23–24 — управление. 25–28 — SFP+. Клиентские — 2–22.</dd><dt>Неизвестные устройства</dt><dd>Все порты защищены до назначения подходящего профиля.</dd><dt>Потеря связи</dt><dd>Состояние становится неизвестным, накопленные наблюдения простоя сбрасываются.</dd></dl><p>Профили сверяются с моделью из SNMP. Поддержку записи и сохранение настроек после перезагрузки нужно проверить на оборудовании.</p></aside></div></form>`;
}
function render(){
 const p=page();$('#breadcrumb').textContent=names[p];document.querySelectorAll('nav a').forEach(a=>a.classList.toggle('active',a.dataset.page===p));
 let content='';
 if(p==='overview')content=heading('Обзор сети','Устройства, соединения и состояние портов в одном месте')+notices()+metrics()+topology()+portPanel();
 if(p==='devices')content=heading('Коммутаторы и устройства','Инвентаризация оборудования и управление подключениями')+notices()+deviceCards()+portPanel();
 if(p==='topology')content=heading('Топология сети','Автоматическая схема по данным оборудования')+notices()+topology(true)+chainAnalysis()+`<details class="connection-details"><summary>Список соединений и технические сведения</summary><section class="card"><div class="card-head"><h2>Обнаруженные связи</h2></div><div class="table-wrap"><table><thead><tr><th>Откуда</th><th>Порт</th><th>Куда</th><th>Порт</th><th>Основание</th></tr></thead><tbody>${state.topology.edges.map(e=>`<tr><td>${esc(state.topology.nodes.find(n=>n.id===e.source)?.label||e.source)}</td><td class="mono">${esc(e.sourcePort)}</td><td>${esc(state.topology.nodes.find(n=>n.id===e.target)?.label||e.target)}</td><td class="mono">${esc(e.targetPort||'Неизвестен')}</td><td>${chip(e.evidence,e.confirmed?'success':'')}</td></tr>`).join('')||'<tr><td colspan="5" class="empty">Связи ещё не обнаружены.</td></tr>'}</tbody></table></div></section></details>`;
 if(p==='audit')content=heading('Журнал действий','Опросы, ручные команды и результаты автоматического управления')+auditTable();
 if(p==='report')content=reportPage();
 if(p==='clients')content=clientsPage();
 if(p==='settings')content=heading('Настройки','Подключение к стенду и правила работы с портами',false)+settingsForm();
 if(p==='terminals')content=terminalsPage();
 if(p==='traffic'){content=trafficPage();if(!trafficView)loadTraffic().then(()=>{if(page()==='traffic')render();});}
 $('#main').innerHTML=content;zoom=1;document.body.classList.toggle('page-terminals',p==='terminals');updateTerminalDock();
 if(p==='terminals'&&!consolesProbed)setTimeout(()=>probeConsoles(true));
 $('#port-search')?.addEventListener('input',e=>{query=e.target.value;$('#port-rows').innerHTML=portRows(currentDevice());});
 $('#settings-form')?.addEventListener('submit',saveSettings);
 $('#client-search')?.addEventListener('input',e=>{clientQuery=e.target.value;$('#client-rows').innerHTML=clientRows(clients.filter(clientMatches));});
 $('#report-period')?.addEventListener('change',e=>{reportPeriod=Number(e.target.value);loadReportAudit();});
 $('#report-scans')?.addEventListener('change',e=>{reportScans=e.target.checked;render();});
 if(p==='report'&&reportAudit===null)loadReportAudit();
}
async function saveSettings(e){
 e.preventDefault();try {const f=new FormData(e.target);
 const targets=f.get('targets').split('\n').map(l=>l.trim()).filter(Boolean).map(l=>{const parts=l.split(/\s+/);if(parts.length>2)throw new Error('В строке устройства нужны только IP и профиль.');return {address:parts[0],profile:parts[1]||'observe'};});
 const next={...settings,mode:f.get('mode'),localAddress:f.get('localAddress'),discoveryCidr:f.get('discoveryCidr').trim(),targets,winBoxPath:(f.get('winBoxPath')||'').trim(),closePortMode:f.get('closePortMode')||'quarantine',telegramChatId:(f.get('telegramChatId')||'').trim(),telegramEvents:telegramEvents.map(([k])=>k).filter(k=>f.has('tg:'+k))};
 for(const key of ['scanIntervalSeconds','discoveryIntervalSeconds','inactiveMinutes','requiredDownObservations','manualOpenGraceMinutes','forgetDiscoveredHours','quarantineVlan','trafficSampleSeconds','highLoadPercent','errorThreshold'])next[key]=Number(f.get(key));
 for(const key of ['automationEnabled','automationDryRun','saveConfigAfterChange','alertNewDevices','resolveClientNames','readHostInventory','networkWritesEnabled','discoveryEnabled','automaticReadAccess','telegramEnabled'])next[key]=f.has(key);
 await run(async()=>{const cred={};if(f.has('replaceCredentials')){if(f.get('readCommunity'))cred.readCommunity=f.get('readCommunity');if(f.get('writeCommunity'))cred.writeCommunity=f.get('writeCommunity');}if(f.get('hostCommunity'))cred.hostCommunity=f.get('hostCommunity');if((f.get('telegramToken')||'').trim())cred.telegramToken=f.get('telegramToken').trim();if(f.has('replaceAdmin'))Object.assign(cred,{adminUser:f.get('adminUser').trim(),adminPassword:f.get('adminPassword')});if(Object.keys(cred).length)await api('credentials','PUT',cred);await api('settings','PUT',next);},'Настройки сохранены');} catch(error){toast(error.message,true);}
}
function openPort(address,index){confirmingPort=false;dialogPort={address,index};portTraffic=null;renderPortDialog();if(!$('#port-dialog').open)$('#port-dialog').showModal();loadPortTraffic().then(()=>{if(dialogPort?.address===address&&dialogPort.index===index&&!confirmingPort)renderPortDialog();});}
function renderPortDialog(){
 const d=state.devices.find(d=>d.address===dialogPort?.address),p=d?.ports.find(p=>p.ifIndex===dialogPort.index);if(!d||!p){$('#port-dialog').close();dialogPort=null;return;}
 $('#port-content').innerHTML=`<div class="dialog-head"><div><h2 id="port-title">Порт ${esc(p.name)}</h2><p>${esc(d.name)} · ${esc(d.address)} · ifIndex ${p.ifIndex}</p></div><button class="icon-button" data-action="close-dialog" aria-label="Закрыть">×</button></div><div class="dialog-body"><dl class="detail-grid"><div><dt>Административное состояние</dt><dd>${p.admin==='up'?'Включён':p.admin==='down'?'Отключён':'Неизвестно'}</dd></div><div><dt>Физический линк</dt><dd>${p.oper==='up'?'Поднят':p.oper==='down'?'Отсутствует':'Неизвестно'}</dd></div><div><dt>VLAN / PVID</dt><dd>${p.pvid??'—'}${p.taggedVlans.length?' · tagged '+p.taggedVlans.join(', '):''}</dd></div><div><dt>Скорость</dt><dd>${p.speedMbps?p.speedMbps+' Мбит/с':'Неизвестна'}</dd></div><div><dt>Трафик</dt><dd>${p.inBps!=null?`↓ ${rate(p.inBps)} · ↑ ${rate(p.outBps)}`:'—'}<span class="table-sub">всего ↓ ${bytes(p.inOctets)} · ↑ ${bytes(p.outOctets)} · ошибок ${p.inErrors+p.outErrors}</span></dd></div><div><dt>STP</dt><dd>${p.stpState==='disabled'&&p.oper!=='up'?'Не участвует (нет линка)':esc(stpText(p.stpState))}</dd></div><div><dt>Наблюдения без линка</dt><dd>${p.downObservations} / ${settings.requiredDownObservations}</dd></div><div><dt>Начало простоя</dt><dd>${p.downSince?date(p.downSince):'Не наблюдается'}</dd></div></dl><div class="notice ${p.candidate?'warning':''}">${esc(p.decision)}${p.manualUntil&&new Date(p.manualUntil)>new Date()?' · до '+date(p.manualUntil):''}</div>${portHealthSection(d,p)}<div class="dialog-section"><h3>Обнаруженные устройства</h3>${d.neighbors.filter(n=>n.localIfIndex===p.ifIndex).map(n=>`<p>${esc(n.remoteName)} · ${esc(n.remotePort)} · LLDP</p>`).join('')}${p.macs.map(m=>{const i=macInfo(m.address);return `<p>${clients.some(c=>c.mac===m.address)?`<button class="link-button mono" data-client="${esc(m.address)}">${esc(m.address)}</button>`:`<span class="mono">${esc(m.address)}</span>`} ${m.vlan?'· VLAN '+m.vlan:''}${i.name?' · <strong>'+esc(i.name)+'</strong>':''}${i.vendor?' · '+esc(i.vendor):''}${i.ip?' · <span class="mono">'+esc(i.ip)+'</span>':''}</p>`;}).join('')||'<p>MAC-адреса не обнаружены.</p>'}</div><div class="dialog-section"><h3>Ручное исключение</h3><p>Исключение действует на автоматику. Занятые клиентские порты можно отключать вручную с подтверждением.</p><button class="button small" data-action="exclude">${p.protectionReason==='Исключён вручную'?'Снять ручное исключение':'Исключить из автоматики'}</button></div>${state.mode==='demo'?`<div class="dialog-section"><h3>Симулятор подключения</h3><p>Учебный сценарий для проверки реакции на появление и исчезновение кабеля.</p><button class="button small" data-action="demo-link" data-value="${p.oper!=='up'}" ${p.admin!=='up'?'disabled':''}>${p.oper==='up'?'Отсоединить кабель':'Подключить кабель'}</button></div>`:''}<div id="close-confirmation"></div></div><div class="dialog-actions"><button class="button primary" data-action="port-open" ${!portClosed(p)||pendingPorts.has(d.address+':'+p.ifIndex)?'disabled':''}>Открыть порт</button><button class="button danger" data-action="port-close" ${!p.manualAllowed||portClosed(p)||pendingPorts.has(d.address+':'+p.ifIndex)?'disabled':''}>Закрыть порт</button><button class="button" data-action="close-dialog">Готово</button></div>`;
}
function showCloseConfirmation(){
 confirmingPort=true;const element=$('#close-confirmation');if(!element)return;
 element.innerHTML='<div class="confirmation"><span class="confirmation-icon">!</span><h3>Отключить подключённые устройства?</h3><p>Связь через этот клиентский порт прервётся. Его можно будет открыть снова.</p><div><button class="button danger" data-action="confirm-close">Подтвердить отключение этого порта</button><button class="button" data-action="cancel-close">Отмена</button></div></div>';
 element.scrollIntoView({block:'nearest',behavior:'smooth'});
}
async function portAction(open,confirmActive=false){
 const ref={...dialogPort},key=ref.address+':'+ref.index;if(pendingPorts.has(key))return;
 pendingPorts.add(key);confirmingPort=false;renderPortDialog();
 try{
  await api('ports/action','POST',{address:ref.address,ifIndex:ref.index,open,confirmActive});
  await refresh(page()!=='settings');if(dialogPort)renderPortDialog();
  const now=state.devices.find(d=>d.address===ref.address)?.ports.find(p=>p.ifIndex===ref.index);
  toast(open?'Порт открыт. Защита от автоматики включена на '+settings.manualOpenGraceMinutes+' мин.':now?.quarantined?`Порт закрыт: переведён в карантинный VLAN ${settings.quarantineVlan}. Подключение к нему будет замечено.`:'Порт отключён, результат подтверждён свичом.');
 }catch(error){if(error.code==='confirmation_required')showCloseConfirmation();else toast(error.message,true);}
 finally{pendingPorts.delete(key);if(dialogPort&&!confirmingPort)renderPortDialog();}
}
document.addEventListener('click',async e=>{
 const rename=e.target.closest('[data-rename]');if(rename){e.stopPropagation();openRename(rename.dataset.rename);return;}
 const removeDevices=e.target.closest('[data-remove-devices]');if(removeDevices){const list=removeDevices.dataset.removeDevices.split(',').filter(Boolean);if(confirm(list.length>1?`Убрать из списка ${list.length} устройств? Их можно добавить снова в настройках или переобнаружением.`:`Убрать ${list[0]} из списка устройств? Его можно добавить снова в настройках или переобнаружением.`))run(()=>api('devices/remove','POST',{addresses:list}),list.length>1?'Устройства убраны из списка':'Устройство убрано из списка');return;}
 const terminal=e.target.closest('[data-terminal]');if(terminal){connectTerminal(terminal.dataset.terminal);return;}
 const consoleEditButton=e.target.closest('[data-console-edit]');if(consoleEditButton){openConsoleEdit(consoleEditButton.dataset.consoleEdit);return;}
 const winbox=e.target.closest('[data-winbox]');if(winbox){if(winbox.disabled)return;run(()=>api('consoles/winbox','POST',{address:winbox.dataset.winbox}),'WinBox запущен');return;}
 const route=e.target.closest('[data-route]');if(route){selectedRoute=route.dataset.route===selectedRoute?'':route.dataset.route;render();return;}
 const node=e.target.closest('[data-node]');if(node){showNodeDetails(node.dataset.nodeId);return;}
 const inspect=e.target.closest('[data-inspect-device]');if(inspect){selected=inspect.dataset.inspectDevice;$('#node-dialog').close();location.hash='devices';render();$('#device-panel')?.scrollIntoView({behavior:'smooth',block:'start'});return;}
 const device=e.target.closest('[data-device]');if(device){selected=device.dataset.device;filter='all';query='';render();return;}
 const port=e.target.closest('[data-port],[data-open-port]');if(port){openPort(port.dataset.address,Number(port.dataset.port||port.dataset.openPort));return;}
 const f=e.target.closest('[data-filter]');if(f){filter=f.dataset.filter;render();return;}
 const demoDevice=e.target.closest('[data-demo-device]');if(demoDevice){run(()=>api('demo/simulate','POST',{address:demoDevice.dataset.demoDevice,ifIndex:null,value:demoDevice.dataset.value==='true'}),'Сценарий применён');return;}
 const retry=e.target.closest('[data-retry-inventory]');if(retry){if(retry.disabled)return;const mac=retry.dataset.retryInventory;pendingInventories.add(mac);renderClientDialog();try{await api('clients/inventory','POST',{mac});await refresh(false);}catch(error){toast(error.message,true);}finally{pendingInventories.delete(mac);if($('#client-dialog').open)renderClientDialog();}return;}
 const client=e.target.closest('[data-client]');if(client){openClient(client.dataset.client);return;}
 const clientPort=e.target.closest('[data-client-port]');if(clientPort){$('#client-dialog').close();openPort(clientPort.dataset.clientPort,Number(clientPort.dataset.index));return;}
 const automation=e.target.closest('[data-automation]');if(automation){const v=automation.dataset.automation;run(()=>api('settings','PUT',{...settings,automationEnabled:v!=='off',automationDryRun:v!=='on'}),{off:'Автоматика выключена',dry:'Пробный режим: решения пишутся в журнал, порты не закрываются',on:'Боевой режим: подходящие порты будут закрываться'}[v]);return;}
 const save=e.target.closest('[data-save-config]');if(save){if(save.disabled)return;save.disabled=true;save.textContent='Сохранение…';run(()=>api('devices/save-config','POST',{address:save.dataset.saveConfig}),'Конфигурация записана в память свича');return;}
 const ack=e.target.closest('[data-ack-alert]');if(ack){run(()=>api('alerts/ack','POST',{id:Number(ack.dataset.ackAlert)}));return;}
 const action=e.target.closest('[data-action]');if(!action||action.disabled)return;
 switch(action.dataset.action){
 case 'rediscover':rediscover();break;
 case 'dismiss-rediscovery':run(()=>api('discovery/dismiss','POST'));break;
 case 'probe-consoles':probeConsoles();break;
 case 'terminal-reset':resetTerminal();break;
 case 'close-rename':$('#rename-dialog').close();break;
 case 'close-console':$('#console-dialog').close();break;
 case 'console-auto':saveConsoleOverride({telnetHost:null,telnetPort:null,webUrl:null},'Адреса подключения: автоопределение');break;
 case 'close-node':$('#node-dialog').close();break;
 case 'close-client':$('#client-dialog').close();break;
 case 'topology-details':topologyDetailed=!topologyDetailed;localStorage.setItem('switchguard-topology-details',topologyDetailed);render();break;
 case 'scan':action.disabled=true;action.innerHTML='<span class="scan-spin">⟳</span> Опрос…';run(()=>api('scan','POST'),'Фоновое обновление запущено. Управление портами доступно.');break;
 case 'close-dialog':$('#port-dialog').close();dialogPort=null;confirmingPort=false;break;
 case 'port-open':portAction(true);break;
 case 'port-close':{
  const p=state.devices.find(d=>d.address===dialogPort.address).ports.find(p=>p.ifIndex===dialogPort.index);
  if(p.oper==='up')showCloseConfirmation();else portAction(false);break;
 }
 case 'confirm-close':portAction(false,true);break;
 case 'cancel-close':confirmingPort=false;renderPortDialog();break;
 case 'exclude':{const d=state.devices.find(d=>d.address===dialogPort.address),p=d.ports.find(p=>p.ifIndex===dialogPort.index);run(()=>api('ports/protection','POST',{address:d.address,ifIndex:p.ifIndex,excluded:p.protectionReason!=='Исключён вручную'}),'Настройка исключения обновлена');break;}
 case 'demo-link':run(()=>api('demo/simulate','POST',{address:dialogPort.address,ifIndex:dialogPort.index,value:action.dataset.value==='true'}),'Сценарий подключения применён');break;
 case 'zoom-in':zoom=Math.min(2,zoom+.2);applyZoom();break;
 case 'zoom-out':zoom=Math.max(.6,zoom-.2);applyZoom();break;
 case 'zoom-reset':zoom=1;applyZoom();break;
 case 'ack-alerts':run(()=>api('alerts/ack','POST',{id:null}),'Оповещения приняты');break;
 case 'print':window.print();break;
 case 'test-access':action.disabled=true;$('#access-results').innerHTML='<p class="micro">Проверка…</p>';api('credentials/test','POST').then(list=>{$('#access-results').innerHTML=`<table><thead><tr><th>Устройство</th><th>Чтение</th><th>Community записи (только GET)</th></tr></thead><tbody>${list.map(r=>`<tr><td class="mono">${esc(r.address)} <span class="micro">${esc(r.profile)}</span></td><td class="${r.readOk?'ok-text':'bad-text'}">${r.readOk?'✓':'✗'} ${esc(r.read)}</td><td class="${r.writeOk?'ok-text':'bad-text'}">${r.writeOk?'✓':'✗'} ${esc(r.write)}</td></tr>`).join('')}</tbody></table>`;}).catch(error=>{$('#access-results').innerHTML=`<p class="notice error">${esc(error.message)}</p>`;}).finally(()=>action.disabled=false);break;
 case 'export-png':exportTopologyPng().catch(error=>toast('Не удалось сохранить PNG: '+error.message,true));break;
 case 'export-csv':exportPortsCsv();break;
 }
});
function applyZoom(){document.querySelectorAll('.graph-content').forEach(g=>{const box=g.ownerSVGElement.viewBox.baseVal;g.setAttribute('transform',`translate(${box.width/2*(1-zoom)},${box.height/2*(1-zoom)}) scale(${zoom})`);});}
document.addEventListener('keydown',e=>{if((e.key==='Enter'||e.key===' ')&&e.target.matches('[data-port],[data-device],[data-node],[data-client]')&&!e.target.matches('button')){e.preventDefault();e.target.dispatchEvent(new MouseEvent('click',{bubbles:true}));}});
$('#port-dialog').addEventListener('close',()=>{dialogPort=null;confirmingPort=false;});
window.addEventListener('hashchange',()=>{render();window.scrollTo(0,0);});
// ---- Report (print / PDF via the browser), topology PNG and port CSV ----
let reportPeriod=7,reportScans=false,reportAudit=null;
async function loadReportAudit(){
 const since=new Date(Date.now()-reportPeriod*86400000).toISOString();
 try{reportAudit=await api(`audit?limit=5000&since=${encodeURIComponent(since)}`);}catch(error){reportAudit=[];toast(error.message,true);}
 if(page()==='report')render();
}
function reportPage(){
 const a=state.topology.analysis||{},ports=state.devices.flatMap(d=>d.ports.map(p=>({d,p})));
 const closed=ports.filter(x=>x.p.admin==='down'),candidates=ports.filter(x=>x.p.candidate);
 // "pending" rows only precede the final result of the same command.
 const events=(reportAudit||[]).filter(e=>(reportScans||e.action!=='scan')&&e.result!=='pending');
 const count=action=>events.filter(e=>e.action===action&&e.result!=='failed'&&e.result!=='pending').length;
 const mode={off:'выключена',dry:'пробный режим',on:'боевой режим'}[automationMode()];
 const circuits=(a.circuits||[]).map((c,i)=>`<tr><td>Контур ${i+1}</td><td>${c.edgeIds.map(id=>{const e=state.topology.edges.find(e=>e.id===id);const t=x=>{const n=state.topology.nodes.find(n=>n.id===x);return n?topologyTitle(n):x;};return e?esc(`${t(e.source)} [${e.sourcePort}] ↔ ${t(e.target)} [${e.targetPort}]`):'';}).join('<br>')}</td><td>${esc(c.explanation||'—')}</td></tr>`).join('');
 return `<div class="page-heading report-heading"><div><span class="eyebrow">ОТЧЁТ</span><h1>Отчёт о состоянии сети</h1><p class="subtitle">Сформирован ${new Date().toLocaleString('ru-RU')} · ${state.mode==='demo'?'демонстрационный стенд':esc(settings.discoveryCidr)} · последний опрос ${date(state.lastScan)}</p></div><div class="heading-actions no-print"><label class="field inline">Период журнала<select id="report-period">${[[1,'Сутки'],[7,'Неделя'],[30,'Месяц'],[365,'Год']].map(([v,l])=>`<option value="${v}" ${reportPeriod===v?'selected':''}>${l}</option>`).join('')}</select></label><button class="button" data-action="export-png">⤓ PNG схемы</button><button class="button" data-action="export-csv">⤓ CSV портов</button><button class="button primary" data-action="print">⎙ Печать / PDF</button></div></div>
 <section class="metrics report-metrics"><div class="metric"><div><div class="metric-label">Устройства в сети</div><div class="metric-value">${state.devices.filter(d=>d.status==='online').length} / ${state.devices.length}</div></div></div><div class="metric"><div><div class="metric-label">Портов закрыто</div><div class="metric-value">${closed.length}</div><div class="metric-caption">из ${ports.length}</div></div></div><div class="metric"><div><div class="metric-label">Закрыто автоматикой за период</div><div class="metric-value">${count('auto-close')}</div><div class="metric-caption">пробных решений: ${count('auto-close-dryrun')}</div></div></div><div class="metric"><div><div class="metric-label">Новых устройств за период</div><div class="metric-value">${count('new-device')}</div><div class="metric-caption">автоматика: ${mode}</div></div></div></section>
 <div class="report-topology">${topology(true)}</div>
 <section class="card report-section"><div class="card-head"><h2>Оборудование</h2></div><div class="table-wrap"><table><thead><tr><th>Устройство</th><th>Модель</th><th>IP</th><th>Состояние</th><th>Порты: активны / закрыты / всего</th><th>Конфигурация</th></tr></thead><tbody>${state.devices.map(d=>`<tr><td><strong>${esc(d.name)}</strong></td><td>${esc(d.model||'—')}</td><td class="mono">${esc(d.address)}</td><td>${statusText(d)}</td><td>${d.ports.filter(p=>p.admin==='up'&&p.oper==='up').length} / ${d.ports.filter(p=>p.admin==='down').length} / ${d.ports.length}</td><td>${d.unsavedChanges?'Есть несохранённые изменения':d.lastConfigSave?'Сохранена '+date(d.lastConfigSave):'—'}</td></tr>`).join('')}</tbody></table></div></section>
 <section class="card report-section"><div class="card-head"><h2>Замкнутые контуры и STP</h2><span class="micro">${a.physicalLinks||0} подтверждённых связей · ${a.independentCircuitCount||0} контуров</span></div>${circuits?`<div class="table-wrap"><table><thead><tr><th>Контур</th><th>Кабели</th><th>Вывод</th></tr></thead><tbody>${circuits}</tbody></table></div>`:'<p class="report-empty">Замкнутых контуров не обнаружено.</p>'}</section>
 <section class="card report-section"><div class="card-head"><h2>Закрытые порты и кандидаты</h2></div><div class="table-wrap"><table><thead><tr><th>Устройство</th><th>Порт</th><th>Состояние</th><th>Решение автоматики</th></tr></thead><tbody>${[...closed,...candidates.filter(x=>x.p.admin!=='down')].map(({d,p})=>`<tr><td>${esc(d.name)}</td><td class="mono">${esc(p.name)}</td><td>${portText(p)}</td><td>${esc(p.decision)}</td></tr>`).join('')||'<tr><td colspan="4" class="empty">Закрытых портов и кандидатов нет.</td></tr>'}</tbody></table></div></section>
 <section class="card report-section"><div class="card-head"><h2>Новые устройства</h2></div><div class="table-wrap"><table><thead><tr><th>Время</th><th>Где</th><th>MAC</th><th>Производитель</th><th>IP</th><th>Статус</th></tr></thead><tbody>${(state.alerts||[]).slice().reverse().map(x=>`<tr><td class="mono">${date(x.at)}</td><td>${esc(x.deviceName)} · ${esc(x.port)}</td><td class="mono">${esc(x.mac)}</td><td>${esc(x.vendor||'—')}</td><td class="mono">${esc(x.ip||'—')}</td><td>${x.acknowledged?'Принято':'Новое'}</td></tr>`).join('')||'<tr><td colspan="6" class="empty">Новых устройств не появлялось.</td></tr>'}</tbody></table></div></section>
 <section class="card report-section"><div class="card-head"><h2>Журнал за период</h2><label class="check-inline no-print"><input type="checkbox" id="report-scans" ${reportScans?'checked':''}> показывать опросы</label></div><div class="table-wrap"><table><thead><tr><th>Время</th><th>Действие</th><th>Устройство / порт</th><th>Причина</th><th>Результат</th></tr></thead><tbody>${reportAudit===null?'<tr><td colspan="5" class="empty">Загрузка журнала…</td></tr>':events.slice(0,500).map(e=>`<tr><td class="mono">${date(e.at)}</td><td>${esc(actions[e.action]||e.action)}</td><td class="mono">${esc(e.device||'—')}${e.port?' · '+esc(e.port):''}</td><td>${esc(e.reason)}</td><td>${esc(results[e.result]||e.result)}</td></tr>`).join('')||'<tr><td colspan="5" class="empty">За период событий нет.</td></tr>'}</tbody></table></div>${events.length>500?`<p class="micro">Показаны 500 последних событий из ${events.length}.</p>`:''}</section>`;
}
const fileStamp=()=>new Date().toISOString().slice(0,16).replace(/[:T]/g,'-');
function download(blob,name){const a=document.createElement('a');a.href=URL.createObjectURL(blob);a.download=name;document.body.append(a);a.click();a.remove();setTimeout(()=>URL.revokeObjectURL(a.href),2000);}
// Copy computed styles so the standalone SVG keeps the current theme, then rasterise at 2x.
async function exportTopologyPng(){
 const svg=document.querySelector('.topology-svg');if(!svg)throw new Error('схема ещё не построена');
 const clone=svg.cloneNode(true),from=[svg,...svg.querySelectorAll('*')],to=[clone,...clone.querySelectorAll('*')];
 const props=['fill','fill-opacity','stroke','stroke-width','stroke-dasharray','stroke-linecap','stroke-linejoin','opacity','font-family','font-size','font-weight','letter-spacing','text-anchor','visibility','display'];
 // Presentation attributes, not style="": the page CSP forbids inline styles.
 from.forEach((el,i)=>{const cs=getComputedStyle(el);to[i].removeAttribute('class');for(const p of props){const v=cs.getPropertyValue(p);if(v)to[i].setAttribute(p,v);}});
 clone.querySelector('.graph-content')?.removeAttribute('transform');
 const box=svg.viewBox.baseVal,scale=2;
 clone.setAttribute('xmlns','http://www.w3.org/2000/svg');clone.setAttribute('width',box.width*scale);clone.setAttribute('height',box.height*scale);
 const image=new Image();
 await new Promise((resolve,reject)=>{image.onload=resolve;image.onerror=()=>reject(new Error('браузер не смог отрисовать схему'));image.src='data:image/svg+xml;charset=utf-8,'+encodeURIComponent(new XMLSerializer().serializeToString(clone));});
 const canvas=document.createElement('canvas');canvas.width=box.width*scale;canvas.height=box.height*scale;
 const context=canvas.getContext('2d');context.fillStyle=getComputedStyle(svg.closest('.card')||document.body).backgroundColor;context.fillRect(0,0,canvas.width,canvas.height);context.drawImage(image,0,0,canvas.width,canvas.height);
 const blob=await new Promise(resolve=>canvas.toBlob(resolve,'image/png'));if(!blob)throw new Error('не удалось создать файл');
 download(blob,`switchguard-topology-${fileStamp()}.png`);toast('Схема сохранена в PNG');
}
function exportPortsCsv(){
 const cell=v=>{const t=String(v??'');return /[";\n]/.test(t)?`"${t.replace(/"/g,'""')}"`:t;};
 const rows=[['Устройство','IP устройства','Порт','ifIndex','Admin','Link','STP','PVID','MAC','Имя клиента','Производитель','IP клиента','Защита','Решение']];
 for(const d of state.devices)for(const p of d.ports){const m=p.macs[0]?.address||'',i=m?macInfo(m):{};rows.push([d.name,d.address,p.name,p.ifIndex,p.admin,p.oper,p.stpState,p.pvid??'',p.macs.map(x=>x.address).join(' '),i.name||'',i.vendor||'',i.ip||'',p.protectionReason,p.decision]);}
 // BOM + semicolons: opens correctly in Russian-locale Excel.
 download(new Blob(['﻿'+rows.map(r=>r.map(cell).join(';')).join('\r\n')],{type:'text/csv;charset=utf-8'}),`switchguard-ports-${fileStamp()}.csv`);
}
// ---- Clients: inventory table and computer card ----
let clients=[],clientQuery='',clientDialogMac=null;
const pendingInventories=new Set();
const bytes=n=>{if(n==null)return'—';const u=['Б','КБ','МБ','ГБ','ТБ'];let i=0,v=Number(n);while(v>=1024&&i<u.length-1){v/=1024;i++;}return v.toLocaleString('ru-RU',{maximumFractionDigits:v>=100||i===0?0:1})+' '+u[i];};
const rate=n=>{if(n==null)return'—';const u=['бит/с','Кбит/с','Мбит/с','Гбит/с'];let i=0,v=Number(n);while(v>=1000&&i<u.length-1){v/=1000;i++;}return v.toLocaleString('ru-RU',{maximumFractionDigits:v>=100||i===0?0:1})+' '+u[i];};
const duration=s=>{if(s==null)return'—';const d=Math.floor(s/86400),h=Math.floor(s%86400/3600),m=Math.floor(s%3600/60);return d?`${d} д ${h} ч`:h?`${h} ч ${m} мин`:`${m} мин`;};
function cpuSummary(list){if(!list?.length)return'';const groups={};for(const c of list){const n=c.replace(/^GenuineIntel:\s*|^AuthenticAMD:\s*/,'').replace(/\s+/g,' ').trim();groups[n]=(groups[n]||0)+1;}return Object.entries(groups).map(([n,k])=>k>1?`${k} × ${n}`:n).join(', ');}
function clientLocation(c){const l=c.location;return l?`${l.deviceName} · порт ${l.port}${l.vlan?' · VLAN '+l.vlan:''}`:'—';}
function clientMatches(c){if(!clientQuery)return true;const q=clientQuery.toLowerCase();return [c.name,c.ip,c.mac,c.vendor,c.os,c.workgroup,clientLocation(c),...(c.inventory?.software||[])].join(' ').toLowerCase().includes(q);}
function clientsPage(){
 const list=clients.filter(clientMatches),withSpecs=clients.filter(c=>c.inventory).length;
 return `${heading('Клиенты','Компьютеры и другие устройства на клиентских портах')}<section class="metrics"><div class="metric"><div><div class="metric-label">Устройств известно</div><div class="metric-value">${clients.length}</div><div class="metric-caption">сейчас в сети: ${clients.filter(c=>c.online).length}</div></div></div><div class="metric"><div><div class="metric-label">С именем</div><div class="metric-value">${clients.filter(c=>c.name).length}</div><div class="metric-caption">LLDP, NetBIOS, mDNS, SNMP</div></div></div><div class="metric"><div><div class="metric-label">С характеристиками</div><div class="metric-value">${withSpecs}</div><div class="metric-caption">локально или по SNMP</div></div></div><div class="metric"><div><div class="metric-label">ОС определена</div><div class="metric-value">${clients.filter(c=>c.os).length}</div><div class="metric-caption">по SNMP, NetBIOS, mDNS, LLDP</div></div></div></section>
 <section class="card"><div class="filterbar"><span class="micro">Нажмите на строку, чтобы открыть карточку</span><label class="search"><input id="client-search" placeholder="Имя, IP, MAC, ОС, программа…" aria-label="Поиск клиентов" value="${esc(clientQuery)}"></label></div><div class="table-wrap"><table><thead><tr><th>Устройство</th><th>IP / MAC</th><th>ОС</th><th>Подключение</th><th>Трафик порта</th><th>Характеристики</th><th>Последний раз</th></tr></thead><tbody id="client-rows">${clientRows(list)}</tbody></table></div></section>`;
}
function clientRows(list){
 return list.map(c=>{const inv=c.inventory,disk=inv?.disks?.reduce((a,d)=>a+d.sizeBytes,0);
  return `<tr class="port-row" data-client="${esc(c.mac)}" tabindex="0"><td><span class="cell-status"><span class="dot ${c.online?'green':'slate'}"></span><strong>${esc(c.name||c.vendor||'Без имени')}</strong></span><span class="table-sub">${c.thisComputer?'этот компьютер':esc(c.name?c.vendor:'')}</span></td><td class="mono">${esc(c.ip||'—')}<span class="table-sub">${esc(c.mac)}</span></td><td>${esc(c.os||'—')}${c.workgroup?`<span class="table-sub">${esc(c.workgroup)}</span>`:''}</td><td>${esc(clientLocation(c))}</td><td>${c.port?`↓ ${rate(c.port.inBps)}<span class="table-sub">↑ ${rate(c.port.outBps)}</span>`:'—'}</td><td>${inv?`${esc(cpuSummary(inv.processors)||'—')}<span class="table-sub">${esc(inv.source==='local'?'Локально':inventoryStatus(c))}</span><span class="table-sub">ОЗУ ${bytes(inv.memoryBytes)} · диски ${bytes(disk)}</span>`:`<span class="micro" title="${esc(c.diagnostic?.message||'')}">${esc(inventoryStatus(c))}</span>`}</td><td class="mono">${c.history?date(c.history.lastSeen):'—'}</td></tr>`;}).join('')||'<tr><td class="empty" colspan="7">Клиенты появятся после опроса MAC-таблиц.</td></tr>';
}
function inventoryStatus(c){return {local:'Локально',ready:'Получены по SNMP',disabled:'Опрос выключен',no_ip:'Нет IP',no_current_ip:'Нет текущего IP',polling:'Идёт опрос',pending:'Ожидание опроса',stale:'Устарели',unavailable:'Нет ответа / ошибка',no_data:'Нет системных данных',interrupted:'Опрос прерван'}[c.diagnostic?.code]||'Нет данных';}
function inventoryMarkup(c,row,disks){
 const inv=c.inventory,d=c.diagnostic;
 const status=`<div class="notice ${d?.stale?'error':''}" role="status">${esc(d?.message||'Ожидание опроса')}${d?.stale?'<br>Показаны ранее полученные характеристики — они могут быть неактуальны.':''}</div><dl class="detail-grid">${row('Последняя попытка',date(d?.lastAttempt))}${d?.nextAttempt?row('Следующий автоматический опрос',date(d.nextAttempt)):''}</dl>`;
 if(!inv)return status+`<p>Для удалённого компьютера нужен SNMP-агент с отдельной community для компьютеров (по умолчанию public). Community свичей не используется.</p><p class="micro">На корпоративном ПК установку службы согласуйте с IT. Для компьютера, где запущен SwitchGuard, установка SNMP не нужна.</p>`;
 return status+`<dl class="detail-grid">${row('Источник',inv.source==='local'?'Этот компьютер · локально, без SNMP':'SNMP · HOST-RESOURCES-MIB')}${row('Процессор',esc(cpuSummary(inv.processors)||'—'))}${inv.logicalProcessors!=null?row('Доступно логических процессоров',inv.logicalProcessors):''}${row('Загрузка ЦП',inv.cpuLoad!=null?inv.cpuLoad+' %':'Не получена')}${row('Память, доступная ОС',bytes(inv.memoryBytes))}${inv.availableMemoryBytes!=null?row('Доступно памяти сейчас',bytes(inv.availableMemoryBytes)):''}${row('Работает без перезагрузки',duration(inv.uptimeSeconds))}${inv.source!=='local'?row('Пользователей / процессов',`${inv.users??'—'} / ${inv.processes??'—'}`):''}${row('Данные получены',date(inv.at))}</dl><p class="micro sys-descr">${esc(inv.description)}</p>${(inv.notes||[]).map(n=>`<p class="micro">${esc(n)}</p>`).join('')}<h3>Диски</h3>${disks}${inv.source==='local'?'<p class="micro">Только локальные фиксированные диски. Список программ, пользователи и процессы локальным сбором не запрашиваются.</p>':`<details><summary>Установленные программы · ${inv.softwareCount}</summary><ul class="software">${inv.software.map(s=>`<li>${esc(s)}</li>`).join('')}</ul>${inv.softwareCount>inv.software.length?`<p class="micro">Показаны первые ${inv.software.length}.</p>`:''}</details>`}`;
}
function openClient(mac){if($('#node-dialog').open)$('#node-dialog').close();clientDialogMac=mac;renderClientDialog();if(!$('#client-dialog').open)$('#client-dialog').showModal();}
function renderClientDialog(){
 const c=clients.find(c=>c.mac===clientDialogMac);if(!c){$('#client-dialog').close();return;}
 const inv=c.inventory,p=c.port,h=c.history;
 const row=(k,v)=>`<div><dt>${k}</dt><dd>${v}</dd></div>`;
 const disks=inv?.disks?.length?inv.disks.map(d=>{const pct=d.sizeBytes?Math.round(d.usedBytes/d.sizeBytes*100):0;return `<div class="disk"><div class="disk-head"><span>${esc(d.name.replace(/\s+Serial Number.*$/,'').replace(/\s+Label:\s*/,' · '))}</span><span>${bytes(d.usedBytes)} из ${bytes(d.sizeBytes)}</span></div><div class="meter"><i class="${pct>90?'high':pct>75?'mid':''}" data-pct="${pct}"></i></div></div>`;}).join(''):'<p class="micro">Нет данных о дисках.</p>';
 $('#client-content').innerHTML=`<div class="dialog-head"><div><h2 id="client-title">${esc(c.name||c.vendor||c.mac)}</h2><p>${c.online?'В сети':'Не в сети'} · ${esc(c.ip||'IP неизвестен')} · ${esc(c.mac)}</p></div><button class="icon-button" data-action="close-client" aria-label="Закрыть">×</button></div><div class="dialog-body">
 <div class="dialog-section"><h3>Сеть</h3><dl class="detail-grid">${row('Имя',c.name?`${esc(c.name)} <span class="micro">· ${esc(c.nameSource)}</span>`:'Не определено')}${row('ОС',c.os?`${esc(c.os)} <span class="micro">· ${esc(c.osSource)}</span>`:'Не определена')}${row('Производитель сетевой карты',esc(c.vendor||'—'))}${row('Рабочая группа / домен',esc(c.workgroup||'—'))}${c.model?row('Модель',esc(c.model)):''}${row('IP-адреса',esc(h?.ips?.join(', ')||c.ip||'—'))}</dl></div>
 <div class="dialog-section"><h3>Подключение</h3><dl class="detail-grid">${row('Где',esc(clientLocation(c)))}${row('Скорость линка',p?.speedMbps?p.speedMbps+' Мбит/с':'—')}${row('Сейчас',p?`↓ ${rate(p.inBps)} · ↑ ${rate(p.outBps)}`:'—')}${row('Всего через порт',p?`↓ ${bytes(p.inOctets)} · ↑ ${bytes(p.outOctets)}`:'—')}${row('Ошибки порта',p?`${p.inErrors} вх. · ${p.outErrors} исх.`:'—')}${row('Впервые замечен',h?date(h.firstSeen):'—')}</dl></div>
 <div class="dialog-section"><h3>Характеристики</h3>${inventoryMarkup(c,row,disks)}</div>
 ${h?.locations?.length?`<div class="dialog-section"><h3>История подключений</h3><div class="table-wrap"><table><thead><tr><th>Свич / порт</th><th>VLAN</th><th>Впервые</th><th>Последний раз</th></tr></thead><tbody>${h.locations.slice().reverse().map(l=>`<tr><td>${esc(l.deviceName)} · ${esc(l.port)}</td><td>${l.vlan??'—'}</td><td class="mono">${date(l.firstSeen)}</td><td class="mono">${date(l.lastSeen)}</td></tr>`).join('')}</tbody></table></div></div>`:''}
 </div><div class="dialog-actions"><button class="button primary" data-retry-inventory="${esc(c.mac)}" ${pendingInventories.has(c.mac)||['polling','disabled','no_ip','no_current_ip'].includes(c.diagnostic?.code)?'disabled':''}>${pendingInventories.has(c.mac)||c.diagnostic?.code==='polling'?'Опрос…':c.thisComputer?'Обновить характеристики':'Повторить опрос'}</button>${c.location?`<button class="button" data-client-port="${esc(c.location.device)}" data-index="${c.location.ifIndex}">Открыть порт</button>`:''}<button class="button" data-action="close-client">Готово</button></div>`;
 // Widths via CSSOM, not style="" attributes.
 document.querySelectorAll('#client-content .meter i').forEach(i=>i.style.width=i.dataset.pct+'%');
}
async function initialize(){try{token=(await api('session')).token;await refresh();setInterval(async()=>{try{const interactive=page()==='settings'||$('#port-dialog').open||$('#console-dialog').open||$('#rename-dialog').open||$('#node-dialog').open||$('#client-dialog').open||['port-search','client-search'].includes(document.activeElement?.id);await refresh(!interactive);}catch(error){toast('Нет связи с локальным сервером. '+error.message,true);}},2000);}catch(error){$('#main').innerHTML='<div class="notice error">'+esc(error.message)+'</div>';}}
initialize();

const savedTheme=localStorage.getItem('switchguard-theme')||'dark';document.documentElement.dataset.theme=savedTheme;
$('#theme-toggle').addEventListener('click',()=>{const theme=document.documentElement.dataset.theme==='dark'?'light':'dark';document.documentElement.dataset.theme=theme;localStorage.setItem('switchguard-theme',theme);});
document.addEventListener('keydown',e=>{if(e.key==='/'&&!['INPUT','TEXTAREA','SELECT'].includes(document.activeElement.tagName)){$('#port-search')?.focus();e.preventDefault();}});

// ---- Terminals: Telnet console, web console links, WinBox ----
function terminalsPage(){
 const live=s=>s==='connecting'||s==='connected';
 const rows=consoles===null?'<tr><td colspan="4" class="empty">Загрузка списка устройств…</td></tr>':consoles.map(c=>{
  const active=termInfo.address===c.address&&live(termInfo.state);
  const telnet=c.telnetState==='open'?chip('Telnet доступен','success'):c.telnetState==='closed'?chip('Telnet закрыт','warning'):chip(c.probe.error?'Не проверен: ошибка':'Не проверен');
  const manualTelnet=c.override&&(c.override.telnetHost||c.override.telnetPort);
  const web=c.webUrl?`<a class="button small" href="${esc(c.webUrl)}" target="_blank" rel="noopener noreferrer">↗ Открыть</a><span class="table-sub mono">${esc(c.webUrl)}${c.override?.webUrl?' · вручную':' · авто'}</span>`:`<span class="table-sub">${c.probe.checkedAt?'Порты 80 и 443 закрыты':'Не проверено'}</span>`;
  const winboxReady=settings.winBoxPath&&state.mode!=='demo';
  const winbox=c.winBox?`<button class="button small" data-winbox="${esc(c.address)}" ${winboxReady?'':'disabled'} title="${state.mode==='demo'?'В демо-режиме недоступно':settings.winBoxPath?'Запустить WinBox для '+esc(c.telnetHost):'Укажите путь к WinBox в настройках'}">WinBox</button>`:'';
  return `<tr class="${active?'console-active':''}"><td><strong>${esc(c.name)}</strong><span class="table-sub">${esc(c.model||c.profile)} · <span class="mono">${esc(c.address)}</span></span></td><td>${telnet}<span class="table-sub mono">${esc(c.telnetHost)}:${c.telnetPort}${manualTelnet?' · вручную':' · авто'}</span>${c.probe.error?`<span class="table-sub bad-text">${esc(c.probe.error)}</span>`:''}</td><td>${web}</td><td><div class="console-actions"><button class="button small primary" data-terminal="${esc(c.address)}">${active?'Переподключить':'›_ Telnet'}</button>${winbox}<button class="button small" data-console-edit="${esc(c.address)}">Настроить</button></div></td></tr>`;
 }).join('');
 const checked=(consoles||[]).map(c=>c.probe.checkedAt).filter(Boolean).sort().pop();
 return heading('Терминалы','Консоль Telnet, веб-интерфейс и WinBox для устройств стенда',false)
  +`<div class="notice"><span>⌁</span><span>Telnet передаёт логин и пароль открытым текстом — только для изолированной сети стенда. Открыта может быть одна консоль. Вывод сессии сохраняется в папку <span class="mono">terminal-logs</span> рядом с базой программы.</span></div>`
  +`<section class="card"><div class="card-head"><div><h2>Устройства</h2><p>${probingConsoles?'Проверка Telnet, HTTP и HTTPS…':checked?'Доступность проверена '+date(checked):'Доступность ещё не проверялась'}</p></div><button class="button small" data-action="probe-consoles" ${probingConsoles?'disabled':''}>⟳ Проверить доступность</button></div><div class="table-wrap"><table><thead><tr><th>Устройство</th><th>Telnet</th><th>Веб-консоль</th><th>Действия</th></tr></thead><tbody>${rows||'<tr><td colspan="4" class="empty">Устройства не заданы. Добавьте их в настройках.</td></tr>'}</tbody></table></div></section>`;
}
async function probeConsoles(quiet=false){
 if(probingConsoles)return;probingConsoles=true;consolesProbed=true;if(page()==='terminals')render();
 try{consoles=await api('consoles/probe','POST');if(!quiet)toast('Проверка доступности завершена');}
 catch(error){toast(error.message,true);try{consoles=await api('consoles');}catch{}}
 finally{probingConsoles=false;if(page()==='terminals')render();}
}
function openConsoleEdit(address){consoleEdit=address;renderConsoleDialog();if(!$('#console-dialog').open)$('#console-dialog').showModal();}
function renderConsoleDialog(){
 const c=(consoles||[]).find(c=>c.address===consoleEdit);if(!c){$('#console-dialog').close();return;}const o=c.override||{};
 $('#console-content').innerHTML=`<form id="console-form"><div class="dialog-head"><div><h2 id="console-title">Подключение к ${esc(c.name)}</h2><p>${esc(c.address)} · пустое поле — автоопределение</p></div><button class="icon-button" type="button" data-action="close-console" aria-label="Закрыть">×</button></div><div class="dialog-body"><div class="form-grid"><label class="field">IP для Telnet<input name="telnetHost" value="${esc(o.telnetHost||'')}" placeholder="${esc(c.address)}" autocomplete="off" spellcheck="false"></label><label class="field">Порт Telnet<input name="telnetPort" type="number" min="1" max="65535" value="${o.telnetPort??''}" placeholder="23"></label><label class="field full">Адрес веб-консоли<input name="webUrl" value="${esc(o.webUrl||'')}" placeholder="http://${esc(c.address)}/" autocomplete="off" spellcheck="false"><small>Автоопределение проверяет порты 80 и 443 на IP устройства. Адрес должен быть внутри диапазона стенда.</small></label></div><div class="console-dialog-actions"><button class="button primary" type="submit">Сохранить</button><button class="button" type="button" data-action="console-auto">Вернуть автоопределение</button></div></div></form>`;
 $('#console-form').addEventListener('submit',e=>{e.preventDefault();const f=new FormData(e.target),port=String(f.get('telnetPort')||'').trim();saveConsoleOverride({telnetHost:String(f.get('telnetHost')||'').trim()||null,telnetPort:port?Number(port):null,webUrl:String(f.get('webUrl')||'').trim()||null},'Адреса подключения сохранены');});
}
async function saveConsoleOverride(values,message){
 try{consoles=await api('consoles/override','PUT',{address:consoleEdit,...values});$('#console-dialog').close();toast(message);if(page()==='terminals')render();consolesProbed=true;probeConsoles(true);}
 catch(error){toast(error.message,true);}
}
function terminalBar(){
 const i=termInfo,label={idle:'Консоль не открыта',connecting:'Подключение…',connected:'Подключено',closed:'Сессия закрыта',error:'Не удалось подключиться'}[i.state]||'';
 const kind=i.state==='connected'?'success':i.state==='error'?'warning':'';
 return `<div class="terminal-title"><strong>${esc(i.name||'Консоль')}</strong>${i.endpoint?` <span class="mono">${esc(i.endpoint)}</span>`:''} ${chip(label,kind)}<span class="table-sub">${i.since?'С '+date(i.since):''}${i.logFile?' · журнал '+esc(i.logFile):''}${i.reason&&i.state!=='connected'?' · '+esc(i.reason):''}</span></div><div class="console-actions">${i.address&&!['connecting','connected'].includes(i.state)?`<button class="button small" data-terminal="${esc(i.address)}">Подключиться снова</button>`:''}<button class="button small" data-action="terminal-reset" ${i.state==='idle'?'disabled':''}>Сбросить</button></div>`;
}
function updateTerminalDock(){
 const show=page()==='terminals',dock=$('#terminal-dock');dock.hidden=!show;$('#terminal-bar').innerHTML=terminalBar();
 const indicator=$('#terminal-indicator');indicator.hidden=termInfo.state!=='connected';indicator.title=termInfo.state==='connected'?'Открыта консоль '+(termInfo.name||''):'';
 if(show)requestAnimationFrame(fitTerminal);
}
function loadScript(src){return new Promise((resolve,reject)=>{const s=document.createElement('script');s.src=src;s.onload=resolve;s.onerror=()=>reject(new Error('Не удалось загрузить '+src));document.head.append(s);});}
async function ensureTerminal(){
 if(term)return;
 if(!window.Terminal)await loadScript('/vendor/xterm/xterm.js');
 if(!window.FitAddon)await loadScript('/vendor/xterm/addon-fit.js');
 const screen=$('#terminal-screen');screen.textContent='';
 term=new Terminal({cursorBlink:true,scrollback:5000,fontSize:14,fontFamily:'"Cascadia Mono",Consolas,"DejaVu Sans Mono",monospace',theme:{background:'#0b0f17',foreground:'#e6edf7',cursor:'#b6f36d',selectionBackground:'#34445f'}});
 termFit=new FitAddon.FitAddon();term.loadAddon(termFit);term.open(screen);
 term.onData(data=>termSend({type:'input',data}));
 term.onResize(({cols,rows})=>termSend({type:'resize',cols,rows}));
 new ResizeObserver(()=>fitTerminal()).observe(screen);
}
function fitTerminal(){if(term&&!$('#terminal-dock').hidden){try{termFit.fit();}catch{}}}
function termSend(message){if(termSocket?.readyState===WebSocket.OPEN)termSocket.send(JSON.stringify(message));}
async function connectTerminal(address){
 try{await ensureTerminal();}catch(error){toast(error.message,true);return;}
 const previous=termSocket;termSocket=null;previous?.close();
 const c=(consoles||[]).find(c=>c.address===address);
 termInfo={state:'connecting',address,name:c?.name||address,endpoint:c?`${c.telnetHost}:${c.telnetPort}`:''};
 if(page()!=='terminals')location.hash='terminals';else render();
 term.reset();fitTerminal();term.focus();
 const socket=new WebSocket(`ws://${location.host}/api/terminal/ws?address=${encodeURIComponent(address)}&token=${encodeURIComponent(token)}`);termSocket=socket;
 socket.onopen=()=>termSend({type:'resize',cols:term.cols,rows:term.rows});
 socket.onmessage=e=>{
  if(socket!==termSocket)return;let m;try{m=JSON.parse(e.data);}catch{return;}
  if(m.type==='data')term.write(m.data);
  else if(m.type==='status'){termInfo={...termInfo,...m};delete termInfo.type;updateTerminalDock();if(m.state==='connected'&&page()==='terminals')render();}
  else if(m.type==='error'){termInfo={...termInfo,state:'error',reason:m.message};term.write('\r\n\x1b[31m'+m.message+'\x1b[0m\r\n');updateTerminalDock();}
  else if(m.type==='closed'){termInfo={...termInfo,state:'closed',reason:m.reason};term.write('\r\n\x1b[90m— '+m.reason+' —\x1b[0m\r\n');updateTerminalDock();if(page()==='terminals')render();}
 };
 socket.onclose=()=>{if(socket!==termSocket)return;termSocket=null;if(['connecting','connected'].includes(termInfo.state)){termInfo={...termInfo,state:'closed',reason:termInfo.reason||'Соединение с сервером прервано'};updateTerminalDock();if(page()==='terminals')render();}};
}
async function resetTerminal(){
 const socket=termSocket;termSocket=null;socket?.close();
 try{await api('terminal/reset','POST');}catch{}
 termInfo={state:'idle'};if(term){term.reset();term.write('\x1b[90mКонсоль сброшена. Выберите устройство в списке выше.\x1b[0m\r\n');}
 updateTerminalDock();if(page()==='terminals')render();
}

// ---- Rediscovery: full rescan of the stand range ----
async function rediscover(){
 if(rediscovering)return;rediscovering=true;if(page()!=='settings')render();
 try{
  const r=await api('discovery/rescan','POST');await refresh(page()!=='settings');
  toast(r.added.length||r.missing.length?`Переобнаружение: новых устройств ${r.added.length}, не отвечают ${r.missing.length}`:'Переобнаружение: изменений нет, все устройства отвечают');
 }catch(error){toast(error.message,true);}
 finally{rediscovering=false;if(page()!=='settings')render();}
}

// ---- Renaming a device: writes its own system name (sysName) over SNMP ----
let renaming='';
function openRename(address){
 const d=state.devices.find(d=>d.address===address);if(!d)return;renaming=address;
 const hint=d.profile==='router'?'У MikroTik запись по SNMP обычно выключена. Если имя не примется, задайте его в терминале: <span class="mono">/system identity set name=…</span>':'Имя записывается на сам свич (sysName) и сохраняется вместе с конфигурацией. Его увидят и соседние устройства по LLDP.';
 $('#rename-content').innerHTML=`<form id="rename-form"><div class="dialog-head"><div><h2 id="rename-title">Переименовать устройство</h2><p>${esc(d.model||d.profile)} · <span class="mono">${esc(d.address)}</span></p></div><button class="icon-button" type="button" data-action="close-rename" aria-label="Закрыть">×</button></div><div class="dialog-body"><label class="field">Имя<input name="name" value="${esc(d.name&&d.name!==d.address?d.name:'')}" placeholder="SW1-1210" maxlength="32" pattern="[A-Za-z0-9._\\-]{1,32}" required autocomplete="off" spellcheck="false"><small>Латиница, цифры, дефис, точка, подчёркивание; без пробелов, до 32 символов.</small></label><p class="micro rename-hint">${hint}</p><div class="console-dialog-actions"><button class="button primary" type="submit">Сохранить</button><button class="button" type="button" data-action="close-rename">Отмена</button></div></div></form>`;
 $('#rename-form').addEventListener('submit',async e=>{
  e.preventDefault();const button=e.target.querySelector('[type=submit]');button.disabled=true;button.textContent='Запись…';
  try{await api('devices/rename','POST',{address:renaming,name:new FormData(e.target).get('name').trim()});$('#rename-dialog').close();await refresh();toast('Имя записано на устройство'+(settings.saveConfigAfterChange?'':'. Не забудьте сохранить конфигурацию свича.'));}
  catch(error){toast(error.message,true);button.disabled=false;button.textContent='Сохранить';}
 });
 if(!$('#rename-dialog').open)$('#rename-dialog').showModal();
 $('#rename-form [name=name]').focus();
}
