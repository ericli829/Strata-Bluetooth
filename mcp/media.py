"""Isolated visual decoder. stdin is a range reader on one already authorized file."""
import base64
import io
import json
from pathlib import Path
import re
import sys
import warnings
from xml.etree import ElementTree

ROOT = Path(__file__).resolve().parent


class MediaError(Exception):
    pass


class Source(io.RawIOBase):
    def __init__(self, size):
        self.size = size
        self.pos = 0

    def readable(self):
        return True

    def seekable(self):
        return True

    def tell(self):
        return self.pos

    def seek(self, offset, whence=0):
        target = (0, self.pos, self.size)[whence] + offset
        if target < 0:
            raise OSError("Invalid offset")
        self.pos = target
        return target

    def readinto(self, b):
        length = min(len(b), self.size-self.pos, 1024*1024)
        if length <= 0:
            return 0
        print(json.dumps([self.pos, length]), flush=True)
        data = sys.stdin.buffer.read(length)
        if len(data) != length:
            raise OSError("File changed")
        b[:length] = data
        self.pos += length
        return length


def image_block(data, mime):
    return dict(type="image", mimeType=mime, data=base64.b64encode(data).decode("ascii"))


def encode(im, edge, budget):
    from PIL import Image
    im.thumbnail((edge, edge), Image.Resampling.LANCZOS)
    if "A" in im.getbands() or "transparency" in im.info:
        rgba = im.convert("RGBA")
        im = Image.new("RGB", rgba.size, "white")
        im.paste(rgba, mask=rgba.getchannel("A"))
    else:
        im = im.convert("RGB")
    im.info.clear()
    output = io.BytesIO()
    im.save(output, "PNG", compress_level=2)
    if output.tell() <= budget:
        return image_block(output.getvalue(), "image/png")
    for quality in (92, 80, 65):
        output = io.BytesIO()
        im.save(output, "JPEG", quality=quality)
        if output.tell() <= budget:
            return image_block(output.getvalue(), "image/jpeg")
    im.thumbnail((900, 900))
    output = io.BytesIO()
    im.save(output, "JPEG", quality=75)
    return image_block(output.getvalue(), "image/jpeg")


def render_svg(data):
    import resvg_py
    if len(data) > 4*1024*1024 or re.search(br"<!DOCTYPE|<!ENTITY", data, re.I):
        raise MediaError("SVG 过大或含外部声明，请导出 PNG。")
    svg = data.decode("utf-8-sig")
    root = ElementTree.fromstring(svg)
    # No paths or external resources, even when expressed with XML entities.
    for node in root.iter():
        if node.tag.split("}")[-1].lower() in {"script", "foreignobject", "image", "feimage"}:
            raise MediaError("SVG 含嵌入图片或活动内容，请先导出 PNG。")
        for key, ref in node.attrib.items():
            if key.split("}")[-1].lower() in {"href", "src"} and not ref.startswith("#"):
                raise MediaError("不加载 SVG 外部资源。")
    if re.search(r"""@import|url\s*\((?!\s*['"]?#)""", svg, re.I):
        raise MediaError("不加载 SVG 外部样式。")
    # Fit by the longer side. resvg prioritizes width when both are supplied.
    view = root.attrib.get("viewBox", "").replace(",", " ").split()
    try:
        if len(view) == 4:
            w, h = map(float, view[2:])
        else:
            w, h = [float(re.match(r"[\d.]+", root.get(k, "1"))[0]) for k in ("width", "height")]
        if not (0 < w <= 1e8 and 0 < h <= 1e8):
            raise MediaError("SVG 尺寸无效。")
    except (TypeError, ValueError):
        w, h = 1, 1
    size = {"width":1536} if w >= h else {"height":1536}
    return resvg_py.svg_to_bytes(svg_string=svg, background="#ffffff", **size)


def picture(source, options):
    from PIL import Image, ImageOps
    import pillow_heif
    import pillow_jxl  # registers the JXL decoder
    pillow_heif.register_heif_opener()
    Image.MAX_IMAGE_PIXELS = 80_000_000
    warnings.simplefilter("error", Image.DecompressionBombWarning)
    if options["size"] > 128*1024*1024:
        raise MediaError("图片超过 128 MiB，请先缩小。")
    data = source.read()
    svg = options["ext"] == ".svg"
    if svg:
        data = render_svg(data)
    # No EPS or other plugins that launch external interpreters.
    formats = ("JPEG","PNG","WEBP","GIF","BMP","AVIF","TIFF","HEIF","JXL","ICO","ICNS",
               "JPEG2000","PSD","TGA","PCX","PPM","QOI","DDS","DIB","XBM","XPM","CUR","MPO")
    with Image.open(io.BytesIO(data), formats=formats) as im:
        kind = "SVG" if svg else im.format
        width, height = im.size
        animated = getattr(im, "is_animated", False)
        orientation = im.getexif().get(274, 1)
        im.load()
        label = f"{kind} {width}×{height}" + ("，仅首帧/第一页" if animated else "")
        if options.get("timestamps") or "frame_count" in options:
            raise MediaError("这是图片，去掉视频参数，使用 path 即可。")
        mime = {"JPEG":"image/jpeg", "PNG":"image/png", "WEBP":"image/webp"}.get(kind)
        if mime and not animated and orientation == 1 and len(data) < 4_000_000 and max(im.size) <= 2560:
            block = image_block(data, mime)
        else:
            block = encode(ImageOps.exif_transpose(im), 2560, 4_000_000)
    return [dict(type="text", text=label+"，已附画面供模型分析，未发送到手机。"), block]


