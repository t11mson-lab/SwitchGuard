'use strict';
// "Load and cables" page, the port dialog's load/cable sections and the Telegram settings.
// Shares helpers and state with app.js (loaded first).
const shortTime=v=>new Date(v).toLocaleTimeString('ru-RU',{hour:'2-digit',minute:'2-digit'});
const trafficWindows={15:'15 минут',60:'1 час',360:'6 часов',1440:'24 часа'};
const pairNames={ok:'исправна',open:'обрыв',short:'замыкание','open-short':'обрыв и замыкание',crosstalk:'наводки','no-cable':'нет кабеля',unknown:'не определено',count:'не определено',other:'не определено'};
const telegramEvents=[['quarantine','Подключение к закрытому порту'],['new-device','Новое устройство на клиентском порту'],['device-down','Устройство перестало отвечать'],['device-up','Устройство снова на связи'],['port-errors','Ошибки на порту (кабель, полудуплекс)'],['link-flaps','Нестабильный линк'],['high-load','Высокая нагрузка на порту'],['cable-fault','Неисправный кабель по тесту']];

// Two lines (receive, transmit) of bits per second; red marks show samples with input errors.
function lineChart(series,compact=false){
 if(!series||series.length<2)return `<div class="chart-empty">${compact?'—':'График появится через несколько замеров (каждые '+(settings.trafficSampleSeconds||10)+' с).'}</div>`;
 const w=compact?140:640,h=compact?34:170,left=compact?1:4,bottom=compact?1:18,top=compact?1:14;
 const t0=new Date(series[0].at).getTime(),t1=new Date(series[series.length-1].at).getTime();
 const max=Math.max(1000,...series.map(s=>Math.max(s.inBps,s.outBps)));
 const x=t=>left+(w-left-2)*(t1===t0?1:(new Date(t).getTime()-t0)/(t1-t0)),y=v=>h-bottom-(h-bottom-top)*v/max;
 const line=key=>series.map(s=>x(s.at).toFixed(1)+','+y(s[key]).toFixed(1)).join(' ');
 const extra=compact?'':`<line class="chart-grid" x1="0" x2="${w}" y1="${y(max)}" y2="${y(max)}"/><line class="chart-grid" x1="0" x2="${w}" y1="${y(max/2)}" y2="${y(max/2)}"/><line class="chart-axis" x1="0" x2="${w}" y1="${h-bottom}" y2="${h-bottom}"/>`+
  series.filter(s=>s.errors>0).map(s=>`<line class="chart-error" x1="${x(s.at).toFixed(1)}" x2="${x(s.at).toFixed(1)}" y1="${top}" y2="${h-bottom}"><title>${shortTime(s.at)} · ошибок: ${s.errors}</title></line>`).join('')+
  `<text class="chart-label" x="2" y="${y(max)-3}">${rate(max)}</text><text class="chart-label" x="2" y="${h-4}">${shortTime(series[0].at)}</text><text class="chart-label end" x="${w-2}" y="${h-4}">${shortTime(series[series.length-1].at)}</text>`;
 return `<svg class="chart${compact?' compact':''}" viewBox="0 0 ${w} ${h}"${compact?' preserveAspectRatio="none"':''} role="img" aria-label="График нагрузки">${extra}<polyline class="chart-in" points="${line('inBps')}"/><polyline class="chart-out" points="${line('outBps')}"/></svg>`;
}
const chartLegend=()=>'<span class="legend"><i class="in"></i>приём ↓</span><span class="legend"><i class="out"></i>передача ↑</span><span class="legend"><i class="err"></i>ошибки</span>';
function loadBar(p){if(p==null)return '—';return `<span class="load-bar ${p>=(settings.highLoadPercent||80)?'high':''}"><span style="width:${Math.max(2,p)}%"></span></span>${p} %`;}
function cableResult(t){
 return `<div class="cable-result ${t.fault?'fault':'ok'}"><strong>${esc(t.summary)}</strong><div class="pairs">${t.pairs.map(p=>`<span class="pair ${esc(p.status)}">Пара ${p.pair}: ${esc(pairNames[p.status]||p.status)}${p.lengthM!=null?' · '+p.lengthM+' м':''}</span>`).join('')}</div><span class="table-sub">${date(t.at)}${t.source?' · '+esc(t.source):''}</span></div>`;
}
function cableButton(address,ifIndex,supported=true){
 if(!supported)return '';
 const busy=cableRunning.has(address+':'+ifIndex);
 return `<button class="button small" data-cable-test="${ifIndex}" data-address="${esc(address)}" ${busy?'disabled':''}>${busy?'Идёт проверка…':'Проверить кабель'}</button>`;
}
async function loadTraffic(){try{trafficView=await api('traffic?minutes='+trafficWindow);}catch(error){trafficView=trafficView||{error:error.message};}}
async function loadPortTraffic(){
 if(!dialogPort)return;const key=dialogPort.address+':'+dialogPort.index;
 try{portTraffic={...await api(`traffic/port?address=${encodeURIComponent(dialogPort.address)}&ifIndex=${dialogPort.index}&minutes=60`),key};}catch(error){portTraffic=null;}
}
function trafficPage(){
 const v=trafficView;
 const head=heading('Нагрузка и кабели','Загрузка портов, ошибки на линиях и проверка кабелей',false);
 if(!v)return head+'<div class="loading">Загрузка данных нагрузки…</div>';
 if(v.error)return head+`<div class="notice error">${esc(v.error)}</div>`;
 const windows=Object.entries(trafficWindows).map(([m,t])=>`<button class="filter ${trafficWindow===Number(m)?'active':''}" data-traffic-window="${m}">${t}</button>`).join('');
 const devices=v.devices.map(d=>`<section class="card"><div class="card-head"><div><h2>${esc(d.name)} <span class="micro mono">${esc(d.address)}</span></h2><p>Принято всеми портами сейчас: <strong>${rate(d.inBps)}</strong> · отправлено: <strong>${rate(d.outBps)}</strong></p></div>${chip(statusText(d),d.status==='online'?'success':'error')}</div><div class="chart-wrap">${lineChart(d.series)}</div></section>`).join('');
 const health=Object.fromEntries(v.ports.map(p=>[p.address+':'+p.ifIndex,p]));
 const supported=(a,i)=>health[a+':'+i]?.cableTestSupported;
 const issues=v.issues.length?`<div class="table-wrap"><table><thead><tr><th>Устройство / порт</th><th>Что не так</th><th>Замечено</th><th></th></tr></thead><tbody>${v.issues.map(i=>`<tr><td><strong>${esc(i.deviceName)}</strong><span class="table-sub mono">порт ${esc(i.port)}</span></td><td><span class="issue ${esc(i.severity)}">${i.severity==='error'?'●':'▲'} ${esc(i.text)}</span></td><td class="mono">${date(i.since)}</td><td>${i.kind==='load'?'':cableButton(i.address,i.ifIndex,supported(i.address,i.ifIndex))}</td></tr>`).join('')}</tbody></table></div>`
  :'<div class="empty">Проблем не обнаружено: ошибки не растут, линки стабильны, перегруженных портов нет.</div>';
 const top=v.top.length?`<div class="table-wrap"><table><thead><tr><th>Порт</th><th>Линк</th><th>Приём ↓</th><th>Передача ↑</th><th>Загрузка</th><th>15 минут</th></tr></thead><tbody>${v.top.map(p=>`<tr class="port-row" data-port="${p.ifIndex}" data-address="${esc(p.address)}" tabindex="0"><td><strong>${esc(p.port)}</strong><span class="table-sub">${esc(p.deviceName)}</span></td><td>${p.speedMbps?p.speedMbps+' Мбит/с':'—'}</td><td class="mono">${rate(p.inBps)}</td><td class="mono">${rate(p.outBps)}</td><td>${loadBar(p.loadPercent)}</td><td>${lineChart(p.series,true)}</td></tr>`).join('')}</tbody></table></div>`
  :'<div class="empty">Нет активных портов с данными о трафике.</div>';
 const rows=v.ports.filter(p=>trafficAll||p.oper==='up'||p.recentErrors>0||p.linkDrops>0||p.lastTest);
 const ports=`<div class="table-wrap"><table><thead><tr><th>Порт</th><th>Линк</th><th>Ошибки всего</th><th>За 5 мин</th><th>Пропадания линка</th><th>Тест кабеля</th><th></th></tr></thead><tbody>${rows.map(p=>`<tr><td><strong>${esc(p.port)}</strong><span class="table-sub">${esc(p.deviceName)}</span></td><td>${p.oper==='up'?`${p.speedMbps} Мбит/с${p.duplex?` · ${p.duplex==='full'?'полный дуплекс':'<span class="issue warning">полудуплекс</span>'}`:''}`:'<span class="micro">нет линка</span>'}</td><td class="mono">вх. ${p.inErrors} · исх. ${p.outErrors}${p.fcsErrors!=null?`<span class="table-sub">CRC ${p.fcsErrors}</span>`:''}</td><td class="mono ${p.recentErrors>=(settings.errorThreshold||10)?'issue error':''}">${p.recentErrors}</td><td class="mono ${p.linkDrops>=3?'issue error':''}">${p.linkDrops?p.linkDrops+' за 10 мин':'—'}</td><td>${p.lastTest?`<span class="${p.lastTest.fault?'issue error':''}">${esc(p.lastTest.summary)}</span><span class="table-sub">${date(p.lastTest.at)}</span>`:'<span class="micro">не проводился</span>'}</td><td>${cableButton(p.address,p.ifIndex,p.cableTestSupported)}</td></tr>`).join('')||'<tr><td class="empty" colspan="7">Нет портов для показа.</td></tr>'}</tbody></table></div>`;
 return head+`<div class="traffic-toolbar"><div class="filters">${windows}</div><span class="micro">${chartLegend()} · замер каждые ${v.sampleSeconds||'—'} с · история хранится до перезапуска программы</span></div>`+
  `<section class="card"><div class="card-head"><div><h2>Проблемы на портах</h2><p>Растущие ошибки приёма, пропадания линка, полудуплекс и перегрузка. Порог ошибок: ${settings.errorThreshold||10} за 5 минут.</p></div>${chip(v.issues.length?v.issues.length+' замечаний':'Всё в порядке',v.issues.length?'warning':'success')}</div>${issues}</section>`+
  `<div class="traffic-grid">${devices}</div>`+
  `<section class="card"><div class="card-head"><div><h2>Самые загруженные порты</h2><p>Сейчас, в процентах от скорости линка</p></div></div>${top}</section>`+
  `<section class="card"><div class="card-head"><div><h2>Состояние портов и кабелей</h2><p>Тест кабеля — встроенная диагностика D-Link: состояние каждой пары и расстояние до обрыва или замыкания.</p></div><label class="check-inline"><input type="checkbox" data-traffic-all ${trafficAll?'checked':''}>Показать все порты</label></div>${ports}</section>`;
}
// Sections of the port dialog.
function portHealthSection(d,p){
 const t=portTraffic&&portTraffic.key===d.address+':'+p.ifIndex?portTraffic:null;
 const supported=p.ifType===6&&['dlink1210','dlink1250'].includes(d.profile);
 const facts=[p.loadPercent!=null?'загрузка '+p.loadPercent+' %':'',p.duplex?(p.duplex==='full'?'полный дуплекс':'полудуплекс'):'',p.fcsErrors!=null?'CRC-ошибок '+p.fcsErrors:''].filter(Boolean).join(' · ');
 return `<div class="dialog-section"><h3>Нагрузка за час</h3>${p.issue?`<div class="notice warning">${esc(p.issue)}</div>`:''}<div id="port-chart">${lineChart(t?.samples)}</div><p class="micro">${chartLegend()}${facts?' · '+facts:''}</p></div>`+
  `<div class="dialog-section"><h3>Проверка кабеля</h3>${supported?`<p>Свич проверяет каждую из 4 пар: обрыв, замыкание и расстояние до повреждения.${p.oper==='up'?' На время теста линк пропадёт на 2–5 секунд.':''}</p>${t?.lastTest?cableResult(t.lastTest):''}${cableButton(d.address,p.ifIndex)}`:'<p>Доступна на медных портах коммутаторов D-Link.</p>'}</div>`;
}
async function cableTest(address,ifIndex,confirmActive=false){
 const key=address+':'+ifIndex;if(cableRunning.has(key))return;
 cableRunning.add(key);rerenderCable();
 let again=false;
 try{const r=await api('ports/cable-test','POST',{address,ifIndex,confirmActive});toast(r.summary,r.fault);}
 catch(error){if(error.code==='confirmation_required')again=confirm(error.message);else toast(error.message,true);}
 finally{cableRunning.delete(key);}
 if(again)return cableTest(address,ifIndex,true);
 await Promise.all([page()==='traffic'?loadTraffic():null,dialogPort?loadPortTraffic():null]);rerenderCable();
}
function rerenderCable(){if(page()==='traffic')render();if(dialogPort&&$('#port-dialog').open)renderPortDialog();}

