import { chromium } from 'playwright-core';
import { readFile } from 'node:fs/promises';
import { publicUrl, request } from './web.mjs';
import { persistentEdge } from './edge-profile.mjs';

const options={channel:'msedge',headless:true,chromiumSandbox:true,timeout:12000,
  args:['--disable-background-networking','--disable-extensions','--disable-sync',
        '--force-webrtc-ip-handling-policy=disable_non_proxied_udp','--host-resolver-rules=MAP * ~NOTFOUND']};
let current;
export function screenshotTarget(raw,profile=false,activeOrigin){
  const u=new URL(raw);
  if(!['http:','https:'].includes(u.protocol)||u.username||u.password||u.port)
    throw Error('Use a public HTTP(S) site without credentials.');
  if(['x.com','www.x.com','twitter.com','www.twitter.com'].includes(u.hostname.toLowerCase().replace(/\.$/,''))){
    u.protocol='https:';
    u.hostname='x.com';
    profile=true;
  }
  if(activeOrigin===u.origin)profile=true;
  if(profile && (u.protocol!=='https:' || u.search || u.hash))
    throw Error('Profile capture needs a plain HTTPS address without parameters. No anonymous fallback.');
  return {url:u.href,origin:u.origin,profile};
}
class PageError extends Error {}
export function checkDocument(status,mode){
  if(!status || status<200 || status>=400)
    throw new PageError(mode+' page returned '+(status?'HTTP '+status:'no response')+'. No screenshot. Stop; do not retry via other tools.');
}
export function watchDocument(page){
  let status;
  page.on('response',res=>{
    if(res.request().isNavigationRequest() && res.frame()===page.mainFrame())status=res.status();
  });
  return mode=>checkDocument(status,mode);
}
export async function closeBrowser(){
  const old=current;
  current=undefined;
  if(old){clearTimeout(old.expiry);await old.browser.close();}
}

async function newSession(){
  const browser=await chromium.launch(options);
  try {
    const ctx=await browser.newContext({acceptDownloads:false,serviceWorkers:'block',permissions:[],viewport:{width:1280,height:800}});
    let budget=24*1024*1024, count=0, entry;
    await ctx.routeWebSocket('**/*', ws=>ws.close());
    await ctx.route('**/*', async route=>{
      try {
        const r=route.request();
        if(!['GET','HEAD'].includes(r.method()) || r.resourceType()==='media' || ++count>100 || budget<=0)
          return await route.abort();
        let url=r.url();
        const origin=new URL(url).origin;
        for(let n=0;n<5;n++){
          const initial=r.isNavigationRequest() && r.frame()===page.mainFrame() && url===entry?.url;
          const {status,headers,body}=initial ? entry.response : await request(url,r.method(),r.headers());
          if(initial)entry=undefined;
          if(status>=300 && status<400 && headers.location){
            url=new URL(headers.location,url).href;
            if(new URL(url).origin!==origin) throw Error('Open the target origin directly');
            continue;
          }
          if((budget-=body.length)<0) throw Error('Page byte limit reached');
          const safe={};
          for(const key of ['content-type','content-encoding','content-security-policy','x-content-type-options','access-control-allow-origin'])
            if(headers[key]) safe[key]=headers[key];
          if(headers['content-disposition']?.includes('attachment')) throw Error('No downloads');
          return await route.fulfill({status,headers:safe,body});
        }
        throw Error('Too many redirects');
      } catch {await route.abort().catch(()=>{});}
    });
    const page=await ctx.newPage();
    const verify=watchDocument(page);
    ctx.on('page',p=>{if(p!==page)p.close().catch(()=>{});});
    page.setDefaultTimeout(7000);
    async function open(raw){
      count=0;budget=24*1024*1024;
      // Validate each main-document hop before navigation. Give Edge the final
      // origin so relative assets and the same-origin policy stay correct.
      let dest=new URL(raw);
      const ua=await page.evaluate(()=>navigator.userAgent);
      for(let i=0;i<5;i++){
        const response=await request(dest.href,'GET',{'user-agent':ua,accept:'text/html,application/xhtml+xml,*/*;q=0.8'});
        if(response.status>=300 && response.status<400 && response.headers.location){
          const next=new URL(response.headers.location,dest);
          if(dest.protocol==='https:' && next.protocol!=='https:')throw Error('Insecure redirect blocked');
          dest=next;
          continue;
        }
        checkDocument(response.status,'Anonymous');
        const match=new URL(dest);match.hash='';
        entry={url:match.href,response};
        try{
          await page.goto(dest.href,{waitUntil:'commit',timeout:7000});
          await page.waitForSelector('body',{state:'attached',timeout:6500});
          await page.waitForLoadState('domcontentloaded',{timeout:1800}).catch(()=>{});
          return;
        }finally{entry=undefined;}
      }
      throw Error('Too many redirects');
    }
    return {browser,page,open,verify};
  }catch(e){await browser.close();throw e;}
}

