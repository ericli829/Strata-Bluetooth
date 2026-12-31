"""Stage dependencies in the user profile, never install into Strata's bundled Python."""
import hashlib
import io
import os
from pathlib import Path
import shutil
import subprocess
import sys
import urllib.request
import zipfile

src = Path(__file__).resolve().parent
dest = Path(os.environ["LOCALAPPDATA"]) / "StrataBluetooth" / "toolkit"
dest.mkdir(parents=True, exist_ok=True)
os.chdir(dest)
for item in ("package.json", "server.mjs", "browser.mjs", "web.mjs", "edge-profile.mjs", "disk-files.mjs", "media.mjs", "media.py", "workspace-files.mjs", "search.py", "verify.py"):
    shutil.copy2(src / item, dest / item)
if (src / "package-lock.json").exists():
    shutil.copy2(src / "package-lock.json", dest / "package-lock.json")


def download(url, digest):
    with urllib.request.urlopen(url, timeout=30) as response:
        data = response.read()
    if hashlib.sha256(data).hexdigest() != digest:
        raise ValueError("Unexpected digest " + url)
    return data


print("Staging signed ES CLI", flush=True)
es = src.parent / ".tools" / "es.exe"
if es.exists():
    shutil.copy2(es, "es.exe")
else:
    packed = download("https://www.voidtools.com/ES-1.1.1.40.x64.zip",
                      "a4e0f429c03f7b768cf777ad25a55c10c1b82ff06d5cae4ac52925b7b19b16ec")
    Path("es.exe").write_bytes(zipfile.ZipFile(io.BytesIO(packed)).read("es.exe"))
if hashlib.sha256(Path("es.exe").read_bytes()).hexdigest() != "7fadef668b9d1740c58f7e8935e559d7ac89265923969228ab868791b8005731":
    raise ValueError("Unexpected ES binary")
shell = shutil.which("pwsh.exe") or "powershell.exe"
subprocess.run([shell, "-NoProfile", "-NonInteractive", "-Command",
                "$ErrorActionPreference='Stop'; if((Get-AuthenticodeSignature -LiteralPath .\\es.exe).Status -ne 'Valid'){exit 2}"], check=True)
print("ES digest and signature verified", flush=True)

print("Installing npm packages", flush=True)
npm = shutil.which("npm.cmd")
if not npm:
    raise RuntimeError("npm.cmd is required")
subprocess.run([npm, "ci" if Path("package-lock.json").exists() else "install",
                "--ignore-scripts", "--no-fund", "--no-audit", "--fetch-retries=2", "--fetch-timeout=45000"], check=True)
print("Installing search libraries", flush=True)
wheel = dest / "pip-25.3-py3-none-any.whl"
wheel.write_bytes(download("https://files.pythonhosted.org/packages/44/3c/d717024885424591d5376220b5e836c2d5293ce2011523c9de23ff7bf068/pip-25.3-py3-none-any.whl",
                           "9655943313a94722b7774661c21049070f6bbb0a1516bf02f7c8d5d9201514cd"))
subprocess.run([sys.executable, "-I", "-c",
                "import sys,runpy;sys.path.insert(0,sys.argv.pop(1));runpy.run_module('pip',run_name='__main__')",
                str(wheel), "--isolated", "--disable-pip-version-check", "install", "--target", str(dest/"packages"),
                "--upgrade", "--only-binary=:all:", "--no-input", "ddgs==9.16.1"], check=True)
import json
subprocess.run([sys.executable, "-I", "-c",
                "import sys,runpy;sys.path.insert(0,sys.argv.pop(1));runpy.run_module('pip',run_name='__main__')",
                str(wheel), "--isolated", "--disable-pip-version-check", "install", "--target", str(dest/"media-packages"),
                "--upgrade", "--only-binary=:all:", "--no-input", "pillow==13.0.0", "av==18.0.0",
                "pillow-heif==1.9.0", "pillow-jxl-plugin==1.3.8", "packaging==25.0", "resvg-py==0.6.0"], check=True)
(dest/"media-runtime.json").write_text(json.dumps(dict(image=sys.executable,video=sys.executable)),encoding="utf-8")
print("Dependencies ready", flush=True)
subprocess.run([sys.executable, "-I", "-u", "verify.py"], check=True)
print("STAGING PASSED", flush=True)
