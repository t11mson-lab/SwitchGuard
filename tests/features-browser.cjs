// v0.4 browser checks. Run against a fresh DEMO instance with a throwaway database
// (the test opens port 10 and plugs a virtual cable into port 2):
//   SWITCHGUARD_DATA=/tmp/sg-test SWITCHGUARD_PORT=5099 ./scripts/run.sh
//   SWITCHGUARD_TEST_URL=http://127.0.0.1:5099 node tests/features-browser.cjs
const assert=require('node:assert/strict');
const fs=require('node:fs');
const {chromium}=require('playwright');
const base=process.env.SWITCHGUARD_TEST_URL||'http://127.0.0.1:5088';
const shots=process.env.SWITCHGUARD_SHOTS||'';
(async()=>{
 const browser=await chromium.launch({executablePath:process.env.CHROMIUM_PATH||'/usr/bin/chromium',headless:true,args:['--no-sandbox']});
 try{
  const context=await browser.newContext({viewport:{width:1440,height:1000},reducedMotion:'reduce',acceptDownloads:true});
  const page=await context.newPage(),errors=[];
  page.on('pageerror',e=>errors.push(e.message));page.on('console',m=>{if(m.type()==='error')errors.push(m.text());});
  const state=await(await page.request.get(base+'/api/state')).json();
  assert.equal(state.mode,'demo','Feature checks change state: use a demo instance');
  const shot=async name=>{if(shots)await page.screenshot({path:`${shots}/${name}.png`,fullPage:true});};

  // Automation modes
  await page.goto(base+'/#devices');await page.locator('.segmented').waitFor();
  await page.locator('[data-automation="dry"]').click();
  await page.waitForFunction(()=>document.querySelector('[data-automation="dry"]')?.classList.contains('active'));
  assert.match(await page.locator('.auto-strip').innerText(),/пробный режим/);
  let s=await(await page.request.get(base+'/api/settings')).json();assert.equal(s.settings.automationEnabled,true);assert.equal(s.settings.automationDryRun,true);
  await page.locator('[data-automation="off"]').click();
  await page.waitForFunction(()=>document.querySelector('[data-automation="off"]')?.classList.contains('active'));

  // Open a disabled port on LAB-SW2 → unsaved → save configuration
  await page.locator('.device-tab',{hasText:'LAB-SW2'}).click();
  await page.locator('.port-tile[data-port="510"]').click();
  await page.getByRole('button',{name:'Открыть порт'}).click();
  await page.getByText('Есть несохранённые изменения').first().waitFor({timeout:15000});
  await page.locator('#port-dialog').evaluate(d=>d.close());
  await shot('01-device-unsaved');
  await page.locator('[data-save-config="172.30.99.12"]').click();
  await page.waitForFunction(()=>!document.body.innerText.includes('Есть несохранённые изменения'),null,{timeout:15000});

  // STP columns and vendor/IP in port table
  assert.match(await page.locator('#port-rows').innerText(),/STP: блокирован/);
  assert.match(await page.locator('#port-rows').innerText(),/Grandstream/);

  // New device alert: plug a virtual cable into port 2
  await page.locator('.port-tile[data-port="502"]').click();
  await page.getByRole('button',{name:'Подключить кабель'}).click();
  await page.locator('#port-dialog').evaluate(d=>d.close());
  await page.goto(base+'/#overview');
  await page.locator('.alerts-card').waitFor({timeout:15000});
  assert.match(await page.locator('.alerts-card').innerText(),/02:11:22:33:44:55/);
  await shot('02-overview-alert');
  await page.getByRole('button',{name:'Принять все'}).click();
  await page.locator('.alerts-card').waitFor({state:'detached',timeout:10000});

  // Topology: STP verdict and identified endpoint
  await page.goto(base+'/#topology');await page.locator('.circuit-verdict').first().waitFor();
  assert.match(await page.locator('.circuit-verdict').first().innerText(),/Петли нет/);
  assert.match(await page.locator('.topology-svg').innerHTML(),/ASIX|172\.30\.99\.150/);
  assert.match(await page.locator('.topology-svg').innerHTML(),/PC-OFFICE-02/,'client name from NetBIOS must be shown');
  await shot('03-topology');

  // Clients: inventory table and computer card
  await page.goto(base+'/#clients');await page.locator('[data-client="38:2C:4A:78:20:10"]').waitFor({timeout:15000});
  const rows=await page.locator('#client-rows').innerText();
  assert.match(rows,/PC-OFFICE-02/);assert.match(rows,/Windows 11/);assert.match(rows,/6 × Intel\(R\) Core\(TM\) i5-12400/);assert.match(rows,/ThinkPad/);
  await page.locator('[data-client="38:2C:4A:78:20:10"]').click();await page.locator('#client-dialog[open]').waitFor();
  const card=await page.locator('#client-content').textContent(); // includes the collapsed program list
  for(const text of ['16 ГБ','Kaspersky Endpoint Security','История подключений','LAB','eth1/0/15'])assert.ok(card.includes(text),'card lacks '+text);
  assert.ok(await page.locator('#client-content .meter i').first().evaluate(i=>parseFloat(getComputedStyle(i).width)>0),'disk meter has no width');
  await shot('08-client-card');
  await page.getByRole('button',{name:'Готово'}).click();
  await page.locator('#client-search').fill('Kaspersky');assert.equal(await page.locator('#client-rows tr').count(),1);
  await page.locator('#client-search').fill('');
  await page.locator('[data-client="20:7B:D2:60:43:93"]').click();
  assert.match(await page.locator('#client-content').innerText(),/SNMP-агент/);
  await page.locator('#client-dialog').evaluate(d=>d.close());

  // Report: print view, PNG, CSV
  await page.goto(base+'/#report');await page.getByRole('heading',{name:'Отчёт о состоянии сети'}).waitFor();
  await page.waitForFunction(()=>!document.body.innerText.includes('Загрузка журнала'));
  const report=await page.locator('main').innerText();
  for(const text of ['Оборудование','Замкнутые контуры и STP','Новые устройства','Журнал за период','Сохранение конфигурации'])assert.ok(report.includes(text),'report lacks '+text);
  await shot('04-report');
  const [png]=await Promise.all([page.waitForEvent('download'),page.getByRole('button',{name:/PNG схемы/}).click()]);
  const pngPath=await png.path();const header=fs.readFileSync(pngPath).subarray(0,8);
  assert.deepEqual([...header],[137,80,78,71,13,10,26,10]);assert.ok(fs.statSync(pngPath).size>10000,'PNG too small');
  if(shots)fs.copyFileSync(pngPath,`${shots}/05-topology-export.png`);
  const [csv]=await Promise.all([page.waitForEvent('download'),page.getByRole('button',{name:/CSV портов/}).click()]);
  const csvText=fs.readFileSync(await csv.path(),'utf8');assert.ok(csvText.startsWith('﻿Устройство;'));assert.ok(csvText.split('\n').length>30);
  await page.emulateMedia({media:'print'});
  assert.equal(await page.locator('.sidebar').isVisible(),false);
  if(shots)await page.pdf({path:`${shots}/06-report.pdf`,format:'A4',printBackground:true});
  await page.emulateMedia({media:'screen'});

  // Settings: admin credentials are write-only
  await page.goto(base+'/#settings');await page.locator('input[name="adminUser"]').fill('admin');
  await page.locator('input[name="adminPassword"]').fill('test-only-password');await page.locator('input[name="replaceAdmin"]').check();
  await page.getByRole('button',{name:'Сохранить настройки'}).click();await page.getByText('Настройки сохранены').waitFor();
  s=await(await page.request.get(base+'/api/settings')).json();
  assert.equal(s.credentials.adminConfigured,true);assert.ok(!JSON.stringify(s).includes('test-only-password'),'password leaked to API');
  const exported=await(await page.request.get(base+'/api/export')).text();assert.ok(!exported.includes('test-only-password'));

  // Mobile layout
  await page.setViewportSize({width:390,height:900});await page.goto(base+'/#report');await page.reload();await page.getByRole('heading',{name:'Отчёт о состоянии сети'}).waitFor();await page.waitForTimeout(500);
  const overflow=await page.evaluate(()=>document.documentElement.scrollWidth-innerWidth);assert.ok(overflow<=1,'horizontal overflow '+overflow);
  await shot('07-report-mobile');
  assert.deepEqual(errors,[]);
  console.log('features browser checks: OK');
 }finally{await browser.close();}
})().catch(e=>{console.error(e);process.exit(1);});
