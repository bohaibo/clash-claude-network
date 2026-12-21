"""Inspect each frozen test without importing the legacy app or running its commands."""
from pathlib import Path
from collections import Counter
import ast, csv, hashlib, re, runpy, subprocess, json

links={}
for line in runpy.run_path(str(Path(__file__).with_name('review_inventory.py')))['LINKS'].splitlines():
    if '|' not in line:
        suite=line
        continue
    method, label=line.split('|')
    links[suite,'test_'+method]=label

# Each suite is assigned a concrete implementation to inspect. No test result is inferred from this table.
modules = {
'Broker':'gui_server gui_lifecycle job_boundaries',
'LiveActions':'run_prompts action_scope_ui chain_ui gui_forms',
'MainWindow':'ui_accessibility gui_frontend snapshot_ui',
'DiagnosticsView':'network_health',
'Software':'app_release software_ui',
'AtomicReplacement':'atomic_files',
'Jobs':'cancel_retention',
'Topology':'chain_profile managed_chain node_region region_profile',
'WindowsClient':'clash_process',
'Health':'config_health',
'ConfigurationReview':'configuration_performance preview_config gui_background',
'Bypass':'direct_bypass',
'Compiler':'dns_filter routing',
'PrivateSync':'gist_import',
'Schedule':'gui_settings settings_transactions update_task update_task_logic update_ui',
'Storage':'local_maintenance',
'Journal':'pending_settings_guard operation_guard maintenance updates update_failure',
'Downloads':'rule_download',
'Upgrade':'runtime_provenance bootstrap_logic',
'Reconfigure':'safe_reconfigure',
'Drills':'safety_audit',
'SnapshotVault':'snapshot_store snapshots',
'ClientMerge':'subscription_restore',
'Connectivity':'verification',
'Guard':'watchdog_timing',
'BrowserPolicy':'webrtc_addon webrtc_bundle webrtc_system',
'Region':'region_time_logic',
'System':'system_logic location_logic',
'Firewall':'firewall_rules'}
def check(entries,sources,work,passed,root,v1,revision):
    differences={}
    for line in runpy.run_path(str(Path(__file__).with_name('review_differences.py')))['NOTES'].splitlines():
        if '|' not in line:
            suite=line
            continue
        numbers,area,related,scope=line.split('|')
        for number in numbers.split():
            key=suite,int(number)
            assert key not in differences
            differences[key]=area,related,scope
    byname={}
    for file in (root/'src').rglob('*'):
        if file.suffix not in ('.cs','.ps1') or set(file.parts)&{'bin','obj'}: continue
        byname[file.name.split('.')[0]]=file.relative_to(root).as_posix()
    targets={suite:byname[area] for area,names in modules.items() for suite in names.split()}
    trees={p:ast.parse('\n'.join(lines)) for p,lines in sources.items() if p.endswith('.py')}
    native=(work/'frozen-native.log').read_text(encoding='utf-8-sig').splitlines()
    native_suites={'firewall_rules','location_logic','system_logic','region_time_logic'}
    for suite in native_suites: assert 'PASS frozen '+suite in native,suite
    names=subprocess.check_output(['git','-C',v1,'ls-tree','-r','--name-only',revision,'gui/js','assets/webrtc-addon']).decode().splitlines()
    resources={p:subprocess.check_output(['git','-C',v1,'show',revision+':'+p]).decode('utf-8-sig')
        for p in names+['scripts/webrtc_system.py'] if p.endswith(('.js','.json','.py'))}
    frozen={p:'\n'.join(lines) for p,lines in sources.items() if p.endswith('.js')}
    run=subprocess.run([str(v1/'.runtime/node/node.exe'),str(root/'tests/frozen_ui.cjs')],cwd=work,
        input=json.dumps({'files':resources,'tests':frozen}),encoding='utf8',stdout=subprocess.PIPE,timeout=25,check=True)
    executed=json.loads(run.stdout)
    assert executed.keys()==frozen.keys()
    assert sum(map(len,executed.values()))==538
    print('Q05 frozen JS mock calls',sum(sum(rows.values()) for rows in executed.values()))
    native_links={
        'operation_guard':{11:'B03 malformed or pending settings',12:'B03 malformed or pending settings',16:'B03 terminal settings committed',
            19:'B03 no settings transaction',21:'B03 no rule transaction',25:'B03 unresolved rule transaction',26:'B03 unresolved rule transaction',29:'B03 no rule transaction'},
        'system_logic':{149:'D01 empty firewall inventory',150:'D01 all three profiles',152:'D01 mixed firewall',
            154:'D01 unreadable proxy with PAC',155:'D01 proxy value hidden'},
        'update_task_logic':{35:'L03 interrupted task registration',39:'L03 original XML DACL and disabled state',48:'L03 absent after rollback'}}
    detail=[]
    used=set()
    checks=Counter()
    # Run only the fixed, isolated Node VM block against V2 assets, without any browser or system policies.
    addon='scripts/test_webrtc_addon.js'
    vm='\n'.join(sources[addon]).split('// The setup preview')[0]
    assert 'Offline WebRTC add-on behavior passed' in vm
    vm=vm.replace('assets/webrtc-addon/','src/Core/Integration/Addon/').replace('scripts/webrtc_system.py',targets['webrtc_addon'])
    result=subprocess.run([str(v1/'.runtime/node/node.exe'),'-'],cwd=root,input=vm,encoding='utf8',
        capture_output=True,timeout=15,check=True)
    assert 'Offline WebRTC add-on behavior passed' in result.stdout
    for i,row in enumerate(entries,1):
        path=row['测试文件']
        name=Path(path).stem.removeprefix('test_')
        a,b=int(row['起始行']),int(row['结束行'])
        text='\n'.join(sources[path][a-1:b])
        rid=f'V1-{i:04}'
        row['索引编号']=rid
        row['冻结内容摘要']=hashlib.sha256(text.encode()).hexdigest()
        row['复核位置']=targets[name]
        row['旧版模拟调用次数']=executed.get(path,{}).get(str(a),0) if path in executed else ''
        cases=[]
        note='缺少逐项等价证据'
        if path in trees:
            scope=trees[path]
            if row['索引粒度']=='Python 测试方法':
                scope,=[node for node in ast.walk(scope) if isinstance(node,(ast.FunctionDef,ast.AsyncFunctionDef))
                    and node.name==row['方法或说明'] and a<=node.lineno<=b]
                assert scope.end_lineno<=b
            for node in sorted(ast.walk(scope),key=lambda n:getattr(n,'lineno',0)):
                if isinstance(node,ast.Assert): kind='assert'
                elif isinstance(node,ast.Call):
                    kind=getattr(node.func,'attr',getattr(node.func,'id',''))
                    if kind=='run_case' and name=='clash_process':
                        for offset,part in enumerate(node.args[0].value.splitlines()):
                            if part.startswith('Assert-Case '): cases.append((node.lineno+offset,'PowerShell mock',part))
                    if kind=='run' and name=='config_health' and 'check=True' in ast.unparse(node):
                        cases.append((node.lineno,'subprocess check',ast.unparse(node)))
                    if not (kind.startswith('assert') or kind in ('fail','require','check')):continue
                else: continue
                cases.append((node.lineno,kind,ast.unparse(node)))
            key=name,row['方法或说明']
            if key in links:
                assert key not in used and 'PASS '+links[key] in passed,(key,links[key])
                used.add(key)
                row['V2 断言或差异编号']=links[key]
            if row['V2 断言或差异编号']: note='已核对分项证据，未证明整个方法等价'
            if not cases: note='间接调用或异常路径，需展开辅助函数'
        else:
            line=text.strip()
            if path.endswith('.js'):
                calls=list(re.finditer(r'\bassert(?:\.\w+)?\s*\(',line))
                for j,call in enumerate(calls):
                    end=calls[j+1].start() if j+1<len(calls) else len(line)
                    cases.append((a,'JS',line[call.start():end].strip()))
                if cases: assert row['旧版模拟调用次数']>0,(path,a)
                if path==addon and a<=len(vm.splitlines()) and cases:
                    row['V2 断言或差异编号']='H03 VM '+str(a)
                    note='原断言在 V2 扩展资源和内存 mock 上通过'
                elif cases: note='旧版界面行为，需按 WPF 控件和状态复测'
            else:
                if not line.lower().startswith('function ') and re.search(r'\b(?:assert[\w-]*|throw)\b',line,re.I):
                    cases.append((a,'PowerShell',line))
                    note='需对照原生适配器的隔离断言'
                    if name=='bootstrap_logic':
                        note='自包含发布替换 Python 和 Node 引导，需复核原安全边界'
                        row['复核位置']='build.ps1 / tests/CheckProject.ps1'
                    if a in native_links.get(name,{}):
                        label=native_links[name][a]
                        assert 'PASS '+label in passed,label
                        row['V2 断言或差异编号']=label
                        note='已核对分项证据，未证明整个方法等价'
                        if name=='system_logic': row['复核位置']=byname['ConfigurationReview']
                    if name in native_suites and (name!='system_logic' or a<=141):
                        row['V2 断言或差异编号']='frozen '+name+' L'+str(a)
                        note='冻结用例已在 V2 函数及模拟系统上执行'
                        if name=='system_logic' and a==116: note+='，FIX-019 保留单元素数组'
            if not cases: note='候选行，未提取直接断言'
        row['复核说明']=''
        row['相关回归（非等价证明）']=''
        if note=='缺少逐项等价证据':
            module,related,scope=differences.pop((name,a))
            if related: assert 'PASS '+related in passed,related
            row['复核位置']=byname[module]
            row['相关回归（非等价证明）']=related
            row['复核说明']=scope
            note='静态复核，尚缺逐项等价证据'
        if path in executed and cases:
            row['复核说明']='冻结界面在内存 DOM 中执行。需核对原控件可见性、状态与实际提交参数。'
            if name=='chain_ui' and a<95:row['复核位置']=byname['SelectionForm']
            if name=='action_scope_ui' and a>=62:row['复核位置']=byname['Sync']
            if name=='ui_accessibility':
                for start,module in [(1,'MainWindow'),(119,'Jobs'),(192,'ConfigurationReview'),(240,'SelectionForm'),(310,'Schedule'),(368,'DiagnosticsView'),(412,'SnapshotVault'),(429,'DiagnosticsView'),(503,'Sync'),(525,'SelectionForm'),(628,'PrivateSync'),(649,'MainWindow')]:
                    if a>=start:row['复核位置']=byname[module]
        row['复核状态']=note
        checks[note]+=1
        row['直接检查点数']=len(cases)
        for number,(pos,kind,expression) in enumerate(cases or [(a,'上下文',text.strip())],1):
            # Prevent spreadsheet formula interpretation. Expressions stay only in ignored local evidence.
            detail.append([rid,number,path,pos,kind,"'"+expression,row['复核位置'],row['V2 断言或差异编号'],note,row['复核说明']])
    assert not differences, list(differences)[:5]
    assert used==links.keys(),links.keys()-used
    assert len({r['索引编号'] for r in entries})==1245
    with (work/'逐项复核.csv').open('w',encoding='utf-8-sig',newline='') as f:
        out=csv.writer(f)
        out.writerow(['索引编号','序号','冻结文件','行号','类型','检查表达式或上下文','实现复核入口','所属索引分项证据','边界','复核说明'])
        out.writerows(detail)
    print('Q05 reviewed',len(entries),'entries,',sum(r['直接检查点数'] for r in entries),'direct checks')
    print(json.dumps(checks,ensure_ascii=False))
