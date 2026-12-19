"""Clash Verge Rev Windows adapter. Secrets and backups stay under .local/."""
from checks import require
from pathlib import Path
from concurrent.futures import ThreadPoolExecutor
import argparse,copy,datetime,hashlib,ipaddress,json,os,re,shutil,socket,subprocess,sys,urllib.error,urllib.request,uuid
import yaml
import base64,time
import managed_chain
from safe_yaml import loads as yaml_loads, dumps as yaml_dumps
from performance import timed,stage
from atomic_files import replace_file
from baseline import is_runtime_snapshot_file,verify_incremental_files,default_snapshot,pin_baseline
from routing_checks import audit_ingress,audit_lan_provider,lan_domain,local_network,normalize_lan_cidrs

PROJECT=Path(__file__).resolve().parent.parent
LOCAL=PROJECT/'.local';LOCAL.mkdir(exist_ok=True)
SNAPSHOTS=LOCAL/'snapshots'
GROUP='Claude-Overseas-Pinned'
SOURCES={'domains':'https://raw.githubusercontent.com/Loyalsoldier/clash-rules/release/direct.txt',
 'ips':'https://raw.githubusercontent.com/Loyalsoldier/clash-rules/release/cncidr.txt',
 'privateDomains':'https://raw.githubusercontent.com/Loyalsoldier/clash-rules/release/private.txt',
 'lanCidrs':'https://raw.githubusercontent.com/Loyalsoldier/clash-rules/release/lancidr.txt'}
# Sanity floors for a complete download. Updates separately review changes against
# the applied lists. The upstream CIDR list can shrink when ranges are consolidated.
RULE_SOURCE_MINIMUMS={'domains':10001,'ips':3001,'privateDomains':31,'lanCidrs':1}
RULE_SOURCE_LABELS={'domains':'国内域名','ips':'国内 IP','privateDomains':'私有域名','lanCidrs':'局域网地址'}
FAKE=ipaddress.ip_network('198.18.0.0/15')

def load(path):return yaml_loads(path.read_text(encoding='utf-8-sig'))
def write(path,data):
 path.parent.mkdir(parents=True,exist_ok=True);temp=path.with_name(path.name+'.new')
 temp.write_text(json.dumps(data,ensure_ascii=False,indent=2),encoding='utf-8');replace_file(temp,path)
def snapshot_roots():
 return sorted([p for p in SNAPSHOTS.glob('*') if (p/'manifest.json').is_file()],key=lambda p:p.name,reverse=True)
def migrate_legacy_baseline():
 # A single pre-snapshot baseline from an older version becomes the first snapshot.
 legacy=LOCAL/'baseline'
 if not (legacy/'manifest.json').is_file():return
 SNAPSHOTS.mkdir(exist_ok=True)
 if any(SNAPSHOTS.iterdir()):return
 state=json.loads((legacy/'manifest.json').read_text(encoding='utf-8'))
 digits=''.join(c for c in str(state.get('time','')) if c.isdigit())
 stamp=digits[:8]+'-'+digits[8:14] if len(digits)>=14 else datetime.datetime.now().strftime('%Y%m%d-%H%M%S')
 target=SNAPSHOTS/stamp
 shutil.move(str(legacy),str(target))
 state.setdefault('kind','auto')
 write(target/'manifest.json',state)
def snapshot_kind(path):
 try:return str(json.loads((path/'manifest.json').read_text(encoding='utf-8')).get('kind','auto'))
 except Exception:return 'auto'
def snapshot_dir(create=False):
 # CCN_SNAPSHOT pins the snapshot for the current run; otherwise the automatic
 # pre-first-apply snapshot wins, so a later manual snapshot never becomes the
 # rollback point for a subsequent apply.
 value=os.environ.get('CCN_SNAPSHOT')
 if value:
  path=Path(value)
  if create:path.mkdir(parents=True,exist_ok=True)
  return path
 migrate_legacy_baseline()
 selected=default_snapshot(LOCAL)
 if selected:return selected
 require(create,'No snapshot captured yet; run apply once to create the first snapshot')
 stamp=datetime.datetime.now().strftime('%Y%m%d-%H%M%S')
 path=SNAPSHOTS/stamp
 while path.exists():path=SNAPSHOTS/(stamp+'-'+uuid.uuid4().hex[:4])
 path.mkdir(parents=True)
 return path
def new_snapshot():
 migrate_legacy_baseline()
 stamp=datetime.datetime.now().strftime('%Y%m%d-%H%M%S')
 path=SNAPSHOTS/stamp
 while path.exists():path=SNAPSHOTS/(stamp+'-'+uuid.uuid4().hex[:4])
 path.mkdir(parents=True)
 return path
def root_path(value=None):
 require(os.name=='nt','Bundled system adapter supports Windows only. Read references/windows.md for the supported platform.')
 root=Path(value) if value else Path(os.environ['APPDATA'])/'io.github.clash-verge-rev.clash-verge-rev'
 require((root/'profiles.yaml').is_file() and (root/'clash-verge.yaml').is_file(),'找不到 Clash Verge Rev 的数据目录。')
 return root.resolve()
def safe_file(root,relative):
 path=(root/relative).resolve();require(path.is_relative_to(root.resolve()),'Path escapes client directory');return path
def executables():
 node=os.environ.get('CCN_NODE') or shutil.which('node');require(node,'Install project-local Node.js through 一键网络.cmd; the system PATH is not modified')
 return node,actual_core()
@timed("client.discover")
def discover(root):
 profiles=load(root/'profiles.yaml');rows=[];items=profiles.get('items') or []
 for item in items:
  if item.get('type')!='remote' or not item.get('file'):continue
  source=safe_file(root,'profiles/'+item['file'])
  if not source.is_file():continue
  value=load(source) or {}
  row={'uid':item['uid'],'name':item.get('name'),'nodes':[n['name'] for n in value.get('proxies',[])]}
  if groups:=managed_chain.automatic_front_names(value):row['front_groups']=groups
  rows.append(row)
 for uid,record in managed_chain.records(root,LOCAL).items():
  if any(i.get('uid')==uid and i.get('type')=='local' and i.get('file')==record['file'] for i in items):
   rows.append({'uid':uid,'name':record['name'],'nodes':[record['node']],'chain':managed_chain.selection(record)})
 return {'client':'Clash Verge Rev','root':str(root),'active_uid':profiles.get('current'),'subscriptions':rows}
@timed("client.select")
def select(root,node,subscription=None,profiles=None):
 profiles=profiles if profiles is not None else load(root/'profiles.yaml')
 matches=[]
 for item in profiles.get('items') or []:
  if item.get('type')=='local' and item.get('file'):
   record=managed_chain.registered(root,profiles,item['uid'],LOCAL)
   if record and node==record['node'] and (subscription is None or subscription in (item.get('name'),item['uid'])):matches.append(item)
   continue
  if item.get('type')!='remote' or not item.get('file'):continue
  if subscription is not None and subscription not in (item.get('name'),item.get('uid')):continue
  source=safe_file(root,'profiles/'+item['file'])
  if source.is_file() and any(n['name']==node for n in (load(source) or {}).get('proxies',[])):matches.append(item)
 require(len(matches)==1,'节点不存在或有重名。请指定订阅名称或 UID；不要猜测。')
 return matches[0]

def rule_source_bytes(url):
 # Only the fixed public rule sources may use this download path. Never inherit
 # environment/system proxies or forward controller/subscription credentials.
 require(url in SOURCES.values(),'Unapproved rule source')
 routes=[{}]
 try:
  config=load(root_path()/'clash-verge.yaml') or {}
  if not config.get('authentication'):
   for key in ('mixed-port','port'):
    port=config.get(key)
    if type(port) is int and 0<port<65536:
     route={'https':f'http://127.0.0.1:{port}'}
     if route not in routes:routes.append(route)
 except (OSError,ValueError,KeyError,yaml.YAMLError):pass
 for route in routes:
  for attempt in range(2):
   try:
    opener=urllib.request.build_opener(urllib.request.ProxyHandler(route))
    with opener.open(url,timeout=15) as response:raw=response.read(4_000_001)
   except (OSError,urllib.error.URLError):continue
   require(len(raw)<=4_000_000,'Oversized rule source')
   return raw
 raise RuntimeError('规则下载失败：直连及可用的本机 Clash HTTP 代理均未成功。请检查 Clash 后台服务与 GitHub 访问后重试；未使用旧规则缓存。') from None

REVIEWED_DIRECT_TLDS=frozenset(('alibaba alipay anquan baidu citic cn icbc shouji sina sohu taobao tmall unicom wang weibo xihuan '
 'xn--1qqw23a xn--3bst00m xn--3ds443g xn--55qw42g xn--55qx5d xn--5tzm5g xn--6frz82g xn--6qq986b3xl '
 'xn--8y0a063a xn--9et52u xn--9krt00a xn--czr694b xn--czrs0t xn--czru2d xn--fiq228c5hs xn--fiq64b '
 'xn--fiqs8s xn--fiqz9s xn--fjq720a xn--g2xx48c xn--hxt814e xn--imr513n xn--io0a7i xn--kput3i '
 'xn--nyqy26a xn--otu796d xn--rhqv96g xn--ses554g xn--unup4y xn--vhquv xn--vuq861b xn--xhq521b xn--zfr164b yun').split())