def video(source, options):
    import av
    from PIL import Image
    def deny(*_args):
        raise OSError("No secondary files or URLs")
    with av.open(source, mode="r", io_open=deny, options={
        "protocol_whitelist":"none", "format_whitelist":"mov,mp4,m4a,3gp,3g2,mj2,matroska,webm,avi,flv,mpegts,mpeg,mpegvideo,asf,ogg,m4v,h264,hevc,rm",
        "enable_drefs":"0", "use_absolute_path":"0", "max_pixels":"40000000",
    }) as container:
        streams = [s for s in container.streams.video if not s.disposition & av.stream.Disposition.attached_pic]
        if not streams:
            raise MediaError("未找到视频轨道，音轨不作为视觉输入。")
        stream = streams[0]
        if stream.width * stream.height > 40_000_000:
            raise MediaError("视频分辨率过大，请先缩小。")
        stream.thread_count = 2
        stream.codec_context.options = {"max_pixels":"40000000"}
        base = float(stream.time_base)
        origin = stream.start_time or 0
        duration = stream.duration*base if stream.duration else (container.duration or 0)/av.time_base
        requested = options.get("timestamps")
        if requested and duration > 0 and max(requested) >= duration:
            raise MediaError(f"时间点超出视频范围，请指定 0 到 {duration:.3f} 秒以内的时间。")
        count = options.get("frame_count", 4)
        times = requested or ([(i+0.5)*duration/count for i in range(count)] if duration > 0 else [0])
        frames, actual = [], []
        for target in times:
            if target > 0 or actual:
                try:
                    container.seek(origin+int(target/base), stream=stream, backward=True)
                except av.error.FFmpegError:
                    if requested:
                        raise MediaError("文件无法按时间定位，请先尝试 timestamps=[0]。")
                    if frames:
                        break
                    target = 0
            best, at = None, None
            for frame in container.decode(stream):
                if frame.pts is None:
                    if target == 0:
                        best = frame
                        break
                    continue
                seconds = (frame.pts-origin)*base
                if at is None or abs(seconds-target) < abs(at-target):
                    best, at = frame, seconds
                if seconds >= target:
                    break
            if best is None or (at is not None and at in actual):
                continue
            picture = best.to_image()
            rotation = int(getattr(best,"rotation",0)) % 360
            if rotation in (90,180,270):
                picture = picture.transpose(getattr(Image.Transpose, f"ROTATE_{rotation}"))
            frames.append(encode(picture, 1280, 1_000_000))
            actual.append(at)
        if not frames:
            raise MediaError("指定位置没有可解码的视频帧。请检查文件或更换时间点。")
        stamps = ", ".join(f"{t:.3f}s" if t is not None else "时间未知" for t in actual)
        length = f"{duration:.3f}s" if duration > 0 else "未知"
        text = f"视频时长 {length}，按返回顺序抽取 {len(frames)} 帧，实际位置 {stamps}。仅画面，无音频。不要推断帧间未观察到的动作。"
        return [dict(type="text",text=text), *frames]


if __name__ == "__main__":
    opts = json.loads(sys.argv[1])
    if opts.get("videoSite"):
        sys.path.append(opts["videoSite"])
    else:
        sys.path.insert(0, str(ROOT/"media-packages"))
    try:
        with io.BufferedReader(Source(opts["size"]), buffer_size=256*1024) as src:
            result = (video if opts["video"] else picture)(src, opts)
        msg = {"content":result}
    except MediaError as exc:
        msg = {"error":str(exc)}
    except ImportError as exc:
        msg = {"error":"缺少解码依赖 "+str(exc.name)+"，请检查工具安装。"}
    except Exception as exc:
        msg = {"error":("视频" if opts["video"] else "图片")+"解码失败，文件可能损坏、加密、过大或编码不支持。"+type(exc).__name__}
    print(json.dumps(msg, ensure_ascii=True), flush=True)
