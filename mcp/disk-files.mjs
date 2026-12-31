// Keep the official read-only filesystem server and refuse access to the dedicated
// browser store before forwarding requests. No profile data travels over MCP.
import { PassThrough } from 'node:stream';
import { createInterface } from 'node:readline';
import { fileURLToPath } from 'node:url';
import { realpathSync } from 'node:fs';
import { join,resolve,normalize,isAbsolute,relative,sep } from 'node:path';
import {advertise,visual,readVisual,cancel,shutdown} from './media.mjs';
import { main, resolveAllowedDirectories } from '@modelcontextprotocol/server-filesystem/dist/index.js';
import { expandHome } from '@modelcontextprotocol/server-filesystem/dist/path-utils.js';

const roots=process.argv.slice(4);
if(process.argv[2]!=='--read-only'||process.argv[3]!=='--confine-roots'||!roots.length||!roots.every(isAbsolute))
  throw Error('Expected read-only, confined disk roots');
const privateStores=['EdgeProfiles','Contexts'].map(name=>join(realpathSync.native(process.env.LOCALAPPDATA),'StrataBluetooth',name).toLowerCase());
const within=path=>privateStores.some(root=>path===root||path.startsWith(root+sep));
function check(name,params){
  if(typeof name!=='string')throw Error();
  const path=normalize(expandHome(name));
  if(path.startsWith('\\')||path.slice(2).includes(':'))throw Error();
  const choices=isAbsolute(path)?[path]:roots.map(root=>resolve(root,path));
  for(const candidate of choices){
    let actual=candidate.toLowerCase();
    if(within(actual))throw Error();
    try{actual=realpathSync.native(candidate).toLowerCase();}
    catch(e){if(e.code==='ENOENT'||e.code==='ENOTDIR')continue;throw e;}
    if(within(actual))throw Error();
    for(const profiles of privateStores)if(profiles.startsWith(actual.endsWith(sep)?actual:actual+sep) &&
       ['search_files','directory_tree'].includes(params.name)){
      const sub=relative(actual,profiles).split(sep).join('/');
      params.arguments.excludePatterns=[...(params.arguments.excludePatterns??[]),sub,sub+'/**','**/EdgeProfiles','**/EdgeProfiles/**','**/StrataBluetooth/Contexts','**/StrataBluetooth/Contexts/**'];
    }
  }
}
function protect(req){
  if(req.method==='resources/read')check(fileURLToPath(req.params.uri),req.params);
  if(req.method!=='tools/call')return;
  const p=req.params, a=p.arguments??{};
  if(p.name==='list_allowed_directories')return;
  if(p.name==='read_multiple_files'){
    if(!Array.isArray(a.paths))throw Error();
    for(const value of a.paths)check(value,p);
  }else check(a.path,p);
}

const input=new PassThrough();
const catalog=new PassThrough();
const allowed=await resolveAllowedDirectories(roots);
if(!allowed.length)throw Error('No accessible roots');
const send=msg=>process.stdout.write(JSON.stringify(msg)+'\n');
createInterface({input:catalog,crlfDelay:Infinity}).on('line',line=>{
  const message=JSON.parse(line);
  if(Array.isArray(message.result?.tools)){
    for(const tool of message.result.tools)if(tool.name==='read_media_file')advertise(tool);
  }
  send(message);
});
const running=await main(process.argv.slice(2),input,catalog);
const lines=createInterface({input:process.stdin,crlfDelay:Infinity});
lines.on('line',line=>{
  let msg;
  try{
    msg=JSON.parse(line);
    if(Array.isArray(msg))throw Error();
    protect(msg);
    if(msg.method==='notifications/cancelled')cancel(msg.params?.requestId);
    if(msg.method==='tools/call' && msg.params?.name==='read_media_file' && visual(msg.params.arguments??{})){
      readVisual(msg.id,msg.params.arguments,allowed,check).then(result=>send({jsonrpc:'2.0',id:msg.id,result}));
      return;
    }
    input.write(JSON.stringify(msg)+'\n');
  }catch{
    process.stdout.write(JSON.stringify({jsonrpc:'2.0',id:msg?.id??null,
      error:{code:-32602,message:'Path unavailable. Private Edge profiles and encrypted conversation caches are excluded. Use pc__browser login for user-approved page access.'}})+'\n');
  }
});
lines.once('close',()=>{shutdown();input.end()});
for(const signal of ['SIGINT','SIGTERM'])
  process.once(signal,()=>running.close().then(()=>process.exit(0),()=>process.exit(1)));