def parse_rule_source(name,raw):
 require(len(raw)<=4_000_000,'Oversized rule source')
 document=yaml_loads(raw.decode('utf-8-sig'))
 require(isinstance(document,dict) and set(document)=={'payload'} and isinstance(document['payload'],list),'Invalid rule payload')
 values=[]
 for value in document['payload']:
  require(isinstance(value,str) and value and value==value.strip(),'Invalid rule item')
  if name in ('domains','privateDomains'):
   bare=value.removeprefix('+.')
   require(len(bare)<=253 and all(re.fullmatch(r'[A-Za-z0-9_](?:[A-Za-z0-9_-]{0,61}[A-Za-z0-9_])?',label) for label in bare.split('.')),'Invalid domain rule')
   if name=='domains':require('.' in bare or bare.lower() in REVIEWED_DIRECT_TLDS,'Overbroad public suffix requires review')
   value=value.lower()
  else:
   network=ipaddress.ip_network(value)
   require(network.prefixlen>0,'Whole-network direct rule rejected')
   if name=='lanCidrs' and network==FAKE:continue
   if network.version==4:require(not network.overlaps(FAKE),'Direct rule overlaps fake-IP pool')
   value=str(network)
  values.append(value)
 return list(dict.fromkeys(values))

def _download_source(name,url):
 with stage('rules.download.'+name.lower()):return rule_source_bytes(url)

def download_raw_rules():
 with ThreadPoolExecutor(max_workers=4) as pool:
  pending={name:pool.submit(_download_source,name,url) for name,url in SOURCES.items()}
  return {name:pending[name].result() for name in SOURCES}

@timed("rules.prepare")
def download_rules(raw_sources=None):
 data={};metadata={}
 raw_sources=download_raw_rules() if raw_sources is None else raw_sources
 require(set(raw_sources)==set(SOURCES),'Incomplete rule source bundle')
 for name,url in SOURCES.items():
  raw=raw_sources[name]
  with stage('rules.parse.'+name.lower()):data[name]=parse_rule_source(name,raw)
  metadata[name]={'url':url,'sha256':hashlib.sha256(raw).hexdigest(),'count':len(data[name])}
 for name,minimum in RULE_SOURCE_MINIMUMS.items():
  count=metadata[name]['count']
  if count<minimum:raise IncompleteRuleSource(f'{RULE_SOURCE_LABELS[name]}来源仅有 {count} 条，低于 {minimum} 条的完整性下限，已停止更新。')
 data['ruleSources']=metadata
 write(LOCAL/'sources-candidate.json',metadata);return data

class IncompleteRuleSource(AssertionError):pass

@timed("rules.prefetch")
def prefetch_rules():
 from config_health import source_digest
 raw=download_raw_rules();data=download_rules(raw)
 token=uuid.uuid4().hex
 record={'created':time.time(),'source_digest':source_digest(),
  'operation_id':os.environ.get('CCN_OPERATION_ID',''),
  'sources':{name:{**data['ruleSources'][name],'raw':base64.b64encode(value).decode('ascii')} for name,value in raw.items()}}
 write(LOCAL/'rule-preparations'/(token+'.json'),record)
 return {'rules_bundle':token}

def consume_rules(token):
 from config_health import source_digest
 require(isinstance(token,str) and re.fullmatch('[a-f0-9]{32}',token),'Invalid rule preparation token')
 path=LOCAL/'rule-preparations'/(token+'.json')
 require(path.resolve().parent==(LOCAL/'rule-preparations').resolve() and not path.is_symlink(),'Invalid rule preparation path')
 try:
  require(path.stat().st_size<=24_000_000,'Oversized rule preparation')
  record=json.loads(path.read_text(encoding='utf-8'))
  require(0<=time.time()-record['created']<=900,'Rule preparation expired; retry configuration')
  require(record['source_digest']==source_digest(),'Generator changed during preparation')
  require(record['operation_id']==os.environ.get('CCN_OPERATION_ID',''),'Rule preparation belongs to another operation')
  require(set(record['sources'])==set(SOURCES),'Incomplete rule preparation')
  raw={}
  for name,url in SOURCES.items():
   entry=record['sources'][name];value=base64.b64decode(entry['raw'],validate=True)
   require(entry['url']==url and hashlib.sha256(value).hexdigest()==entry['sha256'],'Rule preparation integrity failure')
   raw[name]=value
  return download_rules(raw)
 finally:path.unlink(missing_ok=True)

def _http_response_complete(response):
 header,sep,body=response.partition(b'\r\n\r\n')
 if not sep:return False
 lines=header.split(b'\r\n')
 status=lines[0].split()
 code=status[1] if len(status)>1 else b''
 if code in (b'204',b'304') or code.startswith(b'1'):return True
 headers={}
 for line in lines[1:]:
  k,c,v=line.partition(b':')
  if c:headers[k.strip().lower()]=v.strip().lower()
 if b'chunked' in headers.get(b'transfer-encoding',b''):
  pos=0
  while True:
   end=body.find(b'\r\n',pos)
   if end==-1:return False
   size_part=body[pos:end].split(b';',1)[0].strip()
   if not size_part:return False
   try:size=int(size_part,16)
   except ValueError:return False
   pos=end+2
   if size==0:return body.find(b'\r\n',pos)!=-1 or body[pos:]==b''
   if len(body)<pos+size+2:return False
   pos+=size+2
 if b'content-length' in headers:
  try:return len(body)>=int(headers[b'content-length'])
  except ValueError:return False
 return False

def _pipe_request(pipe_path,request,timeout=15.0):
 import ctypes
 from ctypes import wintypes
 class _OVERLAPPED(ctypes.Structure):
  _fields_=[('Internal',ctypes.c_size_t),('InternalHigh',ctypes.c_size_t),
            ('Offset',wintypes.DWORD),('OffsetHigh',wintypes.DWORD),('hEvent',wintypes.HANDLE)]
 k32=ctypes.WinDLL('kernel32',use_last_error=True)
 k32.CreateFileW.argtypes=[wintypes.LPCWSTR,wintypes.DWORD,wintypes.DWORD,ctypes.c_void_p,wintypes.DWORD,wintypes.DWORD,wintypes.HANDLE]
 k32.CreateFileW.restype=wintypes.HANDLE
 k32.WaitNamedPipeW.argtypes=[wintypes.LPCWSTR,wintypes.DWORD]
 k32.WaitNamedPipeW.restype=wintypes.BOOL
 k32.CreateEventW.argtypes=[ctypes.c_void_p,wintypes.BOOL,wintypes.BOOL,wintypes.LPCWSTR]
 k32.CreateEventW.restype=wintypes.HANDLE
 k32.ResetEvent.argtypes=[wintypes.HANDLE];k32.ResetEvent.restype=wintypes.BOOL
 k32.WriteFile.argtypes=[wintypes.HANDLE,ctypes.c_void_p,wintypes.DWORD,ctypes.POINTER(wintypes.DWORD),ctypes.POINTER(_OVERLAPPED)]
 k32.WriteFile.restype=wintypes.BOOL
 k32.ReadFile.argtypes=[wintypes.HANDLE,ctypes.c_void_p,wintypes.DWORD,ctypes.POINTER(wintypes.DWORD),ctypes.POINTER(_OVERLAPPED)]
 k32.ReadFile.restype=wintypes.BOOL
 k32.WaitForSingleObject.argtypes=[wintypes.HANDLE,wintypes.DWORD];k32.WaitForSingleObject.restype=wintypes.DWORD
 k32.GetOverlappedResult.argtypes=[wintypes.HANDLE,ctypes.POINTER(_OVERLAPPED),ctypes.POINTER(wintypes.DWORD),wintypes.BOOL]
 k32.GetOverlappedResult.restype=wintypes.BOOL
 k32.CancelIoEx.argtypes=[wintypes.HANDLE,ctypes.POINTER(_OVERLAPPED)];k32.CancelIoEx.restype=wintypes.BOOL
 k32.CloseHandle.argtypes=[wintypes.HANDLE];k32.CloseHandle.restype=wintypes.BOOL
 INVALID_HANDLE=ctypes.c_void_p(-1).value
 deadline=time.monotonic()+max(0.1,float(timeout))
 handle=INVALID_HANDLE
 while True:
  handle=k32.CreateFileW(pipe_path,0xC0000000,0,None,3,0x40000000,None)
  if handle!=INVALID_HANDLE:break
  err=ctypes.get_last_error()
  rem=int((deadline-time.monotonic())*1000)
  if err==231 and rem>0:
   k32.WaitNamedPipeW(pipe_path,min(500,rem))
   continue
  if err==231:raise TimeoutError('Mihomo control pipe busy')
  raise ctypes.WinError(err)
 event=k32.CreateEventW(None,True,False,None)
 if not event:
  err=ctypes.get_last_error();k32.CloseHandle(handle);raise ctypes.WinError(err)
 def wait_io(ov,transferred,op):
  rem=int((deadline-time.monotonic())*1000)
  if rem<=0:
   k32.CancelIoEx(handle,ctypes.byref(ov));k32.GetOverlappedResult(handle,ctypes.byref(ov),ctypes.byref(transferred),True)
   raise TimeoutError(f'Mihomo control pipe {op} timed out')
  state=k32.WaitForSingleObject(event,rem)
  if state==258:
   k32.CancelIoEx(handle,ctypes.byref(ov));k32.GetOverlappedResult(handle,ctypes.byref(ov),ctypes.byref(transferred),True)
   raise TimeoutError(f'Mihomo control pipe {op} timed out')
  if state!=0:
   k32.CancelIoEx(handle,ctypes.byref(ov));k32.GetOverlappedResult(handle,ctypes.byref(ov),ctypes.byref(transferred),True)
   raise OSError(f'Mihomo control pipe wait failed ({state})')
 try:
  ov=_OVERLAPPED(hEvent=event)
  offset=0
  while offset<len(request):
   chunk=request[offset:]
   k32.ResetEvent(event);ov.Offset=0;ov.OffsetHigh=0
   written=wintypes.DWORD(0)
   if not k32.WriteFile(handle,chunk,len(chunk),ctypes.byref(written),ctypes.byref(ov)):
    err=ctypes.get_last_error()
    if err!=997:raise ctypes.WinError(err)
    wait_io(ov,written,'write')
    if not k32.GetOverlappedResult(handle,ctypes.byref(ov),ctypes.byref(written),False):
     raise ctypes.WinError(ctypes.get_last_error())
   if written.value==0:raise OSError('Mihomo control pipe write returned 0 bytes')
   offset+=written.value
  response=b''
  buf=ctypes.create_string_buffer(65536)
  while not _http_response_complete(response):
   k32.ResetEvent(event);ov.Offset=0;ov.OffsetHigh=0
   read_bytes=wintypes.DWORD(0)
   if not k32.ReadFile(handle,buf,65536,ctypes.byref(read_bytes),ctypes.byref(ov)):
    err=ctypes.get_last_error()
    if err==109:break
    if err==234:
     response+=buf.raw[:read_bytes.value];continue
    if err!=997:raise ctypes.WinError(err)
    wait_io(ov,read_bytes,'read')
    if not k32.GetOverlappedResult(handle,ctypes.byref(ov),ctypes.byref(read_bytes),False):
     err2=ctypes.get_last_error()
     if err2==109:break
     if err2!=234:raise ctypes.WinError(err2)
   if read_bytes.value==0:break
   response+=buf.raw[:read_bytes.value]
  return response
 finally:
  k32.CloseHandle(event);k32.CloseHandle(handle)

