"""Exercise real Strata MCP discovery against isolated directories, not live files."""
import json, os, sys, tempfile
from pathlib import Path

sys.path.insert(0, str(Path(sys.executable).parent.parent))
from serve import mcp

root = Path(os.environ["LOCALAPPDATA"]) / "StrataBluetooth" / "toolkit"
cfg = json.loads((root / "servers.json").read_text(encoding="utf-8-sig"))
with tempfile.TemporaryDirectory() as tmp:
    base = Path(tmp)
    work = base / "workspace"
    work.mkdir()
    disk = cfg["disk"]
    servers = {
        "files": dict(cfg["files"], args=[str(root/"workspace-files.mjs"), str(work)], cwd=str(work)),
        "disk": dict(disk, args=[disk["args"][0], "--read-only", "--confine-roots", str(base)], cwd=str(base))
    }
    hub = mcp.hub_from_config({"mcp_servers":servers, "mcp":{"start_timeout_s":7,"timeout_s":5}})
    try:
        hub.start(wait=True)
        tools = sorted(hub.routes())
        print("Media tools:", [x for x in tools if "media" in x])
        assert [x for x in tools if "media" in x] == ["disk__read_media_file"]
        assert "disk__write_file" not in tools and "files__write_file" in tools
        assert hub.call("files__write_file", dict(path=str(work/"ok.txt"), content="ok"))["ok"]
        assert (work/"ok.txt").read_text()=="ok"
        assert not hub.call("files__write_file", dict(path=str(base/"reject.txt"),content="no"))["ok"]
        assert not (base/"reject.txt").exists()
        print("PASS scoped writes, read-only disk, unique vision tool")
    finally:
        hub.close()
