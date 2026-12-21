"""Read only frozen Git objects and artificial byte strings. No V1 application import."""
from pathlib import Path
import ast, json, hashlib, subprocess

v2=Path(__file__).resolve().parents[1]
v1=v2.parent/'clash-claude-network'
def frozen(path):
    return subprocess.check_output(['git','-C',str(v1),'show','7c99a69bdf232a357d02d8bcaee51021052a7dd4:'+path])
tree=ast.parse(frozen('scripts/controller_pipe.py').decode('utf-8-sig'))
fn=next(n for n in tree.body if isinstance(n,ast.FunctionDef) and n.name=='_http_response_complete')
scope={}
exec(compile(ast.Module(body=[fn],type_ignores=[]),'framing','exec'),scope)
complete=scope[fn.name]
header=b'HTTP/1.1 200 OK\r\n'
chunk=header+b'Transfer-Encoding: chunked\r\n\r\n'
assert complete(b'HTTP/1.1 204 No Content\r\n\r\n')
assert complete(header+b'Content-Length: 2\r\n\r\n{}')
assert not complete(header+b'Content-Length: 2\r\n\r\n{')
assert complete(chunk+b'1\r\nA\r\n0\r\n\r\n')
print('4 framing controls matched')
for data in [chunk+b'0\r\n',chunk+b'0\r\nX: trailer\r\n',chunk+b'2\r\nxyXX0\r\n\r\n',
             header+b'Content-Length: -1\r\n\r\n',header+b'Content-Length: 1\r\nContent-Length: 2\r\n\r\nab']:
    assert complete(data)
print('5 invalid frames accepted by frozen version, rejected in IntegrationChecks')
raw=frozen('assets/webrtc-addon/bundle.json')
files=json.loads(raw)['sha256']
for name,digest in files.items():
    original=frozen('assets/webrtc-addon/'+name)
    assert original==(v2/'src/Core/Integration/Addon'/name).read_bytes()
    assert hashlib.sha256(original).hexdigest()==digest
print('4 offline extension assets matched')