def api(root,method,path,body=None,timeout=15.0):
 config=load(root/'clash-verge.yaml');pipes=[n for n in os.listdir('//./pipe/') if n.startswith('verge-mihomo-')]
 require(len(pipes)==1,'Cannot identify a unique Mihomo control pipe')
 payload=b'' if body is None else json.dumps(body).encode()
 request=(f'{method} {path} HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\nAuthorization: Bearer {config.get("secret","")}\r\nContent-Type: application/json\r\nContent-Length: {len(payload)}\r\n\r\n').encode()+payload
 response=_pipe_request('\\\\.\\pipe\\'+pipes[0],request,timeout=timeout)
 header,_,value=response.partition(b'\r\n\r\n')
 # A controller that is still starting accepts the pipe and can close it before
 # writing a status line. That must stay a retryable failure, not an IndexError.
 status=header.split(b'\r\n')[0].split()
 require(len(status)>1 and status[1].startswith(b'2'),'Mihomo API request failed; response withheld to protect credentials')
 if b'chunked' in header.lower():
  decoded=b''
  while value:
   size,_,value=value.partition(b'\r\n');size=int(size,16)
   if not size:break
   decoded+=value[:size];value=value[size+2:]
  value=decoded
 return json.loads(value) if value else None
def preserve_bypass_settings(candidate,effective):
 # Verge adds these client settings after running the profile script.
 for key in ('unified-delay','external-controller-cors'):
  if key in effective:candidate[key]=copy.deepcopy(effective[key])
 if 'mtu' in effective.get('tun',{}) and isinstance(candidate.get('tun'),dict):
  candidate['tun']['mtu']=effective['tun']['mtu']

@timed("config.build")
def build(root,item,node,data=None,*,runtime=None,profiles=None,original=None,temp_direct=...):
 bypass_update=temp_direct is not ...
 original=original if original is not None else load(safe_file(root,'profiles/'+item['file']));config=copy.deepcopy(original)
 effective=load(root/'clash-verge.yaml')
 for key in ('mixed-port','port','socks-port','allow-lan','log-level','external-controller','external-controller-pipe','secret','find-process-mode','profile'):
  if key in effective:config[key]=copy.deepcopy(effective[key])
 data=copy.deepcopy(data or download_rules());data.update(json.loads((PROJECT/'assets/claude-policy.json').read_text(encoding='utf-8')))
 if temp_direct is ...:
  import direct_bypass
  temp_direct=direct_bypass.active_temp_direct(LOCAL)
 if temp_direct:
  data['tempDirect']=copy.deepcopy(temp_direct)
 else:
  data.pop('tempDirect',None)
 if original.get('x-portable-chain'):
  data['chainNodeDns']=original['dns'].get('proxy-server-nameserver-policy',{})
  data['chainPin']={'node':node,'front':None if original['x-portable-chain'].get('direct') else managed_chain.FRONT}
  if original['x-portable-chain'].get('front_group'):
   data['chainPin']['frontGroup']=next(g for g in original['proxy-groups'] if g['name']==managed_chain.FRONT)
 static_exit=bool(original.get('x-portable-chain',{}).get('static_exit'))
 if static_exit:
  endpoint=next(n for n in original['proxies'] if n['name']==node)
  data['chainPin']['staticExit']={**{key:endpoint[key] for key in ('type','server','port')},'tls':bool(endpoint.get('tls'))}
 lan_audit=[]
 data['lanSourceCidrs']=list(data['lanCidrs'])
 data['lanCidrs']=normalize_lan_cidrs(data['lanCidrs'],lan_audit)
 for domain in data['privateDomains']:lan_domain(domain,data)
 data['lan']=['IP-CIDR,127.0.0.0/8,DIRECT,no-resolve','IP-CIDR,10.0.0.0/8,DIRECT,no-resolve',
  'IP-CIDR,172.16.0.0/12,DIRECT,no-resolve','IP-CIDR,192.168.0.0/16,DIRECT,no-resolve',
  'IP-CIDR,169.254.0.0/16,DIRECT,no-resolve','IP-CIDR,100.64.0.0/10,DIRECT,no-resolve']
 # Keep original explicit LAN rules; remove only benchmark/fake-IP destination ranges.
 for rule in original.get('rules',[]):
  fields=rule.split(',')
  if len(fields)<3 or fields[2]!='DIRECT':continue
  if fields[0] in ('IP-CIDR','IP-CIDR6'):
   if len(fields) not in (3,4) or (len(fields)==4 and fields[3]!='no-resolve'):continue
   network=ipaddress.ip_network(fields[1],strict=False)
   if network.version==4 and network.overlaps(FAKE):continue
   if local_network(network):data['lan'].append(rule)
  elif fields[0] in ('DOMAIN','DOMAIN-SUFFIX') and (fields[1] in ('localhost','lan','local','internal') or fields[1].endswith(('.lan','.local','.internal'))):data['lan'].append(rule)
 selected=next(n for n in original.get('proxies',[]) if n['name']==node)
 try:
  address=ipaddress.ip_address(selected['server'])
  if address.version==4 and not static_exit and not selected.get('dialer-proxy'):data['lan'].insert(0,f'IP-CIDR,{address}/32,DIRECT,no-resolve')
 except ValueError:pass
 # Preserve the selected subscription's cached classical LAN provider rules, not another subscription's.
 data['lanProviderOverrides']={}
 for rule in original.get('rules',[]):
  fields=rule.split(',')
  if len(fields)<3 or fields[0]!='RULE-SET' or fields[2]!='DIRECT' or not re.search('private|localarea|lancidr|lan$',fields[1],re.I):continue
  name=fields[1];provider=original.get('rule-providers',{}).get(name,{})
  payload=provider.get('payload')
  if payload is None and provider.get('path'):
   cache=safe_file(root,provider['path'])
   if cache.exists():payload=(load(cache) or {}).get('payload')
  require(payload is not None,'Original LAN provider cache missing; inspect it before proceeding')
  require(provider.get('behavior') in ('classical','domain','ipcidr'),'Unsupported LAN provider format')
  cleaned=[]
  for value in payload:
   parts=value.split(',');cidr=parts[1] if parts[0]=='IP-CIDR' else value if provider['behavior']=='ipcidr' and ':' not in value else None
   if cidr:
    network=ipaddress.ip_network(cidr,strict=False)
    if network.overlaps(FAKE):continue
   cleaned.append(value)
  data['lanProviderOverrides'][name]=audit_lan_provider({'type':'inline','behavior':provider['behavior'],'payload':cleaned},data,lan_audit)
  data['lan'].append(rule)
 data['lan']=list(dict.fromkeys(data['lan']))
 write(LOCAL/'lan-audit.json',{'source_profiles_changed':False,'changes':lan_audit})
 scriptid=(item.get('option') or {}).get('script')
 entry=next((x for x in (profiles if profiles is not None else load(root/'profiles.yaml'))['items'] if x['uid']==scriptid),None)
 previous=safe_file(root,'profiles/'+entry['file']).read_text(encoding='utf-8') if entry else 'function main(config) { return config; }'
 # Do not nest this project's wrapper on repeated applications.
 if '// PORTABLE-CLAUDE-NETWORK-V1' in previous:previous,_=strip_project_wrapper(previous)
 secure=(PROJECT/'assets/secure-main.js').read_text(encoding='utf-8')
 secure=secure.replace("  delete config['prepend-rules'];", "  Object.assign(config['rule-providers'],data.lanProviderOverrides);\n  delete config['prepend-rules'];")
 wrapper=previous+'\n// PORTABLE-CLAUDE-NETWORK-V1\n'+secure+'\n;(()=>{ const before=main; const data='+json.dumps(data,ensure_ascii=False,separators=(',',':'))+'; main=function(config){return secureMain(before(config),data,'+json.dumps(node)+','+json.dumps(GROUP)+');};})();\n'
 path=LOCAL/'candidate.js';path.write_text(wrapper,encoding='utf-8');nodebin,core=runtime if runtime is not None else executables()
 runner="const fs=require('fs'),vm=require('vm');vm.runInThisContext(fs.readFileSync(process.argv[1],'utf8'));let s='';process.stdin.on('data',d=>s+=d);process.stdin.on('end',()=>process.stdout.write(JSON.stringify(main(JSON.parse(s)))));"
 with stage('config.enhancement'):
  result=subprocess.run([nodebin,'-e',runner,str(path)],input=json.dumps(config),capture_output=True,text=True,encoding='utf-8',timeout=30)
  require(result.returncode==0,'Existing or generated enhancement script failed; no changes published')
 candidate=json.loads(result.stdout)
 if bypass_update:preserve_bypass_settings(candidate,effective)
 validate(candidate,original,node)
 text=yaml_dumps(candidate,allow_unicode=True,sort_keys=False);check=LOCAL/'candidate.yaml';check.write_text(text,encoding='utf-8')
 require(all((root/name).is_file() for name in ('geosite.dat','geoip.dat')),'缺少本机 geosite.dat 或 geoip.dat；请先在 Clash 中准备规则库，未发布配置')
 with stage('config.core_validation'):
  result=subprocess.run([core,'-t','-d',str(root),'-f',str(check)],capture_output=True,timeout=45)
  # Keep native diagnostics local: they may include subscription or node details.
  (LOCAL/'candidate-validation.stdout.log').write_bytes(result.stdout)
  (LOCAL/'candidate-validation.stderr.log').write_bytes(result.stderr)
  require(result.returncode==0,'Mihomo validation failed; see .local/candidate-validation.stdout.log and .local/candidate-validation.stderr.log')
 return wrapper,text,candidate,entry
