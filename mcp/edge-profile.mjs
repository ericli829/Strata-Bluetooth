import { chromium } from 'playwright-core';
import { createHash } from 'node:crypto';
import { lstat, mkdir, realpath } from 'node:fs/promises';
import { join } from 'node:path';

export const profilesRoot=join(process.env.LOCALAPPDATA,'StrataBluetooth','EdgeProfiles');

// Only derive paths from the HTTPS origin. No tool accepts a browser profile path.
export async function siteProfile(origin){
  const u=new URL(origin);
  if(u.protocol!=='https:' || u.origin!==origin || u.port)throw Error('Expected an HTTPS origin');
  const key=origin==='https://x.com'?'x.com':createHash('sha256').update(origin).digest('hex');
  const profile=join(profilesRoot,key);
  for(const dir of [profilesRoot,profile]){
    await mkdir(dir,{recursive:true});
    const info=await lstat(dir);
    if(!info.isDirectory() || info.isSymbolicLink() || (await realpath(dir)).toLowerCase()!==dir.toLowerCase())
      throw Error('Browser profile must be a regular local directory');
  }
  return profile;
}

export async function persistentEdge(origin,launch){
  const folder=await siteProfile(origin);
  return chromium.launchPersistentContext(folder,{
    ...launch,channel:'msedge',chromiumSandbox:true,acceptDownloads:false,
    permissions:[],serviceWorkers:'block',viewport:{width:1280,height:800},
    args:[...launch.args,'--disable-background-mode','--no-first-run','--no-default-browser-check']
  });
}
