"""Build a line-level review ledger. Never infer a pass from a group or a keyword."""
from pathlib import Path
import csv
import json
import sys
import subprocess
import re

root = Path(__file__).resolve().parents[1]
v1 = root.parent / 'clash-claude-network'
work = Path(sys.argv[1]).resolve()
assert work.parent == (root / '.local/builds').resolve()
phase = v1 / '.local/phase0-7c99a69'
def read(file):
    with file.open(encoding='utf-8-sig', newline='') as f:
        return list(csv.DictReader(f))
base = read(phase/'迁移跟踪.csv')
current = read(root/'.local/迁移跟踪.csv')
entries = read(phase/'测试索引.csv')
catalog = json.loads((root/'src/Core/Features.json').read_text(encoding='utf-8-sig'))
assert len(base)==len(current)==len(catalog)==149
for old,new,feature in zip(base,current,catalog):
    assert list(old.items())[:8]==list(new.items())[:8]
    assert feature == dict(Id=old['编号'], Title=old['功能'])
assert len(entries)==1245
assert len({r['测试文件'] for r in entries})==56
checks = (work/'core.log').read_text(encoding='utf-8-sig')
for label in ('J04 reject string false','J04 restore disables','J06 retry without publication',
              'B01 all contracts','K07 64 hex','O11 conflicting mappings','O11 explicit default stays fixed',
              'O01 DnsTruncated','P04 allow list','Maintenance regression complete.'):
    assert label in checks,label
assert len(list(work.glob('compare*log')))==6
fixtures = json.loads((phase/'05-离线样例.json').read_text(encoding='utf-8-sig'))['cases']
assert len(fixtures)==28
labels = [
    ['ambiguous','exact selection'],['S02 automatic front excludes exit'],['S03 fallback with DIRECT'],
    ['M02/N02 '+str(i) for i in range(6,12)],['S05 unreadable preview','S05 cancelled preview'],
    ['S06 expired preparation'],['deployment AcceptanceFailed'],['S08 fake range excluded'],
    ['S09 static UDP tail'],['S10 special resolver filter'],
    ['S11 IPv6 global value transitions','F02 original disabled overrides journal and GUID before name'],['G05 deadline 180','G05 fresh deadline 360'],
    ['slot conflict'],['I04 reference reconfigure-active.json'],['I09 lost pointer'],['S16 active rules 201'],
    ['K04 threshold'],['K04 threshold'],['S19 merged CIDRs'],['K10 corrupt backup'],['L01 time'],
    ['S22 rules before settings','S22 retain both markers'],['M03 expiry'],['S24 binding off'],
    ['O10 incomplete or mixed'],['O12 zero transport calls'],['P07 expired'],['S28 numeric version']
]
passed=set(checks.splitlines()) | set((work/'compare_config_v1.log').read_text(encoding='utf-8-sig').splitlines())
passed.update((work/'native.log').read_text(encoding='utf-8-sig').splitlines())
with (work/'阶段0样例.csv').open('w',encoding='utf-8-sig',newline='') as f:
    table=csv.writer(f)
    table.writerow(['样例','清单','原判据','本次通过的离线断言','范围'])
    for index,(case,tests) in enumerate(zip(fixtures,labels,strict=True),1):
        assert case['case']==f'S{index:02}'
        for label in tests:
            assert 'PASS '+label in passed,label
        note='分项对照，仍需完整业务复核'
        if index==11: note='适配器绑定与全局值变更判定，未访问注册表'
        table.writerow([case['case'],case['requirement'],case['expected'],' / '.join(tests),note])
print('Q05 linked all 28 offline examples to executed checks')
direct = {19:'refresh',87:'J04 persisted canonical group',91:'J01 invalid or unsafe group',
          124:'J05 live disable',169:'S09 static UDP tail',191:'M02/N02 0',213:'limited cleanup',
          239:'J04 unchanged invalid state',251:'J06 retry without publication',267:'J06 cleanup separate',
          282:'J04 restore disables and preserves custom groups',302:'J04 persisted canonical group'}
sources = {}
revision='7c99a69bdf232a357d02d8bcaee51021052a7dd4'
for entry in entries:
    path=entry['测试文件']
    assert re.fullmatch(r'scripts/test_[\w.]+',path)
    if path not in sources:
        sources[path]=subprocess.check_output(['git','-C',v1,'show',revision+':'+path]).decode('utf-8-sig').splitlines()
    start,end=int(entry['起始行']),int(entry['结束行'])
    assert 1<=start<=end<=len(sources[path]),(path,start,end)
    entry['候选清单']=' '.join(row['编号'] for row in current if path in row['关联回归文件'].split(' / '))
    entry['复核状态']='待逐条复核'
    if path.endswith('/test_direct_bypass.py') and start in direct:
        label=direct[start]
        assert 'PASS '+label in passed,label
        entry['V2 断言或差异编号']=label
        entry['复核状态']='已关联分项断言，待逐条复核'
import runpy
runpy.run_path(str(root/'tests/inventory_check.py'))['check'](entries,sources,work,passed,root,v1,revision)
with (work/'测试索引.csv').open('w',encoding='utf-8-sig',newline='') as f:
    writer=csv.DictWriter(f,fieldnames=list(entries[0]))
    writer.writeheader()
    writer.writerows(entries)
print('Q05 verified inventory, source ranges and regression sentinels. Assertion equivalence requires separate review.')