def validate(config,original,node):
 managed_chain.audit(config,original)
 require(config['proxies']==original['proxies'],'Node definitions changed')
 require(config.get('mode')=='rule','Only rule mode is allowed; direct/global mode rejected')
 require(config.get('geodata-mode') is True,'Overseas geosite requires geodata mode')
 require(config['rules'].index('GEOSITE,geolocation-!cn,'+GROUP)<config['rules'].index('RULE-SET,strict-cn-domain,DIRECT'),'Foreign exclusion must precede CN rules')
 require(config['dns']['nameserver-policy'].get('geosite:geolocation-!cn')==config['dns']['nameserver'],'Foreign DNS must use pinned overseas resolvers')
 require(config.get('find-process-mode')=='strict','Process matching must use strict mode')
 audit_ingress(config,GROUP)
 require(set(config.get('proxy-providers',{}))==set(original.get('proxy-providers',{})),'Subscription provider removed')
 for name,provider in original.get('proxy-providers',{}).items():
  require({k:v for k,v in provider.items() if k!='proxy'}=={k:v for k,v in config['proxy-providers'][name].items() if k!='proxy'},'Subscription provider changed unexpectedly')
 group=next(g for g in config['proxy-groups'] if g['name']==GROUP)
 require(group['proxies']==[node] and not group.get('use') and not group.get('include-all') and group['type']=='select','配置检查未通过，请查看本地记录。')
 require(config['rules'][-1]=='MATCH,'+GROUP,'配置检查未通过，请查看本地记录。')
 require(sum(r.startswith('MATCH,') for r in config['rules'])==1,'配置检查未通过，请查看本地记录。')
 require(config['rules'].index('DOMAIN-SUFFIX,claude.ai,'+GROUP)<config['rules'].index('RULE-SET,strict-cn-domain,DIRECT'),'配置检查未通过，请查看本地记录。')
 require(config['tun']['enable'] and config['tun']['strict-route'] and not config['ipv6'] and not config['dns']['ipv6'],'配置检查未通过，请查看本地记录。')
 require(config['tun'].get('auto-route') and config['tun'].get('auto-detect-interface'),'TUN auto-route/auto-detect-interface disabled')
 require(config['dns']['enhanced-mode']=='fake-ip' and not config['dns'].get('fallback'),'配置检查未通过，请查看本地记录。')
 require(set(config['tun']['dns-hijack'])=={'any:53','tcp://any:53'},'配置检查未通过，请查看本地记录。')
 for host in ('anthropic.com','claude.ai','claude.com','clau.de','claudeusercontent.com','claudemcpclient.com','claudemcpcontent.com'):
  require(config['rules'].index('DOMAIN-SUFFIX,'+host+','+GROUP)<config['rules'].index('RULE-SET,strict-cn-domain,DIRECT'),'配置检查未通过，请查看本地记录。')
 policy=json.loads((PROJECT/'assets/claude-policy.json').read_text(encoding='utf-8'))
 protected=['PROCESS-NAME,'+process+','+GROUP for process in policy['claudeProcesses']]
 protected+=['IP-CIDR,'+cidr+','+GROUP+',no-resolve' for cidr in policy['claudeIpv4']]
 protected+=['DOMAIN-SUFFIX,'+host+','+GROUP for host in policy['claude']+policy['extraSuffix']]
 protected+=['DOMAIN,'+host+','+GROUP for host in policy['extraExact']]
 protected+=['DOMAIN,servd-anthropic-website.b-cdn.net,'+GROUP,'DOMAIN,challenges.cloudflare.com,'+GROUP]
 positions=[config['rules'].index(rule) for rule in protected]
 require(config['rules'].index('IP-CIDR6,::/0,REJECT,no-resolve')<min(positions),
         'IPv6 block must precede protected routes')
 end=max(positions)
 selected=next(p for p in original['proxies'] if p['name']==node)
 try:server=ipaddress.ip_address(selected['server'])
 except ValueError:server=None
 for rule in config['rules'][:end+1]:
  parts=rule.split(',')
  if len(parts)<3 or parts[2]!='DIRECT':continue
  require(len(parts) in (3,4) and (len(parts)==3 or parts[3]=='no-resolve'),'Unknown early DIRECT rule')
  if parts[0]=='RULE-SET':
   provider=config['rule-providers'][parts[1]]
   require(audit_lan_provider(provider,policy)==provider,'LAN provider contains non-LAN ranges; normalize before publishing')
  elif parts[0] in ('DOMAIN','DOMAIN-SUFFIX'):lan_domain(parts[1],policy)
  elif parts[0] in ('IP-CIDR','IP-CIDR6'):
   network=ipaddress.ip_network(parts[1],strict=False)
   node_exception=bool(not original.get('x-portable-chain',{}).get('static_exit') and not selected.get('dialer-proxy') and server and server.version==4 and network==ipaddress.ip_network(str(server)+'/32'))
   require(local_network(network) or node_exception,'Public address in early LAN DIRECT rules')
  else:raise AssertionError('Unknown early DIRECT rule; review required')
 # Audit any local temporary direct rules placed strictly between Claude protection
 # and GEOSITE,geolocation-!cn.
 foreign_index=config['rules'].index('GEOSITE,geolocation-!cn,'+GROUP)
 require(end<foreign_index,'Protected routes must precede overseas geosite')
 if foreign_index>end+1:
  import direct_bypass
  bypass_policy=direct_bypass._claude_policy()
  for rule in config['rules'][end+1:foreign_index]:
   if rule=='AND,((NETWORK,udp),(GEOSITE,geolocation-!cn)),REJECT' and config.get('find-process-mode')=='strict' and original.get('x-portable-chain',{}).get('static_exit'):continue
   direct_bypass.validate_temp_direct_rule(rule,policy=bypass_policy)
 for server in config['dns']['nameserver']:
  require('#'+GROUP in server,'Foreign DNS bypasses pinned group')
 direct_providers={r.split(',')[1] for r in config['rules'] if r.startswith('RULE-SET,') and r.split(',')[2]=='DIRECT'}
 for name in direct_providers:
  provider=config['rule-providers'][name]
  for value in provider.get('payload',[]):
   parts=value.split(',');cidr=parts[1] if parts[0]=='IP-CIDR' else value if provider.get('behavior')=='ipcidr' and ':' not in value else None
   if cidr:require(not ipaddress.ip_network(cidr,strict=False).overlaps(FAKE),'DIRECT provider overlaps fake-IP pool')
 def filtered(server):
  # Special resolvers ("system", "dhcp://...") cannot carry query flags; the type
  # filter only applies to real resolver URLs.
  if not re.match(r'(?i)^(?:https?|tls|quic|h3)://',server):return True
  return 'disable-qtype-64=true' in server and 'disable-qtype-65=true' in server
 for key in ('nameserver','default-nameserver','direct-nameserver','proxy-server-nameserver'):
  require(all(filtered(v) for v in config['dns'].get(key,[])),'DNS server path bypasses type filter')
 for value in config['dns'].get('nameserver-policy',{}).values():
  values=value if isinstance(value,list) else [value]
  require(all(filtered(v) for v in values),'DNS policy path bypasses type filter')
 for value in config['dns'].get('proxy-server-nameserver-policy',{}).values():
  values=value if isinstance(value,list) else [value]
  require(all(filtered(v) for v in values),'Node DNS policy path bypasses type filter')
