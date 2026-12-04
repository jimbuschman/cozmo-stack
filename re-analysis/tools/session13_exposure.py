# Read-only local packet analysis. Run at repo root; Python Pillow required.
# No sensor-reported exposure exists in RobotState/F2; sent parameters are not acknowledgements.
# For missed markers/faces no measured detection box exists: central ROI is explicitly a proxy.
import json,struct,re,io,csv,bisect,collections,argparse
from pathlib import Path
from PIL import Image
parser=argparse.ArgumentParser(description="Offline VISION-EXPOSURE-1 measurement; no robot or network")
parser.add_argument("bundle_root",type=Path)
parser.add_argument("output",type=Path)
args=parser.parse_args()
root=args.bundle_root
args.output.mkdir(parents=True,exist_ok=True)
hdr=bytes(int(x,16) for x in re.findall(r'0x[0-9A-F]{2}',Path('cozmo-stack/src/Cozmo.Robot/MiniJpeg.cs').read_text(encoding='utf-8').split('byte[] GrayHeader =')[1].split('};')[0]))
colorhdr=bytes(int(x,16) for x in re.findall(r'0x[0-9A-F]{2}',Path('cozmo-stack/src/Cozmo.Robot/MiniJpeg.cs').read_text(encoding='utf-8').split('byte[] ColorHeader =')[1].split('};')[0]))
windows={'20261203-191050-LLM-SESSION':[(39090,39844)],'20261203-193649-LLM-SESSION':[(40540,40645),(47270,47330),(53165,53650)],'20261202-201355-LLM-SESSION':[]}
for name,ranges in windows.items():
 d=root/name
 cmds=[];states=[];frames={};rows=[];qualityCmds=collections.Counter()
 for line in (d/'messages.jsonl').open(encoding='utf-8'):
  if not any(k in line for k in ('"tag":"0x57"','"tag":"0xF0"','"tag":"0xF2"')):continue
  r=json.loads(line);v=bytes.fromhex(r['payloadHex']);at=r['atMs']
  if v[0]==0x57 and r['outbound']:
   gain,exposure,auto=struct.unpack_from('<fHB',v,1);cmds.append((at,gain,exposure,auto));continue
  if v[0]==0xf0:
   stamp=struct.unpack_from('<I',v,1)[0];l,rr,head=struct.unpack_from('<fff',v,33);states.append((stamp,l,rr,head));continue
  ts,id,debug,enc,res,n,idx,status,length=struct.unpack_from('<IIiBbBBhH',v,1)
  if ranges and not any(a<=id<=b for a,b in ranges):continue
  if not ranges and not any(a<=at<=b for a,b in [(20000,100000),(310000,355000),(850000,925000),(1090000,1140000)]):continue
  f=frames.setdefault(id,[ts,at,n,{},cmds[-1] if cmds else None]);f[3][idx]=v[21:21+length];f[0]=ts or f[0]
  if len(f[3])!=n:continue
  data=b''.join(f[3][i] for i in range(n)).rstrip(b'\xff');frames.pop(id)
  if not data:continue
  h=bytearray(colorhdr if data[0] else hdr);h[94:98]=struct.pack('>HH',240,160 if data[0] else 320)
  jpg=bytes(h)+data[1:].replace(b'\xff',b'\xff\x00')+b'\xff\xd9'
  try:im=Image.open(io.BytesIO(jpg)).convert('L')
  except Exception:continue
  if im.width==160:im=im.resize((320,240))
  w,h=im.size;hist=im.histogram();mean=sum(i*c for i,c in enumerate(hist))/(w*h)
  roi=im.crop((w//4,h//4,3*w//4,3*h//4));rh=roi.histogram();rmean=sum(i*c for i,c in enumerate(rh))/(roi.width*roi.height)
  p50=next(i for i in range(256) if sum(hist[:i+1])>=w*h/2)
  rows.append([id,f[0],round(f[1],1),round(mean,2),round(rmean,2),p50,*(f[4] or (None,)*4)])
 states.sort();stamps=[x[0] for x in states]
 for row in rows:
  ix=bisect.bisect_left(stamps,row[1]);ix=min(ix,len(states)-1)
  if ix and abs(stamps[ix-1]-row[1])<abs(stamps[ix]-row[1]):ix-=1
  row.extend(states[ix] if states else (None,)*4)
 with (args.output/(name+'-exposure.csv')).open('w',newline='') as fp:
  wr=csv.writer(fp);wr.writerow(['frame','stamp','arrival_ms','mean','center_subject_proxy_mean','median','cmd_at','gain','exposure','auto','state_stamp','left','right','head']);wr.writerows(rows)
 print(name,'cmds',len(cmds),'last',cmds[-3:],'rows',len(rows),flush=True)
 for a,b in ranges:
  rr=[r for r in rows if a<=r[0]<=b];print(a,b,len(rr),'first',rr[:1],'last',rr[-1:],'min',min(rr,key=lambda r:r[3]) if rr else None,'commands',collections.Counter((r[7],r[8]) for r in rr).most_common(10),flush=True)
