"""Run with Strata Control's Python. No credentials, local files or personal browser profiles."""
import sys, shutil, tempfile, os, hashlib
from pathlib import Path
sys.path.insert(0, str(Path(sys.executable).parent.parent))
from serve import mcp

folder = Path(sys.argv[1]).resolve()
pc = {"command":shutil.which("node.exe"), "args":[str(folder/"server.mjs")], "cwd":str(folder)}
if "--profile-share" in sys.argv:
    fixture=tempfile.TemporaryDirectory(prefix="edge-share-")
    appdata=Path(fixture.name).resolve()
    (appdata/"StrataBluetooth"/"Shared").mkdir(parents=True)
    pc["env"]={"LOCALAPPDATA":str(appdata),"STRATA_PROFILE_SHARING":"automatic"}
hub = mcp.hub_from_config({"mcp_servers":{"pc":pc},"mcp":{
    "image_results":True, "timeout_s":20, "start_timeout_s":8}})

def check(action, ok=True, image=False, **kwargs):
    result = hub.call("pc__browser", dict(action=action, **kwargs))
    assert result["ok"] == ok, (action,result["text"][:170])
    if image:
        item, = result["images"]
        data = (Path(hub.media_dir)/item["url"].split("/")[-1]).read_bytes()
        assert data[:2]==b"\xff\xd8" and data[-2:]==b"\xff\xd9" and len(data)>4000
        print("JPEG",len(data))
    print("PASS",action,"ok" if ok else "blocked")
    return result["text"]

with tempfile.TemporaryDirectory() as tmp:
    hub.media_dir = tmp
    try:
        hub.start(wait=True)
        if "--share" in sys.argv or "--profile-share" in sys.argv:
            blocked=hub.call("pc__share_screenshot",{"url":"http://127.0.0.1/"})
            assert not blocked["ok"]
            profile="--profile-share" in sys.argv
            args={"url":"https://example.com/","use_profile":True} if profile else {"url":sys.argv[sys.argv.index("--share")+1]}
            result=hub.call("pc__share_screenshot",args)
            assert result["ok"],result["text"][:180]
            item,=result["images"]
            data=(Path(hub.media_dir)/item["url"].split("/")[-1]).read_bytes()
            digest=hashlib.sha256(data).hexdigest()
            assert result["text"].startswith("strata-web:"+digest+"\n")
            if profile: assert '"profile":true' in result["text"]
            shared=(appdata if profile else Path(os.environ["LOCALAPPDATA"]))/"StrataBluetooth"/"Shared"/("strata-web-"+digest+".jpg")
            assert shared.read_bytes()==data
            print("PASS screenshot, blocked loopback, exact JPEG match",shared,len(data))
            sys.exit(0)
        check("login",False,url="https://127.0.0.1/")
        check("open",False,url="file:///C:/Windows/win.ini")
        check("screenshot",False)
        check("render",image=True,html='<svg width="1200" height="700"><rect width="600" height="700" fill="blue"/><rect x="600" width="600" height="700" fill="orange"/></svg>')
        assert "closed" in check("status")
        if "--online" in sys.argv:
            assert "Example Domain" in check("open",url="https://example.com/")
            check("scroll",deltaY=450)
            check("screenshot",image=True,selector="body")
            check("close")
    finally:
        hub.close()