def already_configured(root):
 for candidate in (root/'profiles').glob('*'):
  if candidate.suffix not in ('.js','.yaml','.yml'):continue
  try:
   if 'PORTABLE-CLAUDE-NETWORK-V1' in candidate.read_text(encoding='utf-8',errors='ignore'):return True
  except OSError:pass
 return False
@timed("snapshot.backup")
def backup(root,path=None,allow_configured=False):
 path=path or snapshot_dir(create=True);manifest=path/'manifest.json'
 if manifest.exists():
  state=json.loads(manifest.read_text(encoding='utf-8'));require(state['computer']==socket.gethostname(),'Backup belongs to another computer')
  require(state.get('user_sid')==user_sid(),'Backup belongs to another Windows user')
  require(Path(state['client_root']).resolve()==root.resolve(),'Existing baseline is for a different client data directory')
  for name,digest in state['sha256'].items():require(hashlib.sha256(((path/'client'/name) if (path/'client'/name).exists() else path/name).read_bytes()).hexdigest()==digest,'Backup integrity failure')
  for name,digest in state.get('extra_sha256',{}).items():
   if is_runtime_snapshot_file(name):continue
   require(hashlib.sha256((path/name).read_bytes()).hexdigest()==digest,'System backup integrity failure')
  verify_incremental_files(path,state)
  return
 if not allow_configured:
  require(not already_configured(root),'Client already carries this project enhancement. Capture the baseline before the first apply instead of snapshotting an already-configured state.')
 # A running Clash holds its instance lock open, including for administrators.
 # Exclude the same runtime-only files that restore deliberately never replays.
 def ignore_runtime(directory,names):
  relative=Path(directory).relative_to(root)
  return [name for name in names if is_volatile(relative/name)]
 path.mkdir(parents=True,exist_ok=True);shutil.copytree(root,path/'client',dirs_exist_ok=True,ignore=ignore_runtime)
 write(manifest,{'computer':socket.gethostname(),'user_sid':user_sid(),'client_root':str(root),'time':datetime.datetime.now().astimezone().isoformat(),
  'kind':'auto','coverage':{},'sha256':{str(p.relative_to(path/'client')):hashlib.sha256(p.read_bytes()).hexdigest() for p in (path/'client').rglob('*') if p.is_file()}})
def user_sid():
 value=subprocess.check_output(['whoami','/user','/fo','csv','/nh'],text=True)
 return re.search(r'S-1-\d+(?:-\d+)+',value).group(0)
@timed("snapshot.seal")
def seal():
 path=snapshot_dir();manifest=path/'manifest.json';state=json.loads(manifest.read_text(encoding='utf-8'))
 backup(Path(state['client_root']),path);extras=state.setdefault('extra_sha256',{})
 for file in path.iterdir():
  if not file.is_file() or file==manifest:continue
  if is_runtime_snapshot_file(file.name):
   extras.pop(file.name,None);continue
  digest=hashlib.sha256(file.read_bytes()).hexdigest()
  require(file.name not in extras or extras[file.name]==digest,'Previously sealed system snapshot changed')
  extras[file.name]=digest
 write(manifest,state);return {'system_backup_sealed':True}
def preparation_inputs(root,item,profiles):
 names=['profiles.yaml','clash-verge.yaml','profiles/'+item['file']]
 scriptid=(item.get('option') or {}).get('script')
 entry=next((x for x in profiles['items'] if x['uid']==scriptid),None)
 if entry:names.append('profiles/'+entry['file'])
 original=load(safe_file(root,'profiles/'+item['file'])) or {}
 for rule in original.get('rules',[]):
  fields=rule.split(',')
  if len(fields)<3 or fields[0]!='RULE-SET' or fields[2]!='DIRECT' or not re.search('private|localarea|lancidr|lan$',fields[1],re.I):continue
  provider=original.get('rule-providers',{}).get(fields[1],{})
  if provider.get('payload') is None and provider.get('path'):names.append(provider['path'])
 return {name:hashlib.sha256(safe_file(root,name).read_bytes()).hexdigest() for name in dict.fromkeys(names)}

def assert_preparation_inputs(root,inputs):
 require(all(hashlib.sha256(safe_file(root,name).read_bytes()).hexdigest()==digest for name,digest in inputs.items()),
         'Client configuration changed during preparation; retry without publishing')

def setup_record(root,profiles,request,node,subscription):
 record=managed_chain.resolve(root,profiles,request,LOCAL)
 if record.get('gist_import'):
  if request.get('replace_uid'):
   require(node==record['node'] and subscription==record['uid'],'Gist import selection changed')
  else:
   require(node==record['node'] and not subscription,'Gist import selection changed')
  return record
 anchor=managed_chain.anchor(record)
 if anchor is None:
  require(node==record['node'] and not subscription,'Single static proxy selection changed')
 elif record.get('front_group') and 'static_exit' in record:
  require((subscription,node)==anchor,'Chain source selection changed')
 else:
  item=select(root,node,subscription or None,profiles)
  require((item['uid'],node)==anchor,'Chain source selection changed')
 return record

@timed("client.prepare")
def prepare(root,node,subscription,region,rules_bundle=None,chain_spec=None):
 data=consume_rules(rules_bundle) if rules_bundle else None
 index_bytes=(root/'profiles.yaml').read_bytes();profiles=yaml_loads(index_bytes)
 if profiles.get('items') is None:profiles['items']=[]
 if chain_spec is not None:
  record=setup_record(root,profiles,chain_spec,node,subscription)
  item=next((i for i in profiles['items'] if i['uid']==record['uid']),None)
  if item is not None and not record.get('gist_import'):record=managed_chain.registered(root,profiles,item['uid'],LOCAL)
 else:
  item=select(root,node,subscription,profiles)
  record=managed_chain.registered(root,profiles,item['uid'],LOCAL) if item.get('type')=='local' else None
 inputs=preparation_inputs(root,item,profiles) if item is not None else {
  'clash-verge.yaml':hashlib.sha256((root/'clash-verge.yaml').read_bytes()).hexdigest()}
 original=None
 if record:
  managed_chain.check_source(root,record)
  anchor=managed_chain.anchor(record)
  if anchor:
   source_item=next(i for i in profiles['items'] if i['uid']==anchor[0])
   inputs.update(preparation_inputs(root,source_item,profiles))
  for name in managed_chain.input_files(record):inputs[name]=hashlib.sha256(safe_file(root,name).read_bytes()).hexdigest()
  original=managed_chain.source(root,profiles,record);node=record['node']
  item=item or {'uid':record['uid'],'type':'local','name':record['name'],'file':record['file'],'option':{}}
 inputs['profiles.yaml']=hashlib.sha256(index_bytes).hexdigest()
 runtime=executables()
 path=snapshot_dir(create=True);backup(root,path)
 if record:wrapper,text,candidate,entry=build(root,item,node,data,runtime=runtime,profiles=profiles,original=original)
 else:wrapper,text,candidate,entry=build(root,item,node,data,runtime=runtime,profiles=profiles)
 assert_preparation_inputs(root,inputs)
 pin_baseline(LOCAL,default_snapshot(LOCAL) or path)
 # Never overwrite an existing user script. Reuse only our own generated wrapper.
 owned=entry and str(entry['uid']).startswith('PortableClaude') and 'PORTABLE-CLAUDE-NETWORK-V1' in safe_file(root,'profiles/'+entry['file']).read_text(encoding='utf-8')
 uid=entry['uid'] if owned else 'PortableClaude'+uuid.uuid4().hex[:12]
 file=entry['file'] if owned else uid+'.js'
 from config_health import source_digest
 plan={'source_digest':source_digest(),'input_sha256':inputs,'root':str(root),'node':node,'subscription_uid':item['uid'],'script_uid':uid,'script_file':file,
  'script_existed':bool(owned),'region':region,'core_program':runtime[1],'snapshot':str(path),'generated_files':['profiles/'+file]}
 if record:
  source_text=yaml_dumps(original,allow_unicode=True,sort_keys=False)
  (LOCAL/'managed-chain-source.yaml').write_bytes(source_text.encode('utf-8'))
  plan['chain']=managed_chain.refreshed(record,source_text,root,profiles)
  plan['chain_profile_entry']=item
 pending_gist=LOCAL/'managed-chain-gist-source.json'
 if chain_spec and chain_spec.get('gist_import') and chain_spec.get('gist_url'):
  write(pending_gist,{'uid':record['uid'],'url':chain_spec['gist_url'],'gist_hint':chain_spec.get('gist_hint','')})
 else:
  pending_gist.unlink(missing_ok=True)
 if (LOCAL/'plan.json').exists():
  earlier=json.loads((LOCAL/'plan.json').read_text(encoding='utf-8'))
  require(Path(earlier['root']).resolve()==root.resolve(),'Previous plan targets another client directory')
  plan['generated_files']=list(dict.fromkeys(earlier.get('generated_files',[])+plan['generated_files']))
 write(LOCAL/'plan.json',plan);write(LOCAL/'settings.json',{'node':node,'subscription':item['uid'],'region':region})
 return {'prepared':True,'node':node,'snapshot':str(path),'rule_count':len(candidate['rules'])}
