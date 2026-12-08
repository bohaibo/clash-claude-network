"""Offline fixtures only: source parsing, migration, publishing and recovery."""
import copy,contextlib,io,json,os,tempfile,unittest
from pathlib import Path
from unittest.mock import patch
import client,update,gui_server,mobile_export

class RuleSources(unittest.TestCase):
 def encoded(self,items):return client.yaml.safe_dump({'payload':items}).encode()
 def test_domain_semantics_and_deduplication(self):
  values=client.parse_rule_source('domains',self.encoded(['WWW.Example.cn','+.example.cn','+.cn','WWW.Example.cn']))
  self.assertEqual(values,['www.example.cn','+.example.cn','+.cn'])
 def test_invalid_or_overbroad_domain_input_is_rejected(self):
  for value in ['*','+.com','+.net','*.example.cn','+.douban.*','example.cn,DIRECT','https://example.cn','a..cn',True,None,{},' a.cn']:
   with self.subTest(value=value),self.assertRaises((AssertionError,ValueError,TypeError)):
    client.parse_rule_source('domains',self.encoded([value]))
  for raw in [b'<html>error</html>',b'payload: null',b'payload: []\nrules: []',b'[SwitchyOmega Conditions]']:
   with self.subTest(raw=raw),self.assertRaises(Exception):client.parse_rule_source('domains',raw)
 def test_cidr_fail_closed_and_fake_ip_filter(self):
  self.assertEqual(client.parse_rule_source('lanCidrs',self.encoded(['198.18.0.0/15','10.0.0.0/8'])),['10.0.0.0/8'])
  for cidr in ['0.0.0.0/0','198.18.0.0/16','1.0.0.1/24','example.cn']:
   with self.subTest(cidr=cidr),self.assertRaises((AssertionError,ValueError)):
    client.parse_rule_source('ips',self.encoded([cidr]))
 def test_failed_download_never_overwrites_applied_sources(self):
  with tempfile.TemporaryDirectory(dir=client.LOCAL) as folder:
   path=Path(folder);client.write(path/'sources.json',{'applied':'fixture'})
   with patch.object(client,'LOCAL',path),patch.object(client,'rule_source_bytes',return_value=self.encoded(['+.cn'])):
    with self.assertRaises((AssertionError,ValueError)):client.download_rules()
   self.assertEqual(client.load(path/'sources.json'),{'applied':'fixture'})
   self.assertFalse((path/'sources-candidate.json').exists())

