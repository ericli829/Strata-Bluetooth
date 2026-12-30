// Keep the official read-only filesystem server and refuse access to the dedicated
// browser store before forwarding requests. No profile data travels over MCP.
import { PassThrough } from 'node:stream';
import { createInterface } from 'node:readline';
import { fileURLToPath } from 'node:url';
import { realpathSync } from 'node:fs';
import { join,resolve,normalize,isAbsolute,relative,sep } from 'node:path';
import { main } from '@modelcontextprotocol/server-filesystem/dist/index.js';
import { expandHome } from '@modelcontextprotocol/server-filesystem/dist/path-utils.js';

const roots=process.argv.slice(4);
if(process.argv[2]!=='--read-only'||process.argv[3]!=='--confine-roots'||!roots.length||!roots.every(isAbsolute))
  throw Error('Expected read-only, confined disk roots');
const storePath=join(realpathSync.native(process.env.LOCALAPPDATA),'StrataBluetooth','EdgeProfiles');
const profiles=storePath.toLowerCase();
const within=path=>path===profiles||path.startsWith(profiles+sep);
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
    if(profiles.startsWith(actual.endsWith(sep)?actual:actual+sep) &&
       ['search_files','directory_tree'].includes(params.name)){
      const sub=relative(actual,storePath).split(sep).join('/');
      params.arguments.excludePatterns=[...(params.arguments.excludePatterns??[]),sub,sub+'/**','**/EdgeProfiles','**/EdgeProfiles/**'];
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
const running=await main(process.argv.slice(2),input,process.stdout);
const lines=createInterface({input:process.stdin,crlfDelay:Infinity});
lines.on('line',line=>{
  let msg;
  try{
    msg=JSON.parse(line);
    if(Array.isArray(msg))throw Error();
    protect(msg);
    input.write(JSON.stringify(msg)+'\n');
  }catch{
    process.stdout.write(JSON.stringify({jsonrpc:'2.0',id:msg?.id??null,
      error:{code:-32602,message:'Path unavailable. The private Edge profile is excluded. Use pc__browser login for user-approved page access.'}})+'\n');
  }
});
lines.once('close',()=>input.end());
for(const signal of ['SIGINT','SIGTERM'])
  process.once(signal,()=>running.close().then(()=>process.exit(0),()=>process.exit(1)));
