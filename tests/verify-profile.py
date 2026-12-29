"""Non-account regression: use a synthetic page and disposable profile, never a real login."""
import os, sys, tempfile, subprocess, shutil
from pathlib import Path

sys.path.insert(0,str(Path(sys.executable).parent.parent))
from serve import mcp

toolkit=Path(sys.argv[1]).resolve()
node=shutil.which("node.exe")
with tempfile.TemporaryDirectory(prefix="strata-profile-check-") as directory:
    directory=str(Path(directory).resolve())
    base=Path(directory)
    if "--edge" in sys.argv:
        subprocess.run([node,"--input-type=module","-e",r"""
          import assert from 'node:assert/strict';
          import {persistentEdge,siteProfile} from './edge-profile.mjs';
          const origin='https://profile-test.invalid';
          assert.notEqual(await siteProfile(origin),await siteProfile('https://x.com'));
          for(const first of [true,false]){
            const ctx=await persistentEdge(origin,{headless:true,timeout:6000,args:['--disable-background-networking','--disable-sync','--disable-extensions','--host-resolver-rules=MAP * ~NOTFOUND']});
            try {
              await ctx.route('**/*',route=>route.fulfill({contentType:'text/html',body:'<title>Test</title>'}));
              const p=ctx.pages()[0];
              await p.goto(origin,{timeout:2500});
              if(first)await p.evaluate(()=>localStorage.setItem('synthetic','reopen'));
              else assert.equal(await p.evaluate(()=>localStorage.getItem('synthetic')),'reopen');
            }finally{await ctx.close();}
          }
          console.log('PASS independent origins, persistent storage after closing Edge');
        """],cwd=toolkit,env={**os.environ,"LOCALAPPDATA":directory},check=True)
    private=base/"StrataBluetooth"/"EdgeProfiles"
    private.mkdir(parents=True,exist_ok=True)
    protected=private/"private-marker.txt"
    protected.write_text("private-test")
    public=base/"public.txt"
    public.write_text("public-test")
    disk={"command":node,"args":[str(toolkit/"disk-files.mjs"),"--read-only","--confine-roots",directory],
          "env":{"LOCALAPPDATA":directory},"cwd":directory}
    hub=mcp.hub_from_config({"mcp_servers":{"disk":disk},"mcp":{"start_timeout_s":5,"timeout_s":3}})
    try:
        hub.start(wait=True)
        assert "disk__write_file" not in hub.routes()
        assert "public-test" in hub.call("disk__read_text_file",{"path":str(public)})["text"]
        for tool,opts in [("read_text_file",{"path":str(protected)}),("read_multiple_files",{"paths":[str(public),str(protected)]}),
                          ("list_directory",{"path":str(private)}),("read_media_file",{"path":str(protected)})]:
            assert not hub.call("disk__"+tool,opts)["ok"],tool
        for tool,opts in [("directory_tree",{}),("search_files",{"pattern":"**/*.txt"})]:
            result=hub.call("disk__"+tool,dict(path=directory,**opts))
            assert result["ok"] and "public.txt" in result["text"] and "private-marker" not in result["text"],tool
        print("PASS disk reads, private profile denial, bulk reads and tree/search exclusions")
    finally:hub.close()