class Updates(unittest.TestCase):
 def setUp(self):
  temp=tempfile.TemporaryDirectory(dir=client.LOCAL,prefix='update-test-');self.addCleanup(temp.cleanup)
  self.local=Path(temp.name);self.root=self.local/'client';(self.root/'profiles').mkdir(parents=True)
  for module in (client,update):self.enterContext(patch.object(module,'LOCAL',self.local))
  self.metadata={k:{'url':v,'sha256':'a'*64,'count':1} for k,v in client.SOURCES.items()}
  self.data=dict(json.loads((client.PROJECT/'assets/claude-policy.json').read_text()),
   domains=['+.cn'],ips=['1.0.1.0/24'],privateDomains=['+.lan'],lanCidrs=['10.0.0.0/8'],ruleSources=self.metadata)
  self.script=self.root/'profiles/project.js';self.script.write_text(self.wrapper(self.data),encoding='utf-8')
  self.plan={'root':str(self.root),'subscription_uid':'a','script_uid':'project','script_file':'project.js','node':'Chosen','source_digest':update.source_digest(),'snapshot':'original-preserved'}
  self.profiles={'current':'a','items':[{'uid':'a','type':'remote','file':'source.yaml','option':{'script':'project'}},{'uid':'project','type':'script','file':'project.js'}]}
  client.write(self.root/'profiles/source.yaml',{'proxies':[{'name':'Chosen'}]})
  client.write(self.root/'profiles.yaml',self.profiles);client.write(self.local/'plan.json',self.plan)
  self.config={'mode':'rule','find-process-mode':'strict','rule-providers':{
   name:{'payload':['fixture']} for name in ('strict-cn-domain','strict-cncidr','strict-private-domain','strict-lancidr')}}
  client.write(self.root/'clash-verge.yaml',self.config);client.write(self.local/'sources.json',self.metadata)
  self.fresh={key:copy.deepcopy(self.data[key]) for key in (*update.KEYS,'ruleSources')}
  self.download=self.enterContext(patch.object(update,'download_rules',side_effect=lambda:copy.deepcopy(self.fresh)))
  self.enterContext(patch.object(update,'select',return_value={}))
  self.build=self.enterContext(patch.object(update,'build',side_effect=lambda *args:(self.wrapper(args[-1]),json.dumps(self.config),{},None)))
  self.calls=[];self.api=self.enterContext(patch.object(update,'api',side_effect=self.controller))
 def wrapper(self,data):
  return 'function main(c){return c;}\n// PORTABLE-CLAUDE-NETWORK-V1\n;(()=>{ const before=main; const data='+json.dumps(data)+'; main=function(config){return secureMain(before(config),data,"Chosen","Claude-Overseas-Pinned");};})();\n'
 def controller(self,root,method,path,body=None):
  self.calls.append((method,path))
  if path=='/configs':return self.config
  if path=='/rules':return {'rules':[{'type':'GeoSite','payload':'geolocation-!cn','proxy':client.GROUP},{'type':'RuleSet','payload':'strict-cn-domain','proxy':'DIRECT'}]}
  if path=='/providers/rules':return {'providers':{k:{'ruleCount':len(v['payload'])} for k,v in self.config['rule-providers'].items()}}
  return {}
 def mutate_domains(self):self.fresh['domains'].append('+.example.cn')
 def snapshot_files(self):
  return {p:p.read_bytes() for p in (self.script,self.root/'clash-verge.yaml',self.local/'plan.json',self.local/'sources.json')}
 def test_no_change_does_not_reload_or_build(self):
  result=update.update();self.assertTrue(result['unchanged']);self.api.assert_not_called();self.build.assert_not_called()

 def test_auto_gist_sync_requires_binding_consent_and_skips_inactive_profiles(self):
  self.assertTrue(mobile_export.gist_auto_sync(self.local))
  with patch.object(mobile_export,'export') as export,patch.object(mobile_export,'sync_secret_gist') as push:
   self.assertEqual(mobile_export.sync_gist_after_rule_update(self.local)['status'],'unbound')
   mobile_export.save_gist_binding(self.local,self.plan,{'url':'https://gist.github.com/fixture/'+'a'*32,'platforms':['android']})
   self.assertEqual(mobile_export.sync_gist_after_rule_update(self.local)['status'],'disabled')
   binding=mobile_export.gist_binding(self.local,self.plan)
   mobile_export.save_gist_binding(self.local,self.plan,dict(binding,auto_sync=True))
   mobile_export.save_gist_auto_sync(self.local,False)
   self.assertEqual(mobile_export.sync_gist_after_rule_update(self.local)['status'],'disabled')
   mobile_export.save_gist_auto_sync(self.local,True)
   client.write(self.root/'profiles.yaml',dict(self.profiles,current='different-fixture'))
   self.assertEqual(mobile_export.sync_gist_after_rule_update(self.local)['status'],'inactive')
   export.assert_not_called();push.assert_not_called()

 def test_rule_update_commits_before_gist_sync_and_retries_on_no_rule_change(self):
  self.mutate_domains()
  self.build.side_effect=lambda *args:(self.wrapper(dict(self.data,**args[-1])),json.dumps(self.config),{},None)
  url='https://gist.github.com/fixture/'+'a'*32
  binding={'url':url,'platforms':['android']}
  mobile_export.save_gist_binding(self.local,self.plan,dict(binding,auto_sync=True))
  identifier='f'*32
  export_url='/api/mobile-exports/'+identifier+'/android'
  results=[]
  def push(files,target):
   self.assertEqual(target,url)
   self.assertEqual(set(files),{'android'})
   self.assertFalse((self.local/'rule-update-pending.json').exists())
   self.assertIn('+.example.cn',self.script.read_text(encoding='utf-8'))
   if not results:
    results.append('offline failure')
    raise mobile_export.ExportError('fixture sync failed')
   results.append('offline success')
   return binding.copy()
  with (patch.object(mobile_export,'export',return_value={'android':export_url}),
        patch.object(mobile_export,'sync_secret_gist',side_effect=push) as mocked,
        patch.dict(os.environ),contextlib.redirect_stdout(io.StringIO())):
   for status in ('failed','updated','unchanged'):
    exit_code=update.main([])
    report=client.load(self.local/'update-result.json')
    self.assertEqual(exit_code,0,(self.local/'update-error.log').read_text(encoding='utf-8') if exit_code else '')
    self.assertTrue(report['success'],report)
    self.assertEqual(report['mobile_gist_sync']['status'],status)
    platform=mobile_export.binding_status(self.local,self.plan,mobile_export.gist_binding(self.local,self.plan))['statuses']['android']
    self.assertEqual(platform['status'],'failed' if status=='failed' else 'current')
    self.assertEqual(bool(platform['last_success']),status!='failed')
    self.assertFalse(list((self.local/'mobile-exports').iterdir()))
   self.assertEqual(mocked.call_count,2)

 def test_mobile_gist_sync_retries_only_ios_after_partial_update(self):
  url='https://gist.github.com/fixture/'+'a'*32
  binding={'url':url,'platforms':['android','ios']}
  mobile_export.save_gist_binding(self.local,self.plan,dict(binding,auto_sync=True))
  exports='/api/mobile-exports/'+'f'*32
  geosite=self.root/'geosite.dat'
  geosite.write_bytes(b'first offline rules')

  with (patch.object(mobile_export,'export',side_effect=[
          {'android':exports+'/android','ios_error':'offline conversion failure'},
          {'ios':exports+'/ios'}, {'ios':exports+'/ios'}]) as generate,
        patch.object(mobile_export,'sync_secret_gist',return_value=binding) as upload):
   self.assertEqual(mobile_export.sync_gist_after_rule_update(self.local)['status'],'partial')
   state=mobile_export.binding_status(self.local,self.plan,mobile_export.gist_binding(self.local,self.plan))
   self.assertEqual(state['statuses']['android']['status'],'current')
   self.assertEqual(state['statuses']['ios']['status'],'failed')
   self.assertEqual(mobile_export.sync_gist_after_rule_update(self.local)['status'],'updated')
   self.assertEqual(list(upload.call_args.args[0]),['ios'])

   geosite.write_bytes(b'changed offline rules')
   state=mobile_export.binding_status(self.local,self.plan,mobile_export.gist_binding(self.local,self.plan))
   self.assertEqual(state['statuses']['android']['status'],'current')
   self.assertEqual(state['statuses']['ios']['status'],'stale')
   self.assertTrue(state['statuses']['ios']['last_success'])
   self.assertEqual(mobile_export.sync_gist_after_rule_update(self.local)['status'],'updated')
   self.assertEqual(generate.call_args.kwargs['platforms'],['ios'])
   self.assertEqual(list(upload.call_args.args[0]),['ios'])
   self.assertFalse(list((self.local/'mobile-exports').iterdir()))

 def test_changed_or_deleted_source_during_build_stops_before_reload(self):
  self.mutate_domains();source=self.root/'profiles/source.yaml';original_build=self.build.side_effect
  for remove in (False,True):
   client.write(source,{'proxies':[{'name':'Chosen'}]});before=self.snapshot_files()
   def build(*args):
    result=original_build(*args)
    if remove:source.unlink()
    else:client.write(source,{'proxies':[{'name':'Changed'}]})
    return result
   self.build.side_effect=build
   with self.subTest(remove=remove),self.assertRaises((AssertionError,FileNotFoundError)):update.update()
   self.api.assert_not_called();self.assertEqual(self.snapshot_files(),before)
   self.assertFalse((self.local/'rule-update-pending.json').exists())

 def test_legacy_chain_hop_change_during_build_stops_before_reload(self):
  self.add_chain();self.mutate_domains();before=self.snapshot_files();original_build=self.build.side_effect
  def build(*args):
   result=original_build(*args)
   client.write(self.root/'profiles/front.yaml',{'proxies':[{'name':'Front','port':7654}]})
   return result
  self.build.side_effect=build
  with self.assertRaisesRegex(AssertionError,'changed during preparation'):update.update()
  self.api.assert_not_called();self.assertEqual(self.snapshot_files(),before)

 def test_source_change_during_download_blocks_unchanged_fast_path(self):
  def download():
   client.write(self.root/'profiles/source.yaml',{'proxies':[]})
   return copy.deepcopy(self.fresh)
  self.download.side_effect=download
  with self.assertRaisesRegex(AssertionError,'changed during preparation'):update.update()
  self.api.assert_not_called();self.build.assert_not_called()

 def test_companion_new_broad_cidr_is_rejected_even_if_main_already_has_it(self):
  companion_data=copy.deepcopy(self.data);self.data['ips']=self.fresh['ips']=['1.0.0.0/8']
  self.script.write_text(self.wrapper(self.data),encoding='utf-8')
  script=self.root/'profiles/companion.js';script.write_text(self.wrapper(companion_data),encoding='utf-8')
  client.write(self.root/'profiles/other.yaml',{'proxies':[{'name':'Chosen'}]})
  self.profiles['items'] += [{'uid':'b','type':'remote','file':'other.yaml','option':{'script':'PortableClaudeOther'}},
                           {'uid':'PortableClaudeOther','type':'script','file':'companion.js'}]
  client.write(self.root/'profiles.yaml',self.profiles);before=script.read_bytes()
  for migrate in (False,True):
   with self.subTest(migrate=migrate),self.assertRaisesRegex(AssertionError,'New broad direct CIDR'):update.update(migrate)
  self.api.assert_not_called();self.build.assert_not_called();self.assertEqual(script.read_bytes(),before)

 def test_recover_only_restores_pending_transaction_and_never_downloads(self):
  self.mutate_domains();before=self.snapshot_files();self.api.side_effect=RuntimeError('offline fixture')
  with self.assertRaises(AssertionError):update.update()
  self.api.side_effect=self.controller;self.download.reset_mock();self.build.reset_mock()
  settings=self.local/'gui/settings-transactions'/('c'*32);settings.mkdir(parents=True)
  client.write(settings/'transaction.json',{'phase':'recovery_failed'})
  with patch.dict(os.environ),contextlib.redirect_stdout(io.StringIO()):self.assertEqual(update.main(['--recover-only']),0)
  self.assertEqual(self.snapshot_files(),before);self.download.assert_not_called();self.build.assert_not_called()
  result=client.load(self.local/'update-result.json');self.assertTrue(result['recovery_only'])
  self.assertNotIn('mobile_gist_sync',result)
  self.assertFalse((self.local/'rule-update-pending.json').exists())
  app=gui_server.App(local=self.local,open_browser=False,idle_exit=False)
  with patch.object(app,'task_status',return_value={'installed':False}):summary=app.update_summary()
  self.assertTrue(summary['last']['recovery_only']);self.assertTrue(summary['stale'])
  self.assertEqual(client.load(settings/'transaction.json'),{'phase':'recovery_failed'})

 def test_recovery_job_does_not_require_a_current_configuration(self):
  app=gui_server.App(local=self.local,open_browser=False,idle_exit=False)
  with patch.object(app,'configured',side_effect=AssertionError('must not inspect configuration')):
   self.assertEqual(app._validate_job({'action':'update-recover','confirm':'RECOVER-RULES'}),('update-recover',{}))
  with self.assertRaises(gui_server.ApiError):app._validate_job({'action':'update-recover','confirm':'wrong'})
  command,_=app._job_command('update-recover',{},self.local)
  self.assertIn('--recover-only',command);self.assertNotIn('--migrate-source',command)
 def test_scheduled_source_migration_stops_before_download(self):
  legacy=copy.deepcopy(self.data);legacy.pop('ruleSources');self.script.write_text(self.wrapper(legacy))
  with self.assertRaisesRegex(AssertionError,'migration requires manual'):update.update()
  self.download.assert_not_called();self.api.assert_not_called()
 def test_manual_migration_only_waives_domain_delta(self):
  legacy=copy.deepcopy(self.data);legacy.pop('ruleSources');self.script.write_text(self.wrapper(legacy))
  self.fresh['domains']+=['+.d'+str(i)+'.cn' for i in range(150)]
  result=update.update(migrate_source=True)
  self.assertTrue(result['migrated']);self.assertEqual(result['changes']['domains']['added'],150)
  self.assertEqual(client.parse_project_wrapper(self.script.read_text())[2]['domains'],self.fresh['domains'])
  self.assertEqual(client.load(self.local/'plan.json')['snapshot'],'original-preserved')
  self.assertFalse((self.local/'rule-update-pending.json').exists())
 def test_manual_migration_does_not_waive_ip_delta(self):
  legacy=copy.deepcopy(self.data);legacy.pop('ruleSources');self.script.write_text(self.wrapper(legacy))
  self.fresh['ips']=['10.0.'+str(i)+'.0/24' for i in range(150)]
  with self.assertRaisesRegex(AssertionError,'Large source delta'):update.update(True)
  self.build.assert_not_called()
 def test_even_manual_update_retains_delta_protection_after_migration(self):
  self.fresh['domains']+=['+.d'+str(i)+'.cn' for i in range(150)]
  with self.assertRaisesRegex(AssertionError,'Large source delta'):update.update(True)

 def test_confirmed_delta_only_applies_the_reviewed_candidate(self):
  self.fresh['ips']=[f'24.0.{number}.0/24' for number in range(120)]
  before=self.snapshot_files()
  with self.assertRaises(update.LargeDeltaError) as first:update.update()
  self.assertEqual(self.snapshot_files(),before)
  self.api.assert_not_called()
  self.fresh['ruleSources']['ips']['sha256']='b'*64
  with self.assertRaises(update.LargeDeltaError) as second:
   update.update(migrate_source=True,approved_review=first.exception.review_id)
  self.assertEqual(second.exception.changes,first.exception.changes)
  self.assertNotEqual(second.exception.review_id,first.exception.review_id)
  self.assertEqual(self.snapshot_files(),before)
  self.api.assert_not_called()
  result=update.update(migrate_source=True,approved_review=second.exception.review_id)
  self.assertTrue(result['large_delta_approved'])
  self.assertEqual(result['changes']['ips']['after'],120)

 def test_scheduled_update_applies_reviewed_bgp_list_contraction(self):
  self.data['ips']=[f'24.0.{number}.0/24' for number in range(120)]
  self.script.write_text(self.wrapper(self.data),encoding='utf-8')
  self.fresh['ips']=['24.0.1.0/24','24.0.121.0/24']
  self.fresh['ruleSources']['ips']['sha256']=update.BGP_ONLY_IP_SHA256
  result=update.update()
  self.assertTrue(result['success'])
  self.assertTrue(result['active_profile_reloaded'])
  self.assertNotIn('large_delta_approved',result)
  self.assertEqual(result['changes']['ips']['ipv4_added'],256)

 def test_bgp_list_exception_still_limits_new_address_coverage_and_other_lists(self):
  previous=dict(self.data,ips=[f'24.0.{number}.0/24' for number in range(120)])
  self.fresh['ruleSources']['ips']['sha256']=update.BGP_ONLY_IP_SHA256
  for new_ranges in (['24.0.128.0/20'],['2001:db8::/48']):
   with self.subTest(new_ranges=new_ranges),self.assertRaises(update.LargeDeltaError):
    update.review_changes(previous,dict(self.fresh,ips=new_ranges),False)
  with self.assertRaisesRegex(AssertionError,'Private/LAN'):
   update.review_changes(previous,dict(self.fresh,ips=['24.0.1.0/24'],privateDomains=['+.local']),False)
  with self.assertRaises(update.LargeDeltaError):
   update.review_changes(previous,dict(self.fresh,ips=['24.0.1.0/24'],
                         domains=[f'd{number}.example.cn' for number in range(120)]),False)

 def test_cidr_review_uses_new_coverage_and_rejects_genuinely_wide_ranges(self):
  previous=dict(self.data,ips=['24.0.0.0/16','24.1.0.0/17','24.1.128.0/18','24.1.192.0/19',
                               '24.1.224.0/20','24.1.240.0/21','24.1.248.0/22','24.1.252.0/23','24.1.254.0/24'])
  self.assertEqual([str(net) for net in update._uncovered_cidrs(previous['ips'],['24.0.0.0/15'])],
                   ['24.1.255.0/24'])
  update.review_changes(previous,dict(self.fresh,ips=['24.0.0.0/15']),False)
  with self.assertRaisesRegex(AssertionError,'New broad direct CIDR'):
   update.review_changes(previous,dict(self.fresh,ips=['26.0.0.0/15']),False)

 def test_gui_rejects_a_stale_review_id(self):
  app=gui_server.App(local=self.local,open_browser=False)
  client.write(self.local/'update-result.json',{'large_delta_review_required':True,'review_id':'a'*64})
  payload={'action':'update','confirm':'UPDATE-LARGE-DELTA','review_id':'b'*64}
  with self.assertRaises(gui_server.ApiError):app._validate_job(payload)
  payload['review_id']='a'*64
  self.assertEqual(app._validate_job(payload),('update',{'review_id':'a'*64}))
  self.api.assert_not_called()
 def test_lan_changes_are_never_silently_published(self):
  self.fresh['privateDomains'].append('+.test')
  with self.assertRaisesRegex(AssertionError,'Private/LAN source'):update.update(True)
  self.api.assert_not_called()
 def test_native_validation_failure_preserves_all_applied_records(self):
  self.mutate_domains();before=self.snapshot_files();self.build.side_effect=RuntimeError('native fixture failure')
  with self.assertRaises(RuntimeError):update.update()
  self.assertEqual(self.snapshot_files(),before);self.api.assert_not_called()
 def test_partial_reload_failure_restores_all_records_and_runtime(self):
  self.mutate_domains();before=self.snapshot_files();self.api.side_effect=[RuntimeError('partial reload'),{}]
  with self.assertRaisesRegex(RuntimeError,'partial reload'):update.update()
  self.assertEqual(self.snapshot_files(),before);self.assertEqual(self.api.call_count,2)
  self.assertFalse((self.local/'rule-update-pending.json').exists())
 def test_disk_publish_failure_rolls_back(self):
  self.mutate_domains();before=self.snapshot_files();original=update.atomic_bytes;failed=[]
  def write(path,value):
   if path.name=='sources.json' and not failed:failed.append(True);raise PermissionError('fixture')
   return original(path,value)
  with patch.object(update,'atomic_bytes',side_effect=write),self.assertRaises(PermissionError):update.update()
  self.assertEqual(self.snapshot_files(),before)
  self.assertFalse((self.local/'rule-update-pending.json').exists())

 def test_direct_bypass_state_rolls_back_with_active_configuration(self):
  state=self.local/'direct-bypass.json';state.write_text('before',encoding='utf-8')
  before=self.snapshot_files()
  config=dict(self.config,rules=['DOMAIN,challenges.cloudflare.com,'+client.GROUP,
                                 'DOMAIN,example.invalid,DIRECT','GEOSITE,geolocation-!cn,'+client.GROUP])
  original_controller=self.api.side_effect
  def controller(root,method,path,body=None):
   result=original_controller(root,method,path,body)
   if path=='/rules':
    result['rules'].insert(0,{'type':'Domain','payload':'challenges.cloudflare.com','proxy':client.GROUP})
   return result
  self.api.side_effect=controller
  with self.assertRaisesRegex(AssertionError,'临时直连规则与本次配置不一致'):
   update.publish(self.plan,self.profiles,'replacement',json.dumps(config),self.metadata,
                  direct_state={'groups':[]})
  self.assertEqual(state.read_text(encoding='utf-8'),'before')
  self.assertEqual(self.snapshot_files(),before)
  self.assertFalse((self.local/'rule-update-pending.json').exists())
 def test_provider_load_mismatch_rolls_back(self):
  self.mutate_domains();before=self.snapshot_files()
  def controller(root,method,path,body=None):
   if path=='/providers/rules':return {'providers':{}}
   return self.controller(root,method,path,body)
  self.api.side_effect=controller
  with self.assertRaisesRegex(AssertionError,'provider count mismatch'):update.update()
  self.assertEqual(self.snapshot_files(),before)
 def test_incomplete_rollback_is_reported_and_recovered_before_next_update(self):
  self.mutate_domains();before=self.snapshot_files();self.api.side_effect=RuntimeError('offline fixture')
  with self.assertRaisesRegex(AssertionError,'rollback incomplete') as error:update.update()
  self.assertTrue(update.failure_result(error.exception)['recovery_required'])
  self.api.side_effect=self.controller
  self.assertTrue(update.recover_pending());self.assertEqual(self.snapshot_files(),before)
  self.assertFalse((self.local/'rule-update-pending.json').exists())
 def test_committed_update_with_stale_marker_keeps_published_files(self):
  self.mutate_domains()
  update.update()
  before=self.snapshot_files()
  folder=next((self.local/'rule-updates').iterdir())
  pending=self.local/'rule-update-pending.json'
  client.write(pending,{'id':folder.name})
  self.api.reset_mock()
  self.assertTrue(update.recover_pending())
  self.assertEqual(self.snapshot_files(),before)
  self.assertFalse(pending.exists())
  self.api.assert_not_called()
 def test_committed_cleanup_refuses_later_edit(self):
  self.mutate_domains()
  update.update()
  folder=next((self.local/'rule-updates').iterdir())
  pending=self.local/'rule-update-pending.json'
  client.write(pending,{'id':folder.name})
  self.script.write_text('later edit')
  self.api.reset_mock()
  with self.assertRaisesRegex(AssertionError,'needs review'):update.recover_pending()
  self.assertTrue(pending.exists())
  self.assertEqual(self.script.read_text(),'later edit')
  self.api.assert_not_called()
 def test_recovery_refuses_later_user_edit(self):
  self.mutate_domains();self.api.side_effect=RuntimeError('fixture')
  with self.assertRaises(AssertionError):update.update()
  self.script.write_text('user change')
  self.api.reset_mock()
  with self.assertRaisesRegex(AssertionError,'needs review'):update.recover_pending()
  self.assertEqual(self.script.read_text(),'user change');self.api.assert_not_called()
 def test_skipped_association_never_downloads(self):
  self.profiles['items'][0]['option']['script']='user';client.write(self.root/'profiles.yaml',self.profiles)
  result=update.update();self.assertTrue(result['skipped']);self.download.assert_not_called()
 def test_gui_reports_skipped_results_and_only_safe_counts(self):
  app=gui_server.App(local=self.local,open_browser=False,idle_exit=False)
  with patch.object(app,'task_status',return_value={'installed':False}):
   client.write(self.local/'update-result.json',{'success':True,'skipped':True,
    'time':__import__('datetime').datetime.now().astimezone().isoformat(),
    'chain_profile_updated':True,'changes':{'domains':{'after':110189,'added':1,'removed':0,'secret':'withheld'},'unapproved':{}}})
   summary=app.update_summary()
  self.assertTrue(summary['stale']);self.assertTrue(summary['last']['skipped'])
  self.assertTrue(summary['last']['chain_profile_updated'])
  self.assertEqual(summary['last']['changes'],{'domains':{'after':110189,'added':1,'removed':0}})
  command,_=app._job_command('update',{},self.local)
  self.assertIn('--migrate-source',command)

 def add_chain(self,active=False):
  import chain_profile
  self.profiles['items'][0].update(type='remote',file='source.yaml')
  self.profiles['items'] += [{'uid':'front','type':'remote','file':'front.yaml'},
                            {'uid':'chain','type':'local','file':'chain.yaml'}]
  if active:self.profiles['current']='chain'
  client.write(self.root/'profiles.yaml',self.profiles)
  client.write(self.root/'profiles/source.yaml',{'proxies':[{'name':'Chosen'}]})
  client.write(self.root/'profiles/front.yaml',{'proxies':[{'name':'Front'}]})
  self.config['rules']=['RULE-SET,'+name+',DIRECT' for name in self.config['rule-providers']]+['MATCH,'+client.GROUP]
  for provider in self.config['rule-providers'].values():provider['type']='inline'
  self.build.side_effect=lambda *args:(self.wrapper(args[-1]),json.dumps(self.config),self.config,None)
  record={'root':str(self.root),'uid':'chain','file':'chain.yaml','source_uid':'a',
          'source_file':'source.yaml','exit_node':'Chosen','front_uid':'front',
          'front_file':'front.yaml','front_node':'Front','node':'Chain'}
  value=chain_profile.render(self.config,record,self.root,self.profiles)
  self.chain=self.root/'profiles/chain.yaml'
  self.chain.write_text(client.yaml_dumps(value,allow_unicode=True,sort_keys=False),encoding='utf-8')
  record['sha256']=chain_profile.digest(self.chain.read_bytes())
  client.write(self.local/chain_profile.REGISTRY,record)
  self.native=self.enterContext(patch.object(chain_profile,'validate_native'))
  self.enterContext(patch.object(client,'actual_core',return_value='fixture.exe'))

 def test_active_chain_is_updated_and_reloaded_with_chain_payload(self):
  self.add_chain(active=True);self.mutate_domains()
  current=client.load(self.root/'clash-verge.yaml')
  current.update(secret='fixture-controller',**{'external-controller-pipe':'fixture-pipe'})
  client.write(self.root/'clash-verge.yaml',current)
  result=update.update()
  self.assertTrue(result['chain_profile_updated']);self.assertTrue(result['active_profile_reloaded'])
  self.assertIn('chain-exit-source',client.load(self.root/'clash-verge.yaml')['proxy-providers'])
  self.assertEqual(client.load(self.root/'clash-verge.yaml')['secret'],'fixture-controller')
  self.assertEqual(client.load(self.root/'clash-verge.yaml')['external-controller-pipe'],'fixture-pipe')
  self.assertNotIn('secret',client.load(self.chain))
  self.native.assert_called_once()
  self.assertEqual(client.load(self.local/'plan.json')['snapshot'],'original-preserved')

 def test_chain_transaction_rolls_back_companion_and_registry(self):
  self.add_chain(active=True);self.mutate_domains()
  paths=[self.chain,self.local/'chain-profile.json',*self.snapshot_files()]
  before={p:p.read_bytes() for p in paths}
  original=update.atomic_bytes
  def fail(path,value):
   if path.name=='sources.json' and value!=before[path]:raise PermissionError('fixture')
   return original(path,value)
  with patch.object(update,'atomic_bytes',side_effect=fail),self.assertRaises(PermissionError):update.update()
  self.assertEqual({p:p.read_bytes() for p in paths},before)
  self.assertFalse((self.local/'rule-update-pending.json').exists())

 def test_chain_user_edit_stops_before_publication(self):
  self.add_chain();self.mutate_domains();self.chain.write_text('user edit')
  with self.assertRaisesRegex(AssertionError,'Chain profile changed'):update.update()
  self.assertEqual(self.chain.read_text(),'user edit');self.api.assert_not_called()

 def test_inactive_chain_update_preserves_another_active_subscription(self):
  self.add_chain();self.profiles['current']='another'
  client.write(self.root/'profiles.yaml',self.profiles)
  before=(self.root/'clash-verge.yaml').read_bytes();self.mutate_domains()
  result=update.update()
  self.assertTrue(result['chain_profile_updated']);self.assertFalse(result['active_profile_reloaded'])
  self.assertEqual((self.root/'clash-verge.yaml').read_bytes(),before);self.api.assert_not_called()

 def test_missing_chain_node_never_selects_a_replacement(self):
  self.add_chain();self.mutate_domains()
  client.write(self.root/'profiles/front.yaml',{'proxies':[{'name':'Other'}]})
  before=self.chain.read_bytes()
  with self.assertRaisesRegex(AssertionError,'Exact chain source node'):update.update()
  self.assertEqual(self.chain.read_bytes(),before);self.api.assert_not_called()

 def test_node_refresh_is_published_even_if_rule_lists_are_unchanged(self):
  import chain_profile
  self.add_chain()
  registry=client.load(self.local/chain_profile.REGISTRY)
  registry['source_fingerprint']=chain_profile.source_fingerprint(self.root,self.profiles,registry)
  client.write(self.local/chain_profile.REGISTRY,registry)
  result=update.update();self.assertTrue(result['unchanged']);self.build.assert_not_called()
  client.write(self.root/'profiles/front.yaml',{'proxies':[{'name':'Front','port':4321}]})
  result=update.update()
  self.assertTrue(result['chain_profile_updated']);self.assertFalse(result['unchanged'])
  self.assertEqual(client.load(self.chain)['proxy-providers']['chain-front-source']['payload'][0]['port'],4321)

if __name__=='__main__':unittest.main()
