"""Execute only selected frozen functions against in-memory packet fixtures.
No socket module, real resolver, browser, process probes or V1 app imports.
"""
import ast
import ipaddress
import struct
import subprocess
from pathlib import Path
from types import SimpleNamespace

v2=Path(__file__).resolve().parents[1]
v1=v2.parent/'clash-claude-network'
rev='7c99a69bdf232a357d02d8bcaee51021052a7dd4'
def selected(name,functions,constants,env):
    text=subprocess.check_output(['git','-C',v1,'show',rev+':scripts/'+name+'.py']).decode('utf-8-sig')
    tree=ast.parse(text)
    tree.body=[n for n in tree.body if isinstance(n,ast.FunctionDef) and n.name in functions
               or isinstance(n,ast.Assign) and isinstance(n.targets[0],ast.Name) and n.targets[0].id in constants]
    exec(compile(tree,'offline_'+name,'exec'),env)
    return env

class Memory:
    packet=b''
    def __enter__(self): return self
    def __exit__(self,*args): pass
    def settimeout(self,*args): pass
    def sendto(self,*args): pass
    def recv(self,n): return self.packet
    def recvfrom(self,n): return self.packet,('192.0.2.1',3478)

def require(ok,message):
    if not ok:raise ValueError(message)

fake=Memory()
token=bytes(range(1,13))
env=dict(ipaddress=ipaddress,struct=struct,require=require,
         socket=SimpleNamespace(AF_INET=1,SOCK_DGRAM=2,socket=lambda *_:fake,gethostbyname=lambda _:'192.0.2.1'),
         os=SimpleNamespace(urandom=lambda n:token[:n]))
selected('verify',{'assert_test_host','query','skip_name','answer_ips','stun_once','stun'},{'NO_TEST_DOMAINS'},env)
for name in ['X.ClAuDe.CoM.','api.anthropic.com','::ffff:160.79.104.10']:
    try:env['assert_test_host'](name)
    except ValueError:continue
    raise AssertionError('V1 host control')
print('PASS O12 frozen restricted host controls')
question=b'\x07example\x03com\x00\x00\x01\x00\x01'
answer=bytes.fromhex('c00c00010001000000050004c6120001')
fake.packet=bytes.fromhex('010281800001000100000000')+question+answer
def dns():return env['query']('192.0.2.1',53,1,host='example.com')
assert dns()['ips']==['198.18.0.1']
fake.packet=fake.packet[:-1]
assert dns()['passed'] and dns()['ips']==['198.18.0']
print('FIX-013 V1 accepted truncated A record; V2 O03 rejects')
header=bytes.fromhex('0101000c2112a442')+token
plain=bytes.fromhex('00010008000112340b162137')
fake.packet=header+plain
def stun():return env['stun_once']('fixture.invalid',3478)
assert stun()['mapped']=='11.22.33.55:4660'
fake.packet=header[:3]+bytes([24])+header[4:]+plain+plain[:-1]+bytes([56])
assert stun()['mapped']=='11.22.33.56:4660'
print('FIX-014 V1 selected last conflicting mapping; V2 O11 rejects')
calls=[]
env['stun_once']=lambda h,p,probe: calls.append((h,p)) or {'ok':False,'error':'TimeoutError'}
env['stun']('stun.l.google.com',19302)
assert len(calls)==4 and len(set(calls))==2
print('FIX-015 V1 explicit default switched endpoints; V2 O11 keeps explicit target')
scope=selected('verification_reports',{'coverage_for'},{'REQUIRED_STAGES'}, {})
stages={k:{} for k in scope['REQUIRED_STAGES']}
assert scope['coverage_for'](stages)=='full-network'
assert scope['coverage_for']({'connectivity':{}})=='connectivity'
assert scope['coverage_for'](dict(list(stages.items())[:3]))=='partial'
print('PASS O10 three coverage classifications')
