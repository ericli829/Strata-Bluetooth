import {spawn} from 'node:child_process';
import {readFileSync} from 'node:fs';
import {join,extname,isAbsolute} from 'node:path';
import {createInterface} from 'node:readline';
import {validatePath} from '@modelcontextprotocol/server-filesystem/dist/lib.js';
import {openFileForReading} from '@modelcontextprotocol/server-filesystem/dist/pinned-directory.js';

const images=new Set('jpg jpeg jpe jfif png apng webp bmp gif tif tiff avif heic heif hif jxl svg ico icns jp2 j2k jpx jpf psd tga pcx ppm pgm pbm pnm qoi dds dib xbm xpm cur mpo'.split(' '));
const videos=new Set('mp4 mov m4v mkv avi flv wmv asf webm mpg mpeg ts mts m2ts ogv 3gp 3g2 mpegts rm rmvb h264 hevc'.split(' '));
const extension=p=>extname(p).toLowerCase().slice(1);
export function visual(args){
  if(typeof args.path!=='string')return false;
  const ext=extension(args.path);
  return videos.has(ext)||images.has(ext)||'timestamps' in args||'frame_count' in args;
}
export function advertise(tool){
  tool.description='查看电脑图片或视频画面，使用 Windows 绝对路径 path。图片只传 path，自动解码 HEIC、AVIF、GIF、TIFF、SVG、JXL 等为可见图像，动图仅首帧。视频默认均匀抽取 4 帧，指定 timestamps 秒数组（例如 [0,3.5]）或 frame_count，最多 4 帧。根据实际时间和画面回答，无音轨。此工具不向手机发送附件。读文本用 disk__read_text_file。';
  Object.assign(tool.inputSchema.properties,{
    frame_count:{type:'integer',minimum:1,maximum:4,description:'视频均匀抽帧数，默认 4。与 timestamps 二选一。'},
    timestamps:{type:'array',minItems:1,maxItems:4,items:{type:'number',minimum:0},description:'视频指定时间点（秒），例如 [0,3.5,9]，返回最近可解码帧。'}
  });
  // The original schema promises a single binary block. We also return text and sampled frames.
  delete tool.outputSchema;
}
const error=text=>({isError:true,content:[{type:'text',text}]});
const workers=new Map();
export function cancel(id){workers.get(id)?.abort()}
export function shutdown(){for(const ctrl of workers.values())ctrl.abort()}

// Child receives only byte ranges of this already validated and pinned file.
// No caller path, network URL, Python source or shell command is sent to it.
async function decode(file,options,signal){
  const config=JSON.parse(readFileSync(join(import.meta.dirname,'media-runtime.json'),'utf8'));
  const exe=options.video?config.video:config.image;
  if(!isAbsolute(exe))throw Error('runtime');
  if(options.video && config.videoSite)options.videoSite=config.videoSite;
  const proc=spawn(exe,['-I','-B','-X','utf8',join(import.meta.dirname,'media.py'),JSON.stringify(options)],{
    cwd:import.meta.dirname,windowsHide:true,stdio:['pipe','pipe','ignore'],signal,timeout:22000
  });
  let failed=false,complete=false;
  proc.on('error',()=>{failed=true});
  proc.stdin.on('error',()=>{failed=true});
  const lines=createInterface({input:proc.stdout,crlfDelay:Infinity});
  try{
    for await(const line of lines){
      const data=JSON.parse(line);
      if(!Array.isArray(data)){
        complete=true;
        return data.error?error(data.error):data;
      }
      const [offset,length]=data;
      if(!Number.isSafeInteger(offset)||!Number.isSafeInteger(length)||offset<0||length<1||
         length>1048576||offset+length>file.size)throw Error('range');
      const buf=Buffer.alloc(length);
      const {bytesRead}=await file.read(buf,0,length,offset);
      if(bytesRead!==length||failed)throw Error('changed');
      proc.stdin.write(buf);
    }
    return error(signal.aborted?'读取已取消。':'解码器未完成或已超时。请检查工具环境，或减少抽帧数。');
  }finally{
    lines.close();
    proc.stdin.destroy();
    if(!complete && proc.exitCode===null && !proc.killed)proc.kill();
  }
}

export async function readVisual(id,args,roots,guard){
  const {path,timestamps,frame_count}=args;
  if(!isAbsolute(path))return error('请使用 Windows 绝对文件路径。');
  if(Object.keys(args).some(k=>!['path','frame_count','timestamps'].includes(k)) ||
    (timestamps!==undefined && (!Array.isArray(timestamps)||timestamps.length<1||timestamps.length>4||
      timestamps.some(t=>!Number.isFinite(t)||t<0)||frame_count!==undefined)) ||
    (frame_count!==undefined && (!Number.isInteger(frame_count)||frame_count<1||frame_count>4)))
    return error('请传入 path，视频可选 frame_count（1–4）或 timestamps（1–4 个非负秒数），不能同时指定。');
  if(workers.has(id)||workers.size>=3)return error('当前有其他画面正在读取，请稍后重试。');
  const ctrl=new AbortController();
  workers.set(id,ctrl);
  let file;
  try{
    const valid=await validatePath(path,roots,'read');
    guard(valid,{});
    file=await openFileForReading(valid);
    if(!file.size)return error('文件为空。');
    const ext=extension(path);
    return await decode(file,{size:file.size,ext:'.'+ext,video:videos.has(ext),timestamps,frame_count},ctrl.signal);
  }catch{
    return error(!file?'无法访问文件，请检查路径、读取权限和授权范围。':'媒体读取失败，请检查源文件是否改变或工具是否安装完整。');
  }finally{
    workers.delete(id);
    if(file)await file.close().catch(()=>{});
  }
}