def is_file_safe(path):
 try:return path.is_file()
 except OSError:return False
@timed("client.core_discovery")
def actual_core():
 command="Get-CimInstance Win32_Process | Where-Object {$_.Name -eq 'verge-mihomo.exe'} | Select-Object -ExpandProperty ExecutablePath"
 try:
  result=subprocess.check_output(['powershell.exe','-NoProfile','-Command',command],text=True,stderr=subprocess.DEVNULL).strip().splitlines()
 except OSError:
  result=[]
 result=sorted(set(line.strip() for line in result if line.strip()))
 if len(result)==1 and Path(result[0]).is_file():return result[0]
 # Fallback for an unelevated or sandboxed caller: the core runs as SYSTEM, so
 # its image path cannot be queried. Accept only a single unambiguous install.
 # The elevated apply re-runs this function and overwrites the unverified value.
 candidates=[p for p in (Path(os.environ.get('PROGRAMFILES',r'C:\Program Files'))/'Clash Verge/verge-mihomo.exe',
             Path(os.environ.get('PROGRAMDATA',r'C:\ProgramData'))/'clash-verge-service/cores/verge-mihomo.exe') if is_file_safe(p)]
 require(len(candidates)==1,'Cannot identify unique actual core executable for firewall rule')
 print('core path not verifiable without elevation; using single install: '+str(candidates[0]),file=sys.stderr)
 return str(candidates[0])
@timed("client.publish")
def apply_client():
 plan=json.loads((LOCAL/'plan.json').read_text(encoding='utf-8'));root=root_path(plan['root']);backup(root,Path(plan['snapshot']) if plan.get('snapshot') else None)
 if plan.get('input_sha256'):
  from config_health import source_digest
  require(plan['source_digest']==source_digest(),'Generator changed after preparation; retry without publishing')
  assert_preparation_inputs(root,plan['input_sha256'])
 text=(LOCAL/'candidate.yaml').read_text(encoding='utf-8');current=(root/'clash-verge.yaml').read_text(encoding='utf-8')
 profiles=load(root/'profiles.yaml')
 if profiles.get('items') is None:profiles['items']=[]
 item=next((x for x in profiles['items'] if x['uid']==plan['subscription_uid']),None)
 if item is None and plan.get('chain'):
  item=copy.deepcopy(plan['chain_profile_entry']);profiles['items'].append(item)
 elif item is not None and plan.get('chain') and item.get('name')!=plan['chain'].get('name'):
  item['name']=plan['chain']['name']
 require(item is not None,'Selected subscription disappeared before apply')
 journal_path=(Path(plan['snapshot']) if plan.get('snapshot') else snapshot_dir())/'client-changes.json'
 journal=json.loads(journal_path.read_text(encoding='utf-8-sig')) if journal_path.exists() else {'subscriptions':{}}
 option=item.get('option') or {}
 record=journal['subscriptions'].setdefault(item['uid'],{'had_option':'option' in item and item['option'] is not None,'had_script':'script' in option,
                 'script':option.get('script'),'applied_scripts':[]})
 if plan['script_uid'] not in record['applied_scripts']:record['applied_scripts'].append(plan['script_uid'])
 write(journal_path,journal) # Commit recovery metadata before changing any association.
 if not plan['script_existed']:profiles['items'].append({'uid':plan['script_uid'],'type':'script','file':plan['script_file'],'desc':'Portable Claude network enhancement','updated':int(__import__('time').time())})
 if not isinstance(item.get('option'),dict):item['option']={}
 item['option']['script']=plan['script_uid'];profiles['current']=item['uid']
 if plan.get('chain'):managed_chain.sync_traffic(profiles,plan['chain'])
 targets={root/'profiles.yaml':yaml_dumps(profiles,allow_unicode=True,sort_keys=False),
  safe_file(root,'profiles/'+plan['script_file']):(LOCAL/'candidate.js').read_text(encoding='utf-8'),root/'clash-verge.yaml':text}
 chain_target=None
 if plan.get('chain'):
  chain_target=safe_file(root,'profiles/'+plan['chain']['file'])
  targets[chain_target]=(LOCAL/'managed-chain-source.yaml').read_text(encoding='utf-8')
  live_uids={x.get('uid') for x in profiles['items']}
  registry={k:v for k,v in managed_chain.records(root,LOCAL).items() if k in live_uids}
  registry[plan['subscription_uid']]=plan['chain']
  targets[LOCAL/managed_chain.REGISTRY]=json.dumps(registry,ensure_ascii=False,indent=2)
  pending_gist=LOCAL/'managed-chain-gist-source.json'
  if plan['chain'].get('gist_import') and pending_gist.is_file():
   import gist_import
   source_info=json.loads(pending_gist.read_text(encoding='utf-8'))
   require(source_info.get('uid')==plan['subscription_uid'],'Pending Gist import source mismatch')
   updated_sources=gist_import.updated_saved_sources(LOCAL,plan['subscription_uid'],source_info['url'],source_info.get('gist_hint',''),live_uids=live_uids)
   targets[LOCAL/gist_import.SOURCES_FILE]=json.dumps(updated_sources,ensure_ascii=False,indent=2)
  elif (LOCAL/'gist-import-sources.json').is_file():
   import gist_import
   existing_sources=gist_import.load_saved_sources(LOCAL)
   pruned={k:v for k,v in existing_sources.items() if k in live_uids}
   if pruned!=existing_sources:
    targets[LOCAL/gist_import.SOURCES_FILE]=json.dumps(pruned,ensure_ascii=False,indent=2)
 for filename,updates in [('verge.yaml',{'enable_tun_mode':True,'enable_system_proxy':False,'enable_dns_settings':False}),('config.yaml',{'mode':'rule','ipv6':False,'tun':yaml_loads(text)['tun']})]:
  value=load(root/filename) or {};value.update(updates);targets[root/filename]=yaml_dumps(value,allow_unicode=True,sort_keys=False)
 old={p:p.read_bytes() if p.exists() else None for p in targets}
 try:
  api(root,'PUT','/configs?force=true',{'payload':text})
  if chain_target:(root/'profiles').mkdir(exist_ok=True)
  for path,value in targets.items():
   if path==chain_target:path.write_bytes(value.encode('utf-8'))
   else:path.write_text(value,encoding='utf-8')
 except Exception:
  for path,value in old.items():
   if value is not None:path.write_bytes(value)
   elif path.exists():path.unlink()
  api(root,'PUT','/configs?force=true',{'payload':current});raise
 (LOCAL/'managed-chain-gist-source.json').unlink(missing_ok=True)
 _,_,data,_=parse_project_wrapper(targets[safe_file(root,'profiles/'+plan['script_file'])])
 write(LOCAL/'sources.json',data.get('ruleSources',{}))
 return {'client_applied':True,'node':plan['node']}
VOLATILE_NAMES=('singleton-instance.lock','singleton-instance.json','cache.db')
VOLATILE_DIRS=('logs','clash-verge-rev-backup')
def is_volatile(relative):
 # Runtime state only: locks, caches and logs are held open by the running client
 # and replaying them cannot change behaviour, but they abort a whole restore.
 return relative.name in VOLATILE_NAMES or relative.suffix=='.lock' or (relative.parts and relative.parts[0] in VOLATILE_DIRS)
