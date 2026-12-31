"""Run with Strata's Python -I tests/media_mcp.py PATH_TO_TOOLKIT. Uses only synthetic files."""
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile

root = Path(sys.argv[1]).resolve()
sys.path.insert(0, str(Path(sys.executable).parent.parent))
from serve import mcp
sys.path.insert(0, str(root/"media-packages"))
from PIL import Image
import pillow_heif
import pillow_jxl

pillow_heif.register_heif_opener()


def make_video(path):
    runtime = json.loads((root/"media-runtime.json").read_text(encoding="utf8"))
    subprocess.run([runtime["video"], "-I", "-B", "-c", """
import sys
sys.path.insert(0,sys.argv[1])
import av
from PIL import Image
with av.open(sys.argv[2], 'w') as out:
    st = out.add_stream('mpeg4', rate=10)
    st.width, st.height, st.pix_fmt = 96, 64, 'yuv420p'
    for color in ['red','lime','blue','white']:
        for i in range(10):
            frame=av.VideoFrame.from_image(Image.new('RGB',(96,64),color))
            for p in st.encode(frame): out.mux(p)
    for p in st.encode(): out.mux(p)
""",runtime.get("videoSite", str(root/"media-packages")),str(path)],check=True,timeout=6)


def test(folder):
    shared = folder/"shared"
    shared.mkdir()
    cache = folder/"cached"
    cfg = dict(command=shutil.which("node"), args=[str(root/"disk-files.mjs"),"--read-only","--confine-roots",str(shared)], cwd=str(folder))
    hub = mcp.hub_from_config({"mcp_servers":{"disk":cfg},"mcp":{"image_results":True, "timeout_s":8,"start_timeout_s":8}})
    hub.media_dir = cache
    name = "disk__read_media_file"

    def read(path, count=1, **args):
        res = hub.call(name, dict(path=str(path),**args))
        if count==0:
            assert not res["ok"] and not res.get("images"), res["text"]
            return
        assert res["ok"] and len(res.get("images",[]))==count,(path.name,res["text"])
        inputs = [b for b in res["model_content"] if b["type"]=="image"]
        assert len(inputs)==count
        colors=[]
        for item in inputs:
            with Image.open(item["source"]) as im:
                assert im.format in {"PNG","JPEG","WEBP"}
                colors.append(im.convert("RGB").getpixel((im.width//2, im.height//2)))
        print("PASS",path.name,res["text"].splitlines()[0],colors,flush=True)
        if count==4 and "--sample" in sys.argv:
            import base64
            sample = [base64.b64encode(Path(item["source"]).read_bytes()).decode() for item in inputs]
            Path(sys.argv[sys.argv.index("--sample")+1]).write_text(json.dumps(sample),encoding="ascii")
        return colors

    try:
        hub.start(wait=True)
        tool = next(t for t in hub.template_tools() if t["name"]==name)
        assert set(tool["parameters"]["properties"])=={"path","timestamps","frame_count"}
        assert "disk__write_file" not in hub.routes()
        text = shared/"hello.txt"
        text.write_text("hello")
        assert "hello" in hub.call("disk__read_text_file",dict(path=str(text)))["text"]
        make_video(shared/"抽帧.mp4")
        colors = read(shared/"抽帧.mp4",4)
        assert [c.index(max(c)) for c in colors[:3]]==[0,1,2] and min(colors[3])>235
        assert read(shared/"抽帧.mp4",2,timestamps=[0,2.3])==[colors[0],colors[2]]
        read(shared/"抽帧.mp4",2,frame_count=2)
        assert read(shared/"抽帧.mp4",2,timestamps=[2.3,0])==[colors[2],colors[0]]
        make_video(shared/"clip.mkv")
        assert read(shared/"clip.mkv",1,timestamps=[1.25])[0][1]>220
        read(shared/"抽帧.mp4",0,frame_count=5)
        read(shared/"抽帧.mp4",0,timestamps=[9])
        read(shared/"抽帧.mp4",0,timestamps=[1],frame_count=2)
        read(shared/"抽帧.mp4",0,timestamps=[-1])
        read(shared/"抽帧.mp4",0,timestamps=[])
        src = Image.new("RGB",(64,64),"red")
        for ext in ("jpg","png","webp","gif","bmp","tiff","avif","heic","jxl","ico","jp2","tga"):
            path = shared/("样本."+ext)
            src.save(path,format="HEIF" if ext=="heic" else None)
            assert read(path)[0][0]>220
        anim = shared/"anim.apng"
        src.save(anim,format="PNG",save_all=True,append_images=[Image.new("RGB",src.size,"blue")],duration=500)
        assert read(anim)[0][0]>220
        vector = shared/"vector.svg"
        vector.write_text('<svg xmlns="http://www.w3.org/2000/svg" width="80" height="40"><rect width="80" height="40" fill="red"/></svg>')
        assert read(vector)[0][0]>220
        vector.write_text('<svg xmlns="http://www.w3.org/2000/svg"><image href="file:///forbidden.png"/></svg>')
        read(vector,0)
        src.save(folder/"outside.png")
        read(folder/"outside.png",0)
        read(shared/"missing.jpg",0)
        (shared/"bad.gif").write_bytes(b"invalid")
        read(shared/"bad.gif",0)
        (shared/"bad.mp4").write_bytes(b"#EXTM3U\nfile:///not-a-video")
        read(shared/"bad.mp4",0)
        print("PASS schema, text, invalid timestamps, file scope, external resources and damaged media")
    finally:
        hub.close()


with tempfile.TemporaryDirectory(prefix="strata-visual-") as temp:
    test(Path(temp))
