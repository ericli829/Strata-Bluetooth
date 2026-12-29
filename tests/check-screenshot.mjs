// Run from the staged toolkit via node --input-type=module on stdin.
// No network, real accounts, or Windows authorization prompts.
import assert from 'node:assert/strict';
import {chromium} from 'playwright-core';
import {screenshotTarget,captureProfile,profileHeadless,waitForContent,checkDocument,watchDocument,shareScreenshot} from './browser.mjs';

const origin='https://x.com';
assert.equal(profileHeadless(true,false),true);
assert.equal(profileHeadless(true,true),true);
assert.equal(profileHeadless(false,false),true);
assert.equal(profileHeadless(false,true),false);
for(const host of ['x.com','www.x.com','twitter.com','www.twitter.com']){
  assert.deepEqual(screenshotTarget('https://'+host+'/home'),{profile:true,url:origin+'/home',origin});
}
assert.equal(screenshotTarget('https://x.com.example.org/').profile,false);
assert.equal(screenshotTarget('https://www.bilibili.com/').profile,false);
assert.equal(screenshotTarget('https://www.bilibili.com/',true).profile,true);
assert.equal(screenshotTarget('https://example.org/',false,'https://example.org').profile,true);
assert.throws(()=>screenshotTarget('https://x.com/?token=invalid'));
assert.throws(()=>screenshotTarget('file:///C:/private'));
assert.throws(()=>screenshotTarget('https://x.com@localhost/'));
delete process.env.STRATA_PROFILE_SHARING;
await assert.rejects(()=>shareScreenshot(origin),/not enabled/);
console.log('PASS X aliases, other sites, no fallback on disabled profile access');

const browser=await chromium.launch({channel:'msedge',chromiumSandbox:true,headless:true,timeout:7000});
try {
  const page=await browser.newPage({serviceWorkers:'block'});
  await page.route('**/*',route=>{
    const path=new URL(route.request().url()).pathname;
    return route.fulfill({status:path==='/blocked'?403:200,contentType:'text/html',
      body:path==='/form'?'<input type="password">':'<article>Local fixture</article>'});
  });
  const verify=watchDocument(page);
  const open=path=>page.goto(origin+path,{timeout:2500});
  let reads=0;
  const capture=async p=>{reads++;return p.screenshot({type:'jpeg',timeout:2500});};
  const run=signal=>captureProfile(page,origin,verify,capture,signal);
  for(const path of ['/blocked','/login','/i/flow/login','/form']){
    await open(path);
    await assert.rejects(()=>run(),path==='/blocked'?/HTTP 403/:/Sign-in/);
  }
  await open('/home');
  assert.equal(await waitForContent(page,origin),true);
  assert.equal(await waitForContent(page,origin,0),true);
  await page.setContent('<body>Loading</body>');
  assert.equal(await waitForContent(page,origin,0),false);
  assert.equal(await waitForContent(page,origin,120),false);
  assert.equal((await run()).data[0],255);
  await page.evaluate(()=>{setTimeout(()=>document.body.innerHTML='<article>Ready</article>',80);});
  assert.equal(await waitForContent(page,origin,1500),true);
  console.log('PASS incomplete viewport retained');
  reads=0;
  await open('/home');
  const cancelled=new AbortController();
  cancelled.abort();
  await assert.rejects(()=>run(cancelled.signal));
  assert.equal(reads,0);
  const result=await run();
  assert.equal(result.data[0],255);
  assert.equal(result.profile,true);
  assert.equal(reads,1);
  await assert.rejects(()=>captureProfile(page,origin,verify,async()=>{await open('/changed');return Buffer.alloc(1);}),/changed/);
  assert.throws(()=>checkDocument(401,'Anonymous'),/401/);
  console.log('PASS 403, sign-in page, password, cancel, navigation, automatic headless capture');
}finally{await browser.close();}
