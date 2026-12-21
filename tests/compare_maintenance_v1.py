"""No V1 imports, network access, or real private data. Work only through stdin."""
import json, subprocess
from pathlib import Path

v2 = Path(__file__).resolve().parents[1]
v1 = v2.parent / 'clash-claude-network'
rev = '7c99a69bdf232a357d02d8bcaee51021052a7dd4'
node = v1 / '.runtime/node/node.exe'
checks = v2 / 'tests/bin/Release/net10.0-windows/win-x64/Checks.exe'
code = subprocess.check_output(['git', '-C', v1, 'show', rev+':scripts/private_sync.js']).decode()
fixture = dict(version=1, groups=[dict(id='demo', name='样例', enabled=True, ips=[], domains=['sample.invalid'], processes=[], note='')])
def legacy(action, data):
    request=json.dumps([action, 'sample password 🔒', data]).encode()
    return subprocess.run([node, '-e', code],input=request,stdout=subprocess.PIPE,check=True,timeout=25,cwd=v2).stdout

old=legacy('seal',fixture)
new=subprocess.run([checks,'--private-fixture'],input=old,stdout=subprocess.PIPE,check=True,timeout=30,cwd=v2).stdout
if json.loads(legacy('open',new.decode('ascii').strip()))!=fixture:
    raise ValueError('V1 differs')
print('PASS M04 V1 -> V2 -> V1')

import ast, re, ipaddress, copy
text=subprocess.check_output(['git','-C',v1,'show',rev+':scripts/mobile_export.py']).decode('utf8')
wanted={'pinned_profile','conf_atom','shadowrocket_proxy','ip_condition','provider_conditions','shadowrocket'}
constants={'POLICIES','RULE_TYPES','UDP_GUARD'}
tree=ast.parse(text)
tree.body=[n for n in tree.body if isinstance(n,ast.FunctionDef) and n.name in wanted
           or isinstance(n,ast.Assign) and isinstance(n.targets[0],ast.Name) and n.targets[0].id in constants]
def geo_entries(path,code):
    return [{1:2,2:b'example.invalid'},{1:1,2:b'skip'}] if code=='geolocation-!cn' else [{1:bytes([12,0,0,0]),2:24}]
scope=dict(GROUP='Claude-Overseas-Pinned',re=re,ipaddress=ipaddress,copy=copy,ExportError=ValueError,geo_entries=geo_entries)
exec(compile(tree,'frozen_mobile','exec'),scope)
cases=json.loads((v2/'.local/mobile-comparison.json').read_bytes())
phones=0
for i,case in enumerate(cases):
    profile=scope['pinned_profile'](case['desktop'],case['node'])
    if profile!=case['mobile']:
        raise ValueError((i,[k for k in profile if profile[k]!=case['mobile'].get(k)]))
    if case['ios'] is not None:
        conf,skipped,manual=scope['shadowrocket'](profile,v2,'123456789abc')
        if conf[conf.index('[General]'):]!=case['ios'][case['ios'].index('[General]'):] or skipped!=1:
            raise ValueError(('iOS',i))
        phones+=1
print('PASS N02/N03 Android',len(cases),'iPhone',phones)