def restore_yaml(file):
 try:return load(file)
 except (OSError,UnicodeError,yaml.YAMLError):
  raise ValueError('Client restore input is unreadable or invalid; contents withheld') from None

def parse_project_wrapper(text):
 prefix,tail=text.split('// PORTABLE-CLAUDE-NETWORK-V1',1)
 bootstrap=';(()=>{ const before=main; const data='
 start=tail.find(bootstrap)
 if start<0:raise ValueError('Project script was modified; cannot safely unwrap it')
 decoder=json.JSONDecoder()
 try:
  data,end=decoder.raw_decode(tail,start+len(bootstrap))
  if not isinstance(data,dict):raise ValueError()
  call='; main=function(config){return secureMain(before(config),data,'
  if not tail.startswith(call,end):raise ValueError()
  node,end=decoder.raw_decode(tail,end+len(call))
  if not isinstance(node,str) or tail[end:end+1]!=',':raise ValueError()
  group,end=decoder.raw_decode(tail,end+1)
  closing=');};})();'
  if group!=GROUP or not tail.startswith(closing,end):raise ValueError()
 except (ValueError,TypeError):
  raise ValueError('Project script was modified; cannot safely unwrap it') from None
 suffix=tail[end+len(closing):]
 return prefix,suffix,data,node

def strip_project_wrapper(text):
 prefix,suffix,_,_=parse_project_wrapper(text)
 return prefix+suffix,bool(suffix.strip())

def client_restore_targets(root,original,plan,journal):
 # Merge only project-owned script associations into today's profile index.
 profiles=restore_yaml(root/'profiles.yaml')
 if not isinstance(profiles,dict) or not isinstance(profiles.get('items',[]),list):
  raise ValueError('Current subscription index is invalid; it will not be overwritten')
 profiles=copy.deepcopy(profiles);items=profiles.get('items',[])
 if profiles.get('current'):
  active=next((x for x in items if x.get('uid')==profiles['current']),None)
  if not active or not active.get('file'):raise ValueError('Active subscription source is missing')
  if not isinstance(restore_yaml(safe_file(root,'profiles/'+active['file'])),dict):
   raise ValueError('Active subscription source is invalid')
 before=restore_yaml(original/'profiles.yaml') or {}
 originals={entry['uid']:entry for entry in before.get('items') or []}
 targets={};remove=[];owned={};preserved=set()
 generated=set(plan.get('generated_files',[]))
 for entry in items:
  if entry.get('type')!='script' or not entry.get('file'):continue
  relative='profiles/'+entry['file'];file=safe_file(root,relative)
  if not file.is_file():continue
  text=file.read_text(encoding='utf-8')
  marker='// PORTABLE-CLAUDE-NETWORK-V1'
  if marker not in text:continue
  baseline_entry=originals.get(entry['uid'],{})
  baseline_file=safe_file(original,'profiles/'+baseline_entry['file']) if baseline_entry.get('file') else None
  if (baseline_entry.get('type')=='script' and baseline_entry.get('file')==entry['file'] and
      baseline_file and baseline_file.is_file() and marker in baseline_file.read_text(encoding='utf-8')):
   # This script already belonged to the selected snapshot. Keep its current
   # content (including later rule updates), rather than undoing the snapshot.
   parse_project_wrapper(text);preserved.add(entry['uid']);continue
  # Parse JSON boundaries so punctuation inside a node name cannot truncate JS.
  cleaned,has_user_suffix=strip_project_wrapper(text)
  created=relative in generated or str(entry['uid']).startswith('PortableClaude')
  if created and not has_user_suffix:
   owned[entry['uid']]=entry;remove.append(file)
  else:
   # Legacy versions overwrote user scripts; remove only the project suffix.
   targets[file]=cleaned
 for entry in items:
  uid=entry['uid'];option=entry.get('option')
  if not isinstance(option,dict):option={}
  current=option.get('script')
  saved=journal.get('subscriptions',{}).get(uid)
  if saved and current in saved.get('applied_scripts',[]) and current in owned:
   if saved['had_script']:
    previous=saved.get('script')
    if previous is not None and previous not in {x['uid'] for x in items}:
     raise ValueError('Previous user script no longer exists; restore stopped')
    option['script']=previous
   else:option.pop('script',None)
   if not option and not saved.get('had_option'):entry.pop('option',None)
  elif current in owned:
   old=originals.get(uid,{}).get('option') or {}
   if 'script' in old and old['script'] not in owned:
    if old['script'] and old['script'] not in {x['uid'] for x in items}:raise ValueError('Previous user script no longer exists')
    option['script']=old['script']
   else:option.pop('script',None)
 # Never resurrect removed subscriptions, change the active subscription, or
 # overwrite source files, URLs, ordering, timestamps, or node updates.
 referenced={(x.get('option') or {}).get('script') for x in items}
 if any(uid in referenced for uid in owned):raise ValueError('Project script is still referenced')
 for entry in items:
  uid=(entry.get('option') or {}).get('script')
  if uid not in preserved:
   old=originals.get(uid,{})
   if old.get('file'):
    old_file=safe_file(original,'profiles/'+old['file'])
    if old_file.is_file() and '// PORTABLE-CLAUDE-NETWORK-V1' in old_file.read_text(encoding='utf-8'):
     raise ValueError('Snapshot project script is missing or changed; restore stopped')
   continue
  script=next(x for x in items if x['uid']==uid)
  _,_,_,node=parse_project_wrapper(safe_file(root,'profiles/'+script['file']).read_text(encoding='utf-8'))
  source=restore_yaml(safe_file(root,'profiles/'+entry['file'])) or {}
  if not isinstance(source,dict):raise ValueError('Current subscription source is invalid')
  if not any(p.get('name')==node for p in source.get('proxies',[])):
   raise ValueError('Snapshot project node is absent from the current subscription; no replacement selected')
 if 'items' in profiles:profiles['items']=[x for x in items if x['uid'] not in owned]
 targets[root/'profiles.yaml']=yaml_dumps(profiles,allow_unicode=True,sort_keys=False)
 for name,keys in [('verge.yaml',('enable_tun_mode','enable_system_proxy','enable_dns_settings')),
                   ('config.yaml',('mode','ipv6','tun'))]:
  if not (original/name).is_file():continue
  saved=restore_yaml(original/name) or {};current=restore_yaml(root/name) or {}
  if not isinstance(saved,dict) or not isinstance(current,dict):raise ValueError('Invalid client settings')
  for key in keys:
   if key in saved:current[key]=copy.deepcopy(saved[key])
   else:current.pop(key,None)
  targets[root/name]=yaml_dumps(current,allow_unicode=True,sort_keys=False)
 return targets,remove,profiles

def restore_client():
 from baseline import verify
 state=verify();path=snapshot_dir();root=root_path(state['client_root']);backup(root,path)
 plan_path=LOCAL/'plan.json'
 plan=json.loads(plan_path.read_text(encoding='utf-8')) if plan_path.exists() else {}
 if plan:require(Path(plan['root']).resolve()==root,'Plan belongs to a different client data directory')
 journal_file=path/'client-changes.json'
 journal=json.loads(journal_file.read_text(encoding='utf-8-sig')) if journal_file.exists() else {}
 targets,remove,profiles=client_restore_targets(root,path/'client',plan,journal)
 failed=[];restored=[]
 runtime=root/'clash-verge.yaml'
 old_runtime=hashlib.sha256(runtime.read_bytes()).hexdigest()
 for file,text in targets.items():
  try:
   # Atomic replacement avoids publishing half a subscription index.
   temp=file.with_name(file.name+'.ccn-restore-new');temp.write_text(text,encoding='utf-8');temp.replace(file)
   restored.append(str(file.relative_to(root)))
  except OSError as exc:failed.append({'file':str(file.relative_to(root)),'operation':'write','reason':type(exc).__name__})
 # Leave wrappers in place if any write failed; a retry can finish detaching them.
 if not failed:
  for file in remove:
   try:file.unlink(missing_ok=True)
   except OSError as exc:failed.append({'file':str(file.relative_to(root)),'operation':'remove-generated','reason':type(exc).__name__})
  if not failed:
   try:
    import direct_bypass
    direct_bypass.deactivate_all(LOCAL)
   except (OSError,ValueError) as exc:
    failed.append({'file':direct_bypass.STATE_FILE,'operation':'disable-direct-bypass','reason':type(exc).__name__})
 rebuild=bool(profiles.get('items'))
 reloaded=False
 if not failed and not rebuild:
  try:api(root,'PUT','/configs?force=true',{'payload':runtime.read_text(encoding='utf-8')});reloaded=True
  except Exception as exc:failed.append({'file':'clash-verge.yaml','operation':'reload','reason':type(exc).__name__})
 active=next((x for x in profiles.get('items',[]) if x.get('uid')==profiles.get('current')),None)
 script=next((x for x in profiles.get('items',[]) if active and x.get('uid')==(active.get('option') or {}).get('script')),None)
 project_node=None
 if script and script.get('file') and not failed:
  text=safe_file(root,'profiles/'+script['file']).read_text(encoding='utf-8')
  if '// PORTABLE-CLAUDE-NETWORK-V1' in text:project_node=parse_project_wrapper(text)[3]
 report={'client_restored':not failed,'status':'partial' if failed else 'pending-runtime' if rebuild else 'complete',
         'root':str(root),'snapshot':str(path),'active_uid':profiles.get('current'),'previous_runtime_sha256':old_runtime,
         'subscriptions_preserved':True,'runtime_rebuild_required':rebuild,'runtime_reloaded':reloaded,'project_node':project_node,
         'restored_files':restored,'failed_items':failed,
         'locked_not_restored':[x['file'] for x in failed if x['reason']=='PermissionError']}
 write(LOCAL/'client-restore-result.json',report)
 return report

