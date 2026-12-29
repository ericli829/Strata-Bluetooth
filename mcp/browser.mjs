import { chromium } from 'playwright-core';
import { readFile } from 'node:fs/promises';
import { publicUrl, request } from './web.mjs';

const options={channel:'msedge',headless:true,chromiumSandbox:true,timeout:12000,
  args:['--disable-background-networking','--disable-extensions','--disable-sync',
        '--force-webrtc-ip-handling-policy=disable_non_proxied_udp','--host-resolver-rules=MAP * ~NOTFOUND']};
let current;
export async function closeBrowser(){
  const old=current;
  current=undefined;
  if(old) await old.browser.close();
}

async function newSession(){
  const browser=await chromium.launch(options);
  try {
    const ctx=await browser.newContext({acceptDownloads:false,serviceWorkers:'block',permissions:[]});
    await ctx.routeWebSocket('**/*', ws=>ws.close());
    await ctx.route('**/*', async route=>{
      try {
        const r=route.request();
        if(!['GET','HEAD'].includes(r.method()) || ['media','font','image'].includes(r.resourceType()))
          return await route.abort();
        let url=r.url();
        const origin=new URL(url).origin;
        for(let n=0;n<5;n++){
          const {status,headers,body}=await request(url,r.method(),r.headers());
          if(status>=300 && status<400 && headers.location){
            url=new URL(headers.location,url).href;
            if(new URL(url).origin!==origin) throw Error('Open the target origin directly');
            continue;
          }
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
    ctx.on('page',p=>{if(p!==page)p.close().catch(()=>{});});
    page.setDefaultTimeout(7000);
    return {browser,page};
  }catch(e){await browser.close();throw e;}
}

export async function browse({action,url,selector,text}) {
  if(action==='close'){await closeBrowser();return 'Closed';}
  if(action==='open') await publicUrl(url);
  if(!current || current.page.isClosed()){
    await closeBrowser();
    if(action!=='open') throw Error('Open a URL first');
    current=await newSession();
  }
  const p=current.page;
  if(action==='open') await p.goto(url,{waitUntil:'domcontentloaded',timeout:15000});
  if(action==='back') await p.goBack({waitUntil:'domcontentloaded'});
  if(action==='click' || action==='fill'){
    if(!selector || selector.includes('>>')) throw Error('A single CSS selector is required');
    const el=p.locator('css='+selector);
    if(action==='click') await el.click();
    else await el.fill(text || '');
  }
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
