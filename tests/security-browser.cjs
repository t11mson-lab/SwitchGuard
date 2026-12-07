const assert=require('node:assert/strict');
const {chromium}=require('playwright');
const base=process.env.SWITCHGUARD_TEST_URL||'http://127.0.0.1:5099';
(async()=>{
 const browser=await chromium.launch({executablePath:'/usr/bin/chromium',headless:true,args:['--no-sandbox']});
 try {
  const page=await browser.newPage();
  assert.equal((await(await page.request.get(base+'/api/state')).json()).mode,'demo');
  await page.goto(base+'/#settings');
  await page.locator('[name=readCommunity]').fill('read-test-only');
  await page.locator('[name=writeCommunity]').fill('write-test-only');
  await page.locator('[name=replaceCredentials]').check();
  await page.getByRole('button',{name:'Сохранить настройки',exact:true}).click();
  await page.getByText('Настройки сохранены',{exact:true}).waitFor();
  await page.reload();
  await page.locator('[name=readCommunity]').fill('read-updated-test-only');
  await page.locator('[name=replaceCredentials]').check();
  const request=page.waitForRequest(r=>r.url().endsWith('/api/credentials')&&r.method()==='PUT');
  await page.getByRole('button',{name:'Сохранить настройки',exact:true}).click();
  assert.deepEqual((await request).postDataJSON(),{readCommunity:'read-updated-test-only'});
  await page.getByText('Настройки сохранены',{exact:true}).waitFor();
  const settings=await(await page.request.get(base+'/api/settings')).json();
  assert.equal(settings.credentials.writeConfigured,true);
  assert.equal(settings.credentials.readConfigured,true);
  assert.ok(!JSON.stringify(settings).includes('test-only'));
  await page.getByRole('button',{name:'Проверить доступ к устройствам',exact:true}).click();
  await page.locator('#access-results table').waitFor();
  assert.match(await page.locator('#access-results').innerText(),/только GET/i);
  const noToken=await page.request.put(base+'/api/credentials',{data:{writeCommunity:'forbidden'}});
  assert.equal(noToken.status(),403);
  const exported=await(await page.request.get(base+'/api/export')).text();
  assert.ok(!exported.includes('test-only'));
  console.log('Security browser passed: independent credentials, no secret exposure, GET-only diagnostic label, CSRF.');
 } finally {await browser.close();}
})().catch(e=>{console.error(e);process.exit(1)});