def restored_runtime_ready(root,report):
 current=restore_yaml(root/'profiles.yaml') or {}
 raw=(root/'clash-verge.yaml').read_bytes();text=raw.decode('utf-8-sig');effective=yaml_loads(text) or {}
 if not isinstance(current,dict) or not isinstance(effective,dict):raise ValueError('Invalid generated configuration')
 if current.get('current')!=report['active_uid']:return None
 project_node=report.get('project_node')
 if not project_node and GROUP in [x.get('name') for x in effective.get('proxy-groups',[])]:return None
 item=next((x for x in current.get('items',[]) if x.get('uid')==report['active_uid']),None)
 if not item or not item.get('file'):return None
 source=restore_yaml(safe_file(root,'profiles/'+item['file'])) or {}
 if not isinstance(source,dict):raise ValueError('Invalid subscription source')
 if project_node:
  script=next((x for x in current.get('items',[]) if x.get('uid')==(item.get('option') or {}).get('script')),None)
  if not script or not script.get('file'):return None
  if parse_project_wrapper(safe_file(root,'profiles/'+script['file']).read_text(encoding='utf-8'))[3]!=project_node:return None
  # A configured manual snapshot legitimately retains the pinned group. Check
  # it against today's source nodes instead of loading a saved runtime YAML.
  try:validate(effective,source,project_node)
  except (AssertionError,KeyError,TypeError,StopIteration):return None
 expected=source.get('proxies',[]);actual=effective.get('proxies',[])
 providers=effective.get('proxy-providers',{})
 providers_match=all(name in providers and all(providers[name].get(k)==v for k,v in definition.items() if k!='proxy')
                     for name,definition in source.get('proxy-providers',{}).items())
 fresh=hashlib.sha256(raw).hexdigest()!=report['previous_runtime_sha256']
 unchanged_source=(actual==expected and effective.get('rules',[])==source.get('rules',[])
                   and providers==source.get('proxy-providers',{}))
 if project_node:unchanged_source=True # validate() checked current nodes and routing above.
 tun=(restore_yaml(root/'verge.yaml') or {}).get('enable_tun_mode') if (root/'verge.yaml').exists() else None
 tun_matches=tun is None or bool(effective.get('tun',{}).get('enable',False))==bool(tun)
 if (fresh or unchanged_source) and tun_matches and providers_match and all(x in actual for x in expected):return text
 return None

def finish_restore(timeout=90):
 # Never publish old nodes as a fallback. Tolerate transient files/pipe errors,
 # half-written configuration shapes and a controller that is still starting, so
 # the caller's deadline decides whether regeneration really failed.
 import time
 report=json.loads((LOCAL/'client-restore-result.json').read_text(encoding='utf-8'))
 root=root_path(report['root']);deadline=time.monotonic()+timeout
 settled=False;restarted_core=False
 try:
  if report['failed_items']:raise ValueError('File restoration is incomplete')
  while True:
   try:
    text=restored_runtime_ready(root,report)
    if text is not None:
     if timeout>0 and not settled:
      settled=True
      age=time.time()-(root/'clash-verge.yaml').stat().st_mtime
      if 0<=age<1.5:
       wait=min(1.5-age,max(0.0,deadline-time.monotonic()))
       if wait>0:time.sleep(wait)
       text=restored_runtime_ready(root,report)
       if text is None:continue
     remaining=deadline-time.monotonic()
     if timeout>0 and remaining<15.0:
      api(root,'PUT','/configs?force=true',{'payload':text},timeout=max(1.0,remaining))
     else:
      api(root,'PUT','/configs?force=true',{'payload':text})
     report.update(client_restored=True,status='complete',runtime_reloaded=True,runtime_rebuild_required=False)
     break
   except TimeoutError:
    if timeout>0 and not restarted_core and (deadline-time.monotonic())>15 and os.name=='nt':
     restarted_core=True
     try:
      subprocess.run(['powershell.exe','-NoProfile','-Command','Restart-Service clash_verge_service -Force -ErrorAction SilentlyContinue'],
                     capture_output=True,timeout=20)
     except (OSError,subprocess.SubprocessError):
      pass
     time.sleep(min(2.0,max(0.0,deadline-time.monotonic())))
   except (OSError,UnicodeError,ValueError,yaml.YAMLError,AssertionError,IndexError,KeyError,StopIteration,TypeError):
    pass # Retry partially written files and a temporarily unavailable controller.
   if time.monotonic()>=deadline:raise TimeoutError('Native client has not regenerated the current subscription')
   time.sleep(.5)
 except Exception as exc:
  report.update(client_restored=False,status='partial')
  report['failed_items'].append({'file':'clash-verge.yaml','operation':'native-regeneration','reason':type(exc).__name__})
 write(LOCAL/'client-restore-result.json',report)
 return report

def create_snapshot(root=None,node=None):
 # Manual snapshot: capture whatever the machine looks like now, configured or not.
 root=root_path(root);path=new_snapshot();backup(root,path,allow_configured=True)
 state=json.loads((path/'manifest.json').read_text(encoding='utf-8'))
 state['kind']='manual'
 if node:state['node']=node
 write(path/'manifest.json',state)
 return {'snapshot':str(path),'time':state['time'],'kind':'manual'}

if __name__=='__main__':
 try:
  parser=argparse.ArgumentParser();parser.add_argument('action',choices=['discover','prefetch-rules','chain-preflight','prepare','seal','apply-client','restore-client','finish-restore','create-snapshot'])
  parser.add_argument('--chain-spec');parser.add_argument('--rules-bundle');parser.add_argument('--root');parser.add_argument('--node');parser.add_argument('--subscription');parser.add_argument('--region',default='SG');args=parser.parse_args()
  chain_spec=None
  if args.chain_spec:
   spec_path=Path(args.chain_spec).resolve()
   require(spec_path.is_relative_to(LOCAL.resolve()) and spec_path.stat().st_size<=4_000_000,'Chain selection must stay under .local')
   chain_spec=json.loads(spec_path.read_text(encoding='utf-8-sig'))
  if not re.fullmatch('[a-f0-9]{32}',os.environ.get('CCN_OPERATION_ID','')):
   os.environ['CCN_OPERATION_ID']=uuid.uuid4().hex
   os.environ['CCN_OPERATION_ACTION']={'discover':'discover','restore-client':'restore','finish-restore':'restore','create-snapshot':'snapshot'}.get(args.action,'apply')
  if args.action=='discover':result=discover(root_path(args.root))
  elif args.action=='prefetch-rules':result=prefetch_rules()
  elif args.action=='chain-preflight':
   root=root_path(args.root);profiles=load(root/'profiles.yaml')
   if chain_spec is not None:
    record=setup_record(root,profiles,chain_spec,args.node,args.subscription)
   else:
    item=select(root,args.node,args.subscription,profiles);record=managed_chain.registered(root,profiles,item['uid'],LOCAL)
    require(record is not None,'Managed chain registration missing')
   managed_chain.check_source(root,record);managed_chain.source(root,profiles,record)
   result={'valid':True}
  elif args.action=='prepare':
   require(args.node,'Exact node name is required');result=prepare(root_path(args.root),args.node,args.subscription,args.region,args.rules_bundle,chain_spec)
  elif args.action=='seal':result=seal()
  elif args.action=='create-snapshot':result=create_snapshot(args.root,args.node)
  elif args.action=='apply-client':result=apply_client()
  elif args.action=='finish-restore':result=finish_restore()
  else:result=restore_client()
  # ASCII-only stdout: the caller is Windows PowerShell, whose pipe decoding
  # follows the console code page (936 in an elevated window) and cannot carry
  # emoji node names. \uXXXX escapes survive any code page and ConvertFrom-Json
  # turns them back into the original characters.
  print(json.dumps(result,ensure_ascii=True))
  if args.action in ('restore-client','finish-restore') and not result['client_restored']:raise SystemExit(1)
 except Exception as exc:
  import traceback
  (LOCAL/'client-error.log').write_text(traceback.format_exc(),encoding='utf-8')
  print('客户端操作未完成（'+type(exc).__name__+'）。详细错误保存在 .local/client-error.log；未输出订阅内容。',file=sys.stderr)
  raise SystemExit(1)
