"""Offline development only. No importing application modules or discovering installed clients."""
import ast,contextlib,copy,ipaddress,json,os,re,subprocess,sys,tempfile,types
from pathlib import Path
import yaml

repo=Path(__file__).resolve().parents[1]
legacy=repo.parent/'clash-claude-network'
local=repo/'.local'
revision='7c99a69bdf232a357d02d8bcaee51021052a7dd4'
def read(name):
    return subprocess.check_output(['git','-C',str(legacy),'show',revision+':'+name]).decode('utf-8-sig')
def require(value,message):
    if not value:raise ValueError('V1 rejected fixture')
def load_module(name,names,constants=(),**extra):
    tree=ast.parse(read('scripts/'+name+'.py'))
    nodes=[]
    for n in tree.body:
        if isinstance(n,ast.Assign) and isinstance(n.targets[0],ast.Name) and n.targets[0].id in constants:nodes.append(n)
        if isinstance(n,ast.FunctionDef) and n.name in names:
            n.decorator_list=[]
            if n.name=='build':
                # Return after V1's semantic validator. Never reach its executable discovery or core command.
                i=next(i for i,v in enumerate(n.body) if isinstance(v,ast.Expr) and ast.unparse(v).startswith('validate(candidate,'))
                n.body=n.body[:i+1]+[ast.Return(ast.Name(id='candidate',ctx=ast.Load()))]
            nodes.append(n)
    mod=types.ModuleType(name)
    vars(mod).update(dict(copy=copy,re=re,ipaddress=ipaddress,json=json,require=require,Path=Path,**extra))
    exec(compile(ast.fix_missing_locations(ast.Module(body=nodes,type_ignores=[])),name,'exec'),vars(mod))
    sys.modules[name]=mod
    return mod