async function pixels(page,selector) {
  if(selector?.includes('>>')) throw Error('Use one CSS selector');
  if(selector) await page.locator('css='+selector).first().scrollIntoViewIfNeeded({timeout:3000});
  await page.waitForLoadState('load',{timeout:3000}).catch(()=>{});
  await page.evaluate(()=>Promise.race([Promise.allSettled([document.fonts.ready,
    ...Array.from(document.images).slice(0,32).map(i=>i.decode())]),new Promise(r=>setTimeout(r,1500))]));
  const data=await page.screenshot({type:'jpeg',quality:82,animations:'disabled',timeout:5000,
    mask:[page.locator('input[type=password],input[autocomplete=one-time-code]')]});
  if(data.length>1600000) throw Error('Image too large');
  return data;
}

// Always use a fresh, anonymous context. Never publish a signed-in tab.
export async function publicScreenshot(url,timeout){
  await publicUrl(url);
  const session=await newSession();
  try{
    await session.open(url);
    const page=session.page;
    session.verify('Anonymous');
    if(timeout>0)await waitForContent(page,new URL(page.url()).origin,timeout);
    const target=page.url();
    const origin=new URL(target).origin;
    const data=await pixels(page);
    session.verify('Anonymous');
    if(!/^https?:\/\//.test(origin)||page.url()!==target)
      throw Error('Page changed during capture');
    const stats=await page.evaluate(()=>({
      chars:(document.body?.innerText||'').trim().length,
      images:Array.from(document.images).filter(i=>i.complete&&i.naturalWidth>8).length,
      pending:document.readyState!=='complete'
    }));
    if(!stats.chars && !stats.images)stats.pending=true;
    return {data,origin,...stats};
  }finally{await session.browser.close();}
}

async function render(html){
  if(!html)throw Error('Provide static HTML or SVG in html');
  const browser=await chromium.launch(options);
  try {
    const ctx=await browser.newContext({javaScriptEnabled:false,offline:true,acceptDownloads:false,
      serviceWorkers:'block',viewport:{width:1280,height:800}});
    await ctx.route('**/*',r=>r.abort());
    const page=await ctx.newPage();
    await page.setContent('<meta charset="utf-8"><meta http-equiv="Content-Security-Policy" content="default-src \'none\'; style-src \'unsafe-inline\'; img-src data:; base-uri \'none\'; form-action \'none\'">'+html,{timeout:4000});
    return await page.screenshot({type:'jpeg',quality:85,timeout:4500});
  }finally{await browser.close();}
}

async function safeView(page,origin){
  const u=new URL(page.url());
  if(u.origin!==origin || /\/(login|signin|oauth|authorize|challenge|account\/access|i\/flow)(\/|$)/i.test(u.pathname) ||
     await page.locator('input[type=password]:visible,input[autocomplete=one-time-code]:visible,[data-testid=loginButton]:visible').count())
    throw new PageError('Sign-in, verification or different site detected. Finish login in the dedicated Edge window. No image shared.');
}

export async function captureProfile(page,origin,verify,readImage,signal){
  signal?.throwIfAborted();
  verify('Dedicated Edge');
  await safeView(page,origin);
  const target=page.url();
  async function recheck(){
    signal?.throwIfAborted();
    verify('Dedicated Edge');
    await safeView(page,origin);
    if(page.url()!==target)throw new PageError('Page changed during capture. No image shared.');
  }
  signal?.throwIfAborted();
  const data=await readImage(page);
  await recheck();
  return {origin,data,profile:true};
}

function requireProfileMode(){
  if(process.env.STRATA_PROFILE_SHARING!=='automatic')
    throw new PageError('Dedicated browser access is not enabled. No anonymous fallback.');
}

// Interactive sign-in may be necessary when a site has expired its session.
// A signed-in page needs no second approval. Never expose a login form.
async function refreshLogin(s){
  if(s.phase!=='sign_in')return;
  s.verify('Dedicated Edge');
  if(new URL(s.page.url()).origin!==s.origin)throw new PageError('Unexpected login site');
  try{await safeView(s.page,s.origin);}
  catch(e){if(e instanceof PageError)return;throw e;}
  if(current!==s||s.page.isClosed())throw new PageError('Login window closed');
  s.boundUrl=s.page.url();
  s.phase='ready';
  s.page.on('framenavigated',frame=>{
    if(frame===s.page.mainFrame() && current===s)closeBrowser().catch(()=>{});
  });
}

export async function waitForContent(page,origin,timeout){
  await page.waitForSelector('body',{state:'attached',timeout:3500});
  // Wait for actual application content before taking a one-shot screenshot.
  const x=origin==='https://x.com';
  const ready=isX=>{
    const visible=el=>el && el.getBoundingClientRect().height>0;
    if(document.querySelector('input[type=password],input[autocomplete=one-time-code],[data-testid=loginButton]'))return true;
    if(isX)return [...document.querySelectorAll('article,[data-testid=tweet],[data-testid=emptyState],main [role=alert]')].some(visible);
    return document.body?.innerText.trim().length>0 || Array.from(document.images).some(i=>i.naturalWidth>0);
  };
  const seconds=Number(process.env.STRATA_CAPTURE_WAIT_SECONDS ?? 12);
  const budget=timeout??(x && Number.isInteger(seconds) && seconds>=0 && seconds<=25 ? seconds*1000 : x?12000:5000);
  const loaded=budget===0 ? await page.evaluate(ready,x) :
    await page.waitForFunction(ready,x,{timeout:budget}).then(()=>true,e=>{if(e.name==='TimeoutError')return false;throw e;});
  await safeView(page,origin);
  return loaded;
}

export function profileHeadless(share,interactive){
  return share || interactive!==true;
}

export async function shareScreenshot(url,useProfile,signal,waitSeconds){
  const timeout=waitSeconds==null?undefined:waitSeconds*1000;
  const target=screenshotTarget(url,useProfile,current?.origin);
  if(!target.profile)return publicScreenshot(target.url,timeout);
  requireProfileMode();
  if(busy)throw Error('Another browser operation is running.');
  busy=true;
  try{
    // A stale background tab must not lock the profile or substitute another page.
    if(current?.origin && !current.interactive)await closeBrowser();
    if(current?.origin){
      const s=current;
      await refreshLogin(s);
      if(s.phase!=='ready'||s.origin!==target.origin||s.boundUrl!==s.page.url()||
        (target.url!==s.boundUrl && !(target.url==='https://x.com/' && new URL(s.boundUrl).pathname==='/home')))
        throw new PageError('The active site needs sign-in or is on a different page. Never share a different page.');
      const loaded=await waitForContent(s.page,s.origin,timeout);
      return {...await captureProfile(s.page,s.origin,s.verify,pixels,signal),pending:!loaded};
    }
    return await login(target.url,true,signal,false,timeout);
  }catch(e){
    if(e instanceof PageError)throw e;
    throw Error('Dedicated Edge unavailable. Close its separate login window first. No image shared; do not use anonymous tools.');
  }finally{busy=false;}
}

async function login(url,share=false,signal,interactive=false,timeout){
  requireProfileMode();
  if(process.platform!=='win32')throw Error('Login requires the Windows desktop');
  const {u,ip}=await publicUrl(screenshotTarget(url,true).url);
  if(u.protocol!=='https:' || u.search || u.hash || !/^[a-z0-9.-]+$/i.test(u.hostname) || ip.family!==4)
    throw Error('Use the public HTTPS site address without parameters or tokens');
  if(current?.origin)throw Error('A sign-in session exists. Use status or close first.');
  await closeBrowser();
  // Storage belongs exclusively to the per-origin profile.
  const mappings=['MAP '+u.hostname+' '+ip.address];
  const apiOrigin=u.origin==='https://x.com'?'https://api.x.com':null;
  const staticHosts=new Set();
  if(apiOrigin){
    await Promise.all(['api.x.com','abs.twimg.com','pbs.twimg.com'].map(async host=>{
      const target=await publicUrl('https://'+host).catch(()=>null);
      if(target?.ip.family!==4)return;
      mappings.push('MAP '+host+' '+target.ip.address);
      if(host.endsWith('.twimg.com'))staticHosts.add(host);
    }));
  }
  const browser=await persistentEdge(u.origin,{...options,headless:profileHeadless(share,interactive),args:[...options.args.slice(0,-1),
    '--no-proxy-server','--disable-quic','--host-resolver-rules='+mappings.join(',')+',MAP * ~NOTFOUND']})
    .catch(()=>{throw new PageError('Could not open the site profile. Close its dedicated Edge window first, then try again.');});
  try{
    const ctx=browser;
    const page=ctx.pages()[0]??await ctx.newPage();
    for(const extra of ctx.pages().slice(1))await extra.close();
    const verify=watchDocument(page);
    const session={browser,page,interactive,origin:u.origin,phase:share?'capturing':'sign_in',verify};
    current=session;
    const discard=()=>{if(current===session)closeBrowser().catch(()=>{});};
    page.once('close',discard);
    ctx.on('page',p=>{if(p!==page)p.close().catch(()=>{});});
    await ctx.routeWebSocket('**/*',ws=>ws.close());
    await ctx.route('**/*',async route=>{
      try{
        const r=route.request(), dest=new URL(r.url());
        const api=dest.origin===apiOrigin && !r.isNavigationRequest() && ['xhr','fetch'].includes(r.resourceType());
        if((dest.origin===u.origin || api) && !dest.username && !dest.password &&
          (['GET','HEAD'].includes(r.method()) || (api && r.method()==='OPTIONS') || (interactive && session.phase==='sign_in' && r.method()==='POST'))){
          if(session.phase==='ready' && r.isNavigationRequest())return await route.abort();
          return await route.continue();
        }
        if(r.method()==='GET' && ['image','font','stylesheet','script'].includes(r.resourceType()) &&
          dest.protocol==='https:' && !r.isNavigationRequest()){
          if(staticHosts.has(dest.hostname) && !dest.port && !dest.username && !dest.password)
            return await route.continue();
          const {status,headers,body}=await request(dest.href);
          if(status===200)return await route.fulfill({status,contentType:headers['content-type']||'application/octet-stream',
            headers:headers['access-control-allow-origin']?{'access-control-allow-origin':headers['access-control-allow-origin']}:{},body});
        }
        await route.abort();
      }catch{await route.abort().catch(()=>{});}
    });
    const response=await page.goto(u.href,{waitUntil:'commit',timeout:12000});
    checkDocument(response?.status(),'Dedicated Edge');
    await page.waitForLoadState('domcontentloaded',{timeout:4000}).catch(()=>{});
    if(share){
      try{
        const loaded=await waitForContent(page,u.origin,timeout);
        return {...await captureProfile(page,u.origin,verify,pixels,signal),pending:!loaded};
      }finally{if(current===session)await closeBrowser();}
    }
    if(!interactive && u.origin==='https://x.com')await waitForContent(page,u.origin);
    session.expiry=setTimeout(discard,900000);
    await page.waitForSelector('body',{state:'attached',timeout:3500});
    await refreshLogin(session);
    return {state:session.phase,origin:u.origin,persistent:true,instruction:session.phase==='ready'
      ?'Page is ready. No confirmation needed. Use snapshot or screenshot directly.'
      :'The site needs interactive sign-in. Never ask for secrets. Use status after sign-in.'};
  }catch(e){
    if(current?.browser===browser)current=undefined;
    await browser.close().catch(()=>{});
    if(e instanceof PageError)throw e;
    const code=e.message?.match(/net::ERR_[A-Z_]+/)?.[0] || (e.name==='TimeoutError'?'timeout':'load failed');
    throw new PageError('Dedicated Edge navigation failed: '+code+'. No document available.');
  }
}

let busy=false;
export async function browse(args){
  if(busy)throw Error('Finish the previous browser action first');
  busy=true;
  try{return await perform(args);}
  catch(e){
    if(e instanceof PageError)throw e;
    if(current?.origin && !['login','status'].includes(args.action))
      throw Error('Private session unavailable or action blocked. Use status or close. Only the current dedicated page can be viewed.');
    throw e;
  }finally{busy=false;}
}

async function perform({action,url,selector,text,deltaY=650,html,interactive=false,wait_seconds}) {
  if(action==='close'){await closeBrowser();return 'Closed';}
  if(current?.phase==='sign_in' && action!=='render')await refreshLogin(current);
  if(action==='status')return {state:current?.phase || (current?'public':'closed'),origin:current?.origin,persistent:Boolean(current?.origin)};
  if(action==='render')return render(html);
  if(action==='login')return login(url,false,undefined,interactive,wait_seconds==null?undefined:wait_seconds*1000);
  if(action==='wait'){
    const s=current;
    if(!s||s.page.isClosed()||(s.origin && s.phase!=='ready'))throw new PageError('Open a page first.');
    const target=s.page.url();
    const ready=await waitForContent(s.page,new URL(target).origin,(wait_seconds??12)*1000);
    s.verify(s.origin?'Dedicated Edge':'Anonymous');
    if(current!==s||s.page.url()!==target)throw new PageError('Page changed while waiting.');
    return {ready,pending:!ready,instruction:'Capture the real viewport now. No placeholder or repeated waits.'};
  }
  const signed=current?.origin?current:null;
  if(signed){
    if(signed.phase!=='ready'||!['snapshot','screenshot','scroll'].includes(action)||selector||
       signed.boundUrl!==signed.page.url())throw Error('Dedicated page unavailable');
    signed.verify('Dedicated Edge');
    await safeView(signed.page,signed.origin);
  }
  if(action==='open'){
    try{
      if(!url)throw Error('open needs a public HTTP(S) URL. For static HTML use render(html).');
      await publicUrl(url);
    }catch(e){await closeBrowser();throw e;}
  }
  if(!current || current.page.isClosed()){
    await closeBrowser();
    if(action!=='open') throw Error('Open a URL first');
    current=await newSession();
  }
  const p=current.page;
  if(action==='open'){
    try{await current.open(url);}
    catch(e){await closeBrowser();throw e;}
  }
  if(action==='scroll')await p.evaluate(d=>window.scrollBy(0,d),deltaY);
  if(action==='screenshot'){
    current.verify(signed?'Dedicated Edge':'Anonymous');
    const before=p.url();
    const image=await pixels(p,selector);
    if(p.url()!==before || (signed && (current!==signed || p.url()!==signed.boundUrl)))throw Error('Page changed');
    current.verify(signed?'Dedicated Edge':'Anonymous');
    if(signed)await safeView(p,signed.origin);
    return image;
  }
  if(signed){
    const body=await p.locator('body').innerText({timeout:4000});
    if(current!==signed || p.url()!==signed.boundUrl)throw Error('Page changed');
    return {origin:signed.origin,text:body.slice(0,7000)};
  }
  if(action==='back') await p.goBack({waitUntil:'domcontentloaded'});
  if(action==='click' || action==='fill'){
    if(!selector || selector.includes('>>')) throw Error('A single CSS selector is required');
    const el=p.locator('css='+selector);
    if(action==='click') await el.click();
    else {
      if(await el.evaluate(e=>e.type==='password'||e.type==='file'||e.autocomplete==='one-time-code'))
        throw Error('Use login for manual sign-in. Never send secrets.');
      await el.fill(text || '');
    }
  }
  current.verify('Anonymous');
  return {url:p.url(),title:await p.title(),text:(await p.locator('body').innerText()).slice(0,7000),
    controls:await p.locator('a,button,input,textarea').evaluateAll(nodes=>nodes.slice(0,30).map(el=>({
      tag:el.tagName,id:el.id.slice(0,80),name:el.name?.slice(0,80),label:(el.innerText||el.placeholder||'').trim().slice(0,80)
    })))};
}

// A fresh offline browser process per calculation. The worker has no host file or Node bindings.
export async function python(code){
  const browser=await chromium.launch(options);
  try {
    const ctx=await browser.newContext({serviceWorkers:'block',acceptDownloads:false,permissions:[]});
    await ctx.routeWebSocket('**/*',ws=>ws.close());
    const origin='https://python.invalid/';
    await ctx.route('**/*',async route=>{
      const name=route.request().url().slice(origin.length);
      if(!route.request().url().startsWith(origin)) return route.abort();
      const headers={'content-security-policy':"default-src 'none'; script-src 'self' 'unsafe-eval' 'wasm-unsafe-eval'; connect-src 'self'; worker-src 'self'"};
      if(!name) return route.fulfill({headers,contentType:'text/html',body:'<!doctype html><title>Offline</title>'});
      if(name==='worker.js')return route.fulfill({headers,contentType:'application/javascript',body:
        "importScripts('/pyodide.js');onmessage=async e=>{try{let out='';const log=s=>{out=(out+s+'\\n').slice(0,8000)};"+
        "const py=await loadPyodide({indexURL:location.origin+'/',stdout:log,stderr:log});"+
        "let v=await py.runPythonAsync(e.data);postMessage({output:out,result:v==null?'':String(v).slice(0,4000)})"+
        "}catch(e){postMessage({error:String(e).slice(0,2000)})}}"});
      const allowed=new Map([['pyodide.js','application/javascript'],['pyodide.asm.js','application/javascript'],
        ['pyodide.asm.wasm','application/wasm'],['pyodide-lock.json','application/json'],['python_stdlib.zip','application/zip']]);
      if(!allowed.has(name)) return route.abort();
      const body=await readFile(new URL('./node_modules/pyodide/'+name,import.meta.url));
      await route.fulfill({headers,body,contentType:allowed.get(name)});
    });
    const p=await ctx.newPage();
    await p.goto(origin);
    const answer=await p.evaluate(src=>new Promise(resolve=>{
      const w=new Worker('/worker.js');
      const finish=value=>{w.terminate();resolve(value);};
      w.onmessage=e=>finish(e.data);
      w.onerror=e=>finish({error:e.message});
      setTimeout(()=>finish({error:'Execution timed out'}),12000);
      w.postMessage(src);
    }),code);
    if(answer?.error) throw Error(answer.error);
    return answer;
  }finally{await browser.close();}
}
