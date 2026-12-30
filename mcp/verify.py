"""Use Strata's actual MCP transport. No edit to the active model or personal files."""
import json
import os
from pathlib import Path
import shutil
import sys
import tempfile
import traceback
from concurrent.futures import ThreadPoolExecutor

root = Path(__file__).resolve().parent
control = Path(sys.executable).parent.parent
sys.path.insert(0, str(control))
from serve import mcp


def servers(data):
    node = shutil.which("node.exe")
    if not node:
        raise FileNotFoundError("node.exe")
    modules = root / "node_modules" / "@modelcontextprotocol"
    shared = data / "Shared"
    shared.mkdir(exist_ok=True)
    if shared.is_symlink() or shared.is_junction():
        raise RuntimeError("Shared must be a regular directory")
    return {
        "files": {"command": node, "args": [str(modules/"server-filesystem/dist/index.js"), str(shared)],
                  "cwd": str(shared)},
        "memory": {"command": node, "args": [str(modules/"server-memory/dist/index.js")],
                   "env": {"MEMORY_FILE_PATH": str(data/"memory.jsonl")}, "cwd": str(data)},
        "pc": {"command": node, "args": [str(root/"server.mjs")],
               "env": {"SEARCH_PYTHON": sys.executable, "STRATA_PROFILE_SHARING":"disabled"}, "cwd": str(root)}
    }


def verify(data):
    hub = mcp.hub_from_config({"mcp_servers": servers(data), "mcp": {"start_timeout_s": 25, "timeout_s": 35}})
    failures = []

    def call(name, reject=False, **args):
        result = hub.call(name, args)
        if result["ok"] == reject:
            raise AssertionError(name + " " + result["text"][:280])
        return result["text"]

    def files():
        p = data/"Shared"/"hello.txt"
        call("files__write_file", path=str(p), content="MCP中文")
        assert "MCP中文" in call("files__read_text_file", path=str(p))
        (data/"outside.txt").write_text("out-of-bounds")
        call("files__read_text_file", True, path=str(data/"outside.txt"))
        call("files__write_file", True, path=str(data/"no.txt"), content="denied")
        assert not (data/"no.txt").exists()

    def memory():
        entity = {"name": "Smoke42", "entityType": "test", "observations": ["MCP_OK"]}
        call("memory__create_entities", entities=[entity])
        assert (data/"memory.jsonl").exists()
        assert "MCP_OK" in call("memory__search_nodes", query="Smoke42")
        call("memory__delete_entities", entityNames=["Smoke42"])

    def pc():
        for bad in ("http://127.0.0.1/", "http://[::1]/", "file:///C:/Windows/win.ini"):
            call("pc__fetch", True, url=bad)
            call("pc__browser", True, action="open", url=bad)
        for bad in ("-export-txt", "content:example", "path|other"):
            call("pc__everything", True, query=bad)
        assert "loadPercent" in call("pc__system_status")
        print("PASS local network exclusions, Everything argument filters and system metrics")
        output = call("pc__python", code="import statistics; print(statistics.mean([10, 20, 30]))")
        assert "20" in output, output

    def web():
        assert "Example Domain" in call("pc__fetch", url="https://example.com/")
        print("PASS article extraction")
        try:
            assert "Example Domain" in call("pc__browser", action="open", url="https://example.com/")
            assert "Example Domain" in call("pc__browser", action="snapshot")
        finally:
            call("pc__browser", action="close")

    def search():
        assert "https://" in call("pc__web_search", query="Python documentation", limit=2)

    try:
        hub.start(wait=True)
        routes = sorted(hub.routes())
        print("TOOLS", routes)
        for test in (files, memory, pc, web, search):
            try:
                test()
                print("PASS", test.__name__)
            except Exception:
                failures.append(test.__name__)
                traceback.print_exc()
    finally:
        hub.close()
    if failures:
        raise RuntimeError("Failed groups: " + ", ".join(failures))


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(prefix="strata-tools-") as directory:
        verify(Path(directory))
    target = root.parent
    config = servers(target)
    workspace = os.environ.get("STRATA_WORKSPACE")
    if workspace:
        folder = Path(workspace)
        if not folder.is_absolute() or not folder.is_dir() or folder.is_symlink() or folder.is_junction():
            raise RuntimeError("Check STRATA_WORKSPACE before adding it to file tools")
        if str(folder) not in config["files"]["args"]:
            config["files"]["args"].append(str(folder))
        config["files"]["cwd"] = str(folder)
    saved = root/"servers.json"
    if saved.exists():
        previous = json.loads(saved.read_text(encoding="utf-8-sig"))
        if previous.get("pc",{}).get("env",{}).get("STRATA_PROFILE_SHARING")=="automatic":
            config["pc"]["env"]["STRATA_PROFILE_SHARING"]="automatic"
        disk = previous.get("disk")
        if disk and disk["args"][1:3] == ["--read-only", "--confine-roots"]:
            config["disk"] = dict(config["files"], args=[str(root/"disk-files.mjs"), *disk["args"][1:]])
            config["files"]["args"][0] = str(root/"workspace-files.mjs")
    saved.write_text(json.dumps(config, indent=2), encoding="utf-8")
    print("Verified MCP configuration ready")