with tempfile.TemporaryDirectory(dir=local) as folder:
    root=Path(folder)
    (root/'assets').mkdir()
    (root/'profiles').mkdir()
    for asset in ('claude-policy.json','secure-main.js'):
        (root/'assets'/asset).write_text(read('assets/'+asset),encoding='utf8')
    route=load_module('routing_checks',{'local_network','normalize_lan_cidrs','lan_domain','audit_lan_provider','audit_ingress'},
        ['LOCAL_NETWORKS','REVERSE_NETWORKS','LOCAL_NAMES'])
    chain=load_module('chain_profile',{'source_node','exact_node','node_dns'},['FRONT','GROUP'])
    chain.subscription=lambda *args:json.loads((root/'profiles/source').read_bytes())
    managed=load_module('managed_chain',{'front_source','static_exit','static_node','source','selection','automatic_front','audit'},
        ['FRONT','AUTO_TYPES','HEALTH_URLS','AUTO_PROXY_TYPES','RESERVED_NAMES'],chain_profile=chain,routing_checks=route,
        loads=yaml.safe_load)
    chain.profile_file=lambda *args:root/'profiles/source'
    direct=load_module('direct_bypass',{'build_temp_direct_payload','_claude_policy','validate_temp_direct_rule',
        'normalize_ip_entry','normalize_domain_entry','normalize_process_entry'},
        ['MAX_ACTIVE_RULES','DOMAIN_LABEL_RE','PROCESS_RE','BLOCKED_PROCESSES'],PROJECT=root)
    client=load_module('client',{'build','validate','preserve_bypass_settings'},['GROUP','FAKE'],
        managed_chain=managed,PROJECT=root,LOCAL=root,load=lambda file:json.loads(file.read_bytes()),
        stage=lambda *args:contextlib.nullcontext(),write=lambda *args:None,subprocess=subprocess,
        **{n:getattr(route,n) for n in ('local_network','normalize_lan_cidrs','lan_domain','audit_lan_provider','audit_ingress')})
    runtime=(str(legacy/'.runtime/node/node.exe'),'disabled')
    cases=json.loads((local/'config-comparison.json').read_bytes())
    assert len(cases)==12
    for i,case in enumerate(cases):
        req=case['input']
        choice=req['Choice']
        name=choice['Name']
        if req['Sources']:
            raw=req['Sources'][0]['Profile']
            (root/'profiles/source').write_text(json.dumps(raw),encoding='utf8')
        if i==0:original=raw
        else:
            record=dict(node=name)
            if i>=6:
                spec=choice['Imported']
                record.update(gist_import=True,topology=spec['topology'],direct=not spec['front_nodes'],
                    gist_exit_node=spec['exit_node'],gist_front_nodes=spec['front_nodes'],gist_front_group=spec['front_group'],
                    gist_node_dns=spec['node_dns'],front_node=chain.FRONT,front_group=bool(spec['front_group']))
            else:
                if choice['Front']:
                    record.update(front_uid='a',front_node=choice['Front']['Node'],front_file='source',front_group=choice['Front']['Automatic'])
                else:record.update(direct=True)
                if choice['Exit']:record.update(source_uid='a',exit_node=choice['Exit']['Node'],source_file='source')
            if i in (3,4,5,9,10,11):
                record['static_exit']=dict(protocol='socks5',ip='11.22.33.44',port=8900,username='',password='')
            original=managed.source(root,{},record)
        assert original==case['Source'],('source',i)
        (root/'clash-verge.yaml').write_text(json.dumps(req['Effective']),encoding='utf8')
        r=req['Rules']
        data=dict(domains=r['Domains'],ips=r['Ips'],privateDomains=r['Private'],lanCidrs=r['Lan'])
        temp=direct.build_temp_direct_payload([{k.lower():v for k,v in g.items()} for g in req['Bypass']])
        expected=client.build(root,{},case['Node'],data,runtime=runtime,profiles={'items':[]},original=original,temp_direct=temp)
        actual=case['Document']
        for k in set(expected)|set(actual):
            assert expected.get(k)==actual.get(k),('difference',i,k)
        assert list(actual['dns']['nameserver-policy'])==list(expected['dns']['nameserver-policy'])
        print('MATCH source, candidate and ordered policy',i)
    print('12 configuration comparisons passed')

    # Exercise both frozen template bodies on the same detached data. No supplied script is evaluated.
    sample=cases[0]
    payload=json.JSONDecoder().raw_decode(sample['Wrapper'].split('const before=main; const data=',1)[1])[0]
    payload['chainNodeDns']={'first.invalid':['https://dns.invalid/q#DIRECT&disable-qtype-65=false']}
    script="""
    const {data,source,node,group}=JSON.parse(require('fs').readFileSync(0,'utf8'));
    const config=secureMain(source,data,node,group);
    const dns=config.dns['proxy-server-nameserver-policy']['first.invalid'][0];
    const again=JSON.parse(JSON.stringify(source));
    again.proxies.push(again.proxies.find(p=>p.name===node));
    let duplicate=true;
    try { secureMain(again,data,node,group); } catch { duplicate=false; }
    console.log(JSON.stringify({dns,duplicate}));
    """
    for version,template in enumerate((read('assets/secure-main.js'),
              (repo/'src/Core/Configuration/Assets/secure-main.js').read_text(encoding='utf8'))):
        packet=dict(data=payload,source=sample['Source'],node=sample['Node'],group=client.GROUP)
        result=json.loads(subprocess.check_output([runtime[0],'-e',template+script],
            input=json.dumps(packet).encode(),cwd=root,timeout=10))
        assert result['duplicate']==(version==0)
        assert result['dns']==('https://dns.invalid/q#DIRECT&disable-qtype-65=false' if version==0 else
            'https://dns.invalid/q#DIRECT&disable-qtype-64=true&disable-qtype-65=true')
    print('Confirmed FIX-003 duplicate refusal and FIX-004 node DNS correction')
    region=load_module('node_region',{'_flags','infer'},['ISO','NAME_MAP','_NAME_KEYS','_ISO_CODE','_ISO_PREFIX'])
    assert region.infer('日本美国') is not None
    print('Confirmed FIX-005 legacy multi-region ambiguity')

    # V1 has two copies. Exercise the actual filter block in each, including fallback paths
    # that are intentionally absent from final candidates.
    def filter_result(block):
        run="""
        const value='https://dns.invalid/q?tag=disable-qtype-64=true#DIRECT&h3=true&disable-qtype-65=false';
        const config={dns:{fallback:[value,'system','dhcp://fixture'],
          'nameserver-policy':{single:value,many:[value]},'proxy-server-nameserver-policy':{node:value}}};
        function apply(config){
        """+block+"""
        }
        apply(config);
        const once=JSON.stringify(config.dns);
        apply(config);
        if(once!==JSON.stringify(config.dns)) throw Error('non-idempotent');
        console.log(once);
        """
        return json.loads(subprocess.check_output([runtime[0],'-e',run],cwd=root,timeout=10))
    def extract(source):
        return source[source.index('const blockTypes'):source.rindex('return config;')]
    old=filter_result(read('assets/dns-type-filter.js'))
    assert old==filter_result(extract(read('assets/secure-main.js')))
    updated=filter_result(extract(template))
    resolver='https://dns.invalid/q?tag=disable-qtype-64=true#DIRECT&h3=true&disable-qtype-64=true&disable-qtype-65=true'
    assert old['fallback'][0]!=resolver
    assert updated['fallback']==[resolver,'system','dhcp://fixture']
    assert updated['nameserver-policy']==dict(single=resolver,many=[resolver])
    assert updated['proxy-server-nameserver-policy']==dict(node=resolver)
    print('PASS S10 special resolver filter')
    print('Confirmed DNS flags and idempotence across both legacy blocks and packaged replacement')
