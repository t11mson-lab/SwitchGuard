// Read-only against the running app. Synthetic cables below are browser fixtures.
const assert=require('node:assert/strict');
const {chromium}=require('playwright');
const base=process.env.SWITCHGUARD_TEST_URL||'http://127.0.0.1:5088';
(async()=>{
 const browser=await chromium.launch({executablePath:process.env.CHROMIUM_PATH||'/usr/bin/chromium',headless:true,args:['--no-sandbox']});
 try{
  const page=await browser.newPage({viewport:{width:1440,height:1100},reducedMotion:'reduce'}),errors=[];
  page.on('pageerror',e=>errors.push(e.message));
  const state=await(await page.request.get(base+'/api/state')).json(),a=state.topology.analysis;
  assert.ok(a,'Server must analyze topology');assert.equal(a.ports.length,state.devices.reduce((n,d)=>n+d.ports.length,0));
  await page.goto(base+'/#topology');await page.getByRole('heading',{name:'Автообнаружение цепей',exact:true}).waitFor();
  assert.equal(await page.locator('.topology-link').count(),state.topology.edges.length);
  const route=a.circuits[0]||a.chains[0];
  if(route){
   const button=page.locator(`[data-route="${route.id}"]`);
   await button.evaluate(b=>{const d=b.closest('details');if(d)d.open=true;});await button.click();
   assert.equal(await page.locator('.route-highlight').count(),route.edgeIds.length);
   await page.getByRole('button',{name:'Снять выделение',exact:true}).click();assert.equal(await page.locator('.route-highlight').count(),0);
  }
  await page.evaluate(()=>scrollTo(0,0));await page.screenshot({path:'artifacts/automatic-circuits.png',fullPage:true});
  await page.setViewportSize({width:390,height:844});
  await page.waitForFunction(()=>document.documentElement.scrollWidth<=innerWidth);
  assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth>innerWidth),false,'Mobile page must not overflow');
  await page.screenshot({path:'artifacts/automatic-circuits-mobile.png',fullPage:true});
  // Exercise a second cable between the same two devices, without touching hardware.
  const synthetic=structuredClone(state),original=synthetic.topology.edges.find(e=>e.confirmed&&synthetic.topology.nodes.some(n=>n.id===e.source&&n.deviceAddress)&&synthetic.topology.nodes.some(n=>n.id===e.target&&n.deviceAddress));
  assert.ok(original,'Needs one confirmed infrastructure connection');
  const extra={...original,id:'browser-fixture-parallel',sourcePort:'test-port-2',targetPort:'test-port-3'};
  synthetic.topology.edges.push(extra);synthetic.topology.analysis.parallel=[{id:'parallel-fixture',source:original.source,target:original.target,edgeIds:[original.id,extra.id]}];
  await page.route('**/api/state',route=>route.fulfill({json:synthetic}));
  await page.setViewportSize({width:1440,height:1100});await page.reload();await page.locator('[data-route="parallel-fixture"]').waitFor();
  const paths=await page.locator('.topology-link').evaluateAll((elements,ids)=>elements.filter(e=>ids.includes(e.dataset.edgeId)).map(e=>e.querySelector('path').getAttribute('d')),[original.id,extra.id]);
  assert.equal(paths.length,2);assert.notEqual(paths[0],paths[1],'Parallel cables need separate lanes');
  await page.locator('[data-route="parallel-fixture"]').click();assert.equal(await page.locator('.route-highlight').count(),2);
  assert.deepEqual(errors,[]);console.log('Topology browser checks passed: all-port coverage, circuit highlight, mobile layout, separate parallel cable lanes.');
 }finally{await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;});