// Telegram block of the settings form.
function telegramStatusText(){
 const t=telegram||{};
 return `${t.bot?'Бот '+esc(t.bot)+' · ':''}${t.lastSent?'последнее сообщение '+date(t.lastSent):'сообщений ещё не было'}${t.sent?' · отправлено событий: '+t.sent:''}${t.failed?' · не доставлено: '+t.failed:''}${t.lastError?` · <span class="error-text">${esc(t.lastError)}</span>`:''}`;
}
function telegramSettings(s){
 return `<section class="card"><div class="card-head"><div><h2>Нагрузка и уведомления</h2><p>Замер нагрузки портов, пороги проблем и отправка событий сети в Telegram</p></div>${chip(s.telegramEnabled?'Telegram включён':'Telegram выключен',s.telegramEnabled?'success':'')}</div><div class="settings-body">`+
 `<div class="form-grid"><label class="field">Замер нагрузки, секунды<input type="number" name="trafficSampleSeconds" min="0" max="300" value="${s.trafficSampleSeconds??10}" required><small>Один короткий запрос к каждому свичу. 0 — считать только при полном опросе.</small></label><label class="field">Высокая нагрузка, % от скорости линка<input type="number" name="highLoadPercent" min="10" max="100" value="${s.highLoadPercent??80}" required><small>В Telegram — если держится дольше минуты.</small></label><label class="field">Ошибок приёма за 5 минут<input type="number" name="errorThreshold" min="1" max="100000" value="${s.errorThreshold??10}" required><small>Больше — порт помечается как проблемный (кабель, разъём).</small></label></div>`+
 `<div class="form-divider"></div><h3>Telegram</h3><ol class="steps"><li>В Telegram откройте <strong>@BotFather</strong>, отправьте <span class="mono">/newbot</span> и скопируйте токен бота.</li><li>Вставьте токен ниже и напишите своему боту <span class="mono">/start</span> (или добавьте его в группу).</li><li>Нажмите «Найти чат», затем «Отправить тест», включите уведомления и сохраните настройки.</li></ol>`+
 `<div class="form-grid"><label class="field">Токен бота<input type="password" name="telegramToken" autocomplete="off" placeholder="${setup.credentials.telegramConfigured?'Задан · оставить без изменений':'123456789:AA…'}"><small>Хранится только на этом компьютере и в браузер не возвращается.</small></label><label class="field">ID чата<input name="telegramChatId" value="${esc(s.telegramChatId||'')}" placeholder="например 123456789" autocomplete="off"><small>Личный чат, группа (-100…) или @канал.</small></label></div>`+
 `<div class="button-row"><button type="button" class="button small" data-action="telegram-chats">Найти чат</button><button type="button" class="button small" data-action="telegram-test">Отправить тест</button></div><div id="telegram-chats">${telegramChatButtons()}</div>`+
 `<label class="check-field"><input type="checkbox" name="telegramEnabled" ${s.telegramEnabled?'checked':''}><span>Отправлять уведомления в Telegram<small>События, случившиеся одновременно, приходят одним сообщением. Ошибки и нагрузка одного порта — не чаще раза в 30 минут.</small></span></label>`+
 `<div class="check-grid">${telegramEvents.map(([k,t])=>`<label class="check-inline"><input type="checkbox" name="tg:${k}" ${(s.telegramEvents||[]).includes(k)?'checked':''}>${t}</label>`).join('')}</div>`+
 `<p class="micro" id="telegram-status">${telegramStatusText()}</p></div><div class="form-footer"><span class="save-state">Действует на этом компьютере</span><button class="button primary" type="submit">Сохранить настройки</button></div></section>`;
}
const telegramChatButtons=()=>telegramChats.map(c=>`<button type="button" class="button small" data-telegram-chat="${esc(c.id)}">${esc(c.title||c.username||'Чат')} · ${esc({private:'личный',group:'группа',supergroup:'группа',channel:'канал'}[c.type]||c.type)} · <span class="mono">${esc(c.id)}</span></button>`).join('');
// An unsaved token typed in the form is saved first, so "find chat" and "test" work in one go.
async function telegramTokenFirst(){
 const input=document.querySelector('[name="telegramToken"]');const value=(input?.value||'').trim();
 if(value){await api('credentials','PUT',{telegramToken:value});input.value='';input.placeholder='Задан · оставить без изменений';setup.credentials.telegramConfigured=true;}
}
async function telegramAction(kind,button){
 button.disabled=true;
 try{
  await telegramTokenFirst();
  if(kind==='chats'){
   telegramChats=await api('telegram/chats','POST');
   $('#telegram-chats').innerHTML=telegramChatButtons()||'<span class="micro">Чатов не найдено. Напишите боту /start и нажмите ещё раз.</span>';
   if(telegramChats.length===1){document.querySelector('[name="telegramChatId"]').value=telegramChats[0].id;toast('Чат найден: '+(telegramChats[0].title||telegramChats[0].id));}
  } else {
   const r=await api('telegram/test','POST',{chatId:(document.querySelector('[name="telegramChatId"]')?.value||'').trim()});toast(r.message);
  }
 } catch(error){toast(error.message,true);}
 finally{button.disabled=false;try{telegram=await api('telegram');const s=$('#telegram-status');if(s)s.innerHTML=telegramStatusText();}catch{}}
}
// Clicks of this module; registered before app.js's handler sees port rows.
document.addEventListener('click',e=>{
 const cable=e.target.closest('[data-cable-test]');if(cable){e.stopPropagation();if(!cable.disabled)cableTest(cable.dataset.address,Number(cable.dataset.cableTest));return;}
 const win=e.target.closest('[data-traffic-window]');if(win){trafficWindow=Number(win.dataset.trafficWindow);loadTraffic().then(render);return;}
 const chat=e.target.closest('[data-telegram-chat]');if(chat){const input=document.querySelector('[name="telegramChatId"]');if(input)input.value=chat.dataset.telegramChat;return;}
 const action=e.target.closest('[data-action="telegram-chats"],[data-action="telegram-test"]');if(action){e.stopPropagation();if(!action.disabled)telegramAction(action.dataset.action==='telegram-chats'?'chats':'test',action);}
},true);
document.addEventListener('change',e=>{if(e.target.matches('[data-traffic-all]')){trafficAll=e.target.checked;render();}});
