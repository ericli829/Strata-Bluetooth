import dns from 'node:dns/promises';
import http from 'node:http';
import https from 'node:https';
import { gunzipSync, inflateSync, brotliDecompressSync, zstdDecompressSync } from 'node:zlib';
import { execFileSync } from 'node:child_process';
import { join } from 'node:path';
import ipaddr from 'ipaddr.js';
import { Readability } from '@mozilla/readability';
import { parseHTML } from 'linkedom';

function localProxy() {
  let proxy = process.env.HTTPS_PROXY || process.env.HTTP_PROXY;
  if (!proxy && process.platform==='win32') {
    try {
      const settings=execFileSync(join(process.env.SystemRoot,'System32','reg.exe'),
        ['query',String.raw`HKCU\Software\Microsoft\Windows\CurrentVersion\Internet Settings`],
        {encoding:'utf8',windowsHide:true,timeout:2000});
      if(/ProxyEnable\s+REG_DWORD\s+0x1\b/i.test(settings))
        proxy=settings.match(/ProxyServer\s+REG_SZ\s+([^\s]+)/i)?.[1];
    }catch { /* A direct connection is still possible. */ }
  }
  const port=proxy?.match(/^(?:http:\/\/)?(?:127\.0\.0\.1|localhost):(\d{1,5})\/?$/i)?.[1];
  return port && Number(port)<=65535 ? 'http://127.0.0.1:'+port : undefined;
}
const proxy=localProxy();
const httpsAgent=new https.Agent({keepAlive:false,proxyEnv:proxy?{HTTPS_PROXY:proxy}:undefined});
const dnsCache=new Map();
const resolving=new Map();
function sharedLookup(host){
  if(!resolving.has(host))
    resolving.set(host,publicRecords(host).finally(()=>resolving.delete(host)));
  return resolving.get(host);
}
async function publicRecords(host) {
  const cached=dnsCache.get(host);
  if(cached?.until>Date.now())return cached.ips;
  for(const endpoint of ['https://cloudflare-dns.com/dns-query','https://dns.google/resolve']){
    try {
      const response=await fetch(endpoint+'?type=A&name='+encodeURIComponent(host),
        {headers:{accept:'application/dns-json'},redirect:'error',signal:AbortSignal.timeout(4500)});
      if(!response.ok) continue;
      const result=await response.json();
      const ips=(result.Answer || []).filter(r=>r.type===1).map(r=>({address:r.data,family:4}));
      if(!ips.length) continue;
      if(dnsCache.size>=128) dnsCache.clear();
      dnsCache.set(host,{ips,until:Date.now()+30000});
      return ips;
    }catch { /* Try the other resolver on transport errors. */ }
  }
  throw Error('Could not resolve public address through DNS over HTTPS');
}

// Use the checked address for the connection itself. Do not forward browser credentials across redirects.
export async function publicUrl(raw) {
  const u = new URL(raw);
  if (!['https:', 'http:'].includes(u.protocol) || u.port || u.username || u.password)
    throw Error('Only HTTP and HTTPS on default ports are supported');
  const host = u.hostname.replace(/^\[|\]$/g, '');
  if (/^(localhost|.*\.(localhost|local|internal|home|lan))\.?$/i.test(host) ||
      (!host.includes('.') && !host.includes(':'))) throw Error('Local host blocked');
  let ips = await dns.lookup(host, {all:true, order:'ipv4first'});
  // Fake-IP proxies synthesize benchmark addresses. Resolve the public name
  // independently, never dial the synthetic range or a private DNS answer.
  if (!ipaddr.isValid(host) && ips.length && ips.every(x=>/^198\.(18|19)\./.test(x.address))) {
    ips=await sharedLookup(host);
  }
  if (!ips.length || ips.some(({address}) => ipaddr.process(address).range() !== 'unicast'))
    throw Error('Private or reserved network blocked');
  return {u, ip:ips[0]};
}

export function decodeBody(data,headers){
  const encoding=(headers['content-encoding']||'identity').toLowerCase().trim();
  if(!data.length || encoding==='identity')return data;
  const decode=new Map([['gzip',gunzipSync],['deflate',inflateSync],['br',brotliDecompressSync],['zstd',zstdDecompressSync]]).get(encoding);
  if(!decode)throw Error('Unsupported content encoding');
  const plain=decode(data,{maxOutputLength:6000000});
  delete headers['content-encoding'];
  delete headers['content-length'];
  return plain;
}

export async function request(raw, method='GET', headers={}) {
  const {u,ip} = await publicUrl(raw);
  return new Promise((resolve,reject) => {
    const api = u.protocol === 'https:' ? https : http;
    const host=u.hostname.replace(/^\[|\]$/g,'');
    // The proxy receives the validated IP. TLS still checks the original hostname.
    const req = api.request({
      hostname:ip.address, path:u.pathname+u.search, method,
      agent:api===https?httpsAgent:false, servername:ipaddr.isValid(host)?'':host,
      signal:AbortSignal.timeout(15000),
      headers:{host:u.host,'user-agent':headers['user-agent'] || 'StrataReader/1.0',
               'accept':headers.accept || 'text/html,text/plain,application/json',
               'accept-encoding':'gzip, deflate, br'}
    }, res => {
      let size=0;
      const parts=[];
      res.on('error', reject);
      res.on('data', part=>{
        if ((size+=part.length)>3_000_000) res.destroy(Error('Resource too large'));
        else parts.push(part);
      });
      res.on('end',()=>{
        try{resolve({status:res.statusCode, headers:res.headers, body:decodeBody(Buffer.concat(parts),res.headers)});}
        catch(e){reject(e);}
      });
    });
    req.on('error',reject);
    req.end();
  });
}

export async function article(url) {
  for(let i=0;i<5;i++) {
    const {status,headers,body} = await request(url);
    if(status>=300 && status<400 && headers.location) {
      url=new URL(headers.location,url).href;
      continue;
    }
    if(status!==200) throw Error('Anonymous fetch HTTP '+status+'. No login session was used.');
    const type=headers['content-type'] || '';
    if(!/^(text\/|application\/(json|xhtml\+xml))/i.test(type)) throw Error('Expected a text page');
    const text=new TextDecoder(type.match(/charset=["']?([\w-]+)/i)?.[1] || 'utf-8').decode(body);
    if(!type.includes('html')) return {url,text:text.slice(0,12000)};
    const {document}=parseHTML(text);
    for(const el of document.querySelectorAll('script,style,noscript,iframe,template')) el.remove();
    const fallback=document.body?.textContent || '';
    const parsed=new Readability(document,{maxElemsToParse:30000}).parse();
    return {url,title:parsed?.title || document.title,text:(parsed?.textContent || fallback).replace(/\s+/g,' ').trim().slice(0,12000)};
  }
  throw Error('Too many redirects');
}
