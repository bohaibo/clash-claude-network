"""Offline validator parity only. No legacy modules or operating-system adapters are imported."""
import ast
import ipaddress
import json
import re
import subprocess
from pathlib import Path

base = Path(__file__).resolve().parents[1]
commit = '7c99a69bdf232a357d02d8bcaee51021052a7dd4'
code = subprocess.check_output(['git','-C',base.parent/'clash-claude-network','show',
                                commit+':scripts/direct_bypass.py']).decode('utf-8-sig')
tree = ast.parse(code)
functions = {'validate_group','normalize_domain_entry','normalize_process_entry','normalize_ip_entry','build_temp_direct_payload'}
constants = {'GROUP_ID_RE','DOMAIN_LABEL_RE','PROCESS_RE','BLOCKED_PROCESSES','MAX_GROUPS',
             'MAX_IPS_PER_GROUP','MAX_DOMAINS_PER_GROUP','MAX_PROCESSES_PER_GROUP','MAX_ACTIVE_RULES'}
tree.body = [n for n in tree.body if isinstance(n,ast.FunctionDef) and n.name in functions or
             isinstance(n,ast.Assign) and isinstance(n.targets[0],ast.Name) and n.targets[0].id in constants]
for node in tree.body:
    if isinstance(node,ast.FunctionDef):
        node.body = [s for s in node.body if not isinstance(s,ast.ImportFrom)]
policy = (['claude.ai'],[],[])
env = dict(re=re,ipaddress=ipaddress,BypassError=ValueError,FAKE=ipaddress.ip_network('198.18.0.0/15'),_claude_policy=lambda:policy)
exec(compile(tree,'frozen_direct_bypass','exec'),env)
group = dict(id='Demo',name='样例',enabled=True,ips=['192.168.2.8/24','192.168.2.0/24'],
             domains=['*.Docs.invalid.','+.docs.invalid'],processes=['Tool.exe','tool.exe'],note='备注')
normalized = env['validate_group'](group)
actual = json.loads((base/'.local/direct-parity.json').read_text(encoding='utf-8-sig'))
assert {key.lower():value for key,value in actual.items()} == normalized
print('PASS J01-J04 canonical groups match')
assert env['validate_group'](dict(group,enabled='false'))['enabled'] is True
assert env['validate_group'](dict(group,enabled=False))['enabled'] is False
print('FIX-016 V1 string false enabled bypass; V2 rejects non-boolean values')
for data in [dict(ips=['198.19.4.5']),dict(domains=['.claude.ai']),dict(processes=['chrome.exe'])]:
    try:
        env['validate_group'](dict(group,**data))
    except ValueError:
        continue
    raise AssertionError('unsafe group')
print('PASS J02/J03 blocked ranges and process')
