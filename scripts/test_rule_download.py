import tempfile,threading,unittest,urllib.error
from pathlib import Path
from unittest.mock import patch,MagicMock
import client

class RuleDownload(unittest.TestCase):
 def test_four_downloads_overlap_and_publish_only_after_all_validate(self):
  barrier=threading.Barrier(4,timeout=5)
  def fetch(url):barrier.wait();return url.encode()
  counts={'domains':10001,'ips':5402,'privateDomains':31,'lanCidrs':1}
  with tempfile.TemporaryDirectory(dir=client.LOCAL) as folder:
   root=Path(folder)
   with patch.object(client,'LOCAL',root),patch.object(client,'rule_source_bytes',side_effect=fetch),patch.object(client,'parse_rule_source',side_effect=lambda name,raw:['fixture']*counts[name]):
    result=client.download_rules()
   self.assertEqual(list(result['ruleSources']),list(client.SOURCES))
   self.assertTrue((root/'sources-candidate.json').exists())
 def test_truncated_ip_source_identifies_the_list_and_preserves_candidate(self):
  counts=dict(client.RULE_SOURCE_MINIMUMS,ips=2999)
  with tempfile.TemporaryDirectory(dir=client.LOCAL) as folder:
   root=Path(folder);record=root/'sources-candidate.json';record.write_text('original')
   raw={name:b'fixture' for name in client.SOURCES}
   with patch.object(client,'LOCAL',root),patch.object(client,'parse_rule_source',side_effect=lambda name,_:['fixture']*counts[name]):
    with self.assertRaisesRegex(client.IncompleteRuleSource,'国内 IP.*2999.*3001'):
     client.download_rules(raw)
   self.assertEqual(record.read_text(),'original')
 def test_parallel_download_failure_preserves_existing_candidate(self):
  barrier=threading.Barrier(4,timeout=5)
  def fetch(url):
   barrier.wait()
   if url==client.SOURCES['ips']:raise RuntimeError('fixture failure')
   return b'fixture'
  with tempfile.TemporaryDirectory(dir=client.LOCAL) as folder:
   root=Path(folder);record=root/'sources-candidate.json';record.write_text('original')
   with patch.object(client,'LOCAL',root),patch.object(client,'rule_source_bytes',side_effect=fetch),patch.object(client,'parse_rule_source',return_value=['fixture']):
    with self.assertRaisesRegex(RuntimeError,'fixture failure'):client.download_rules()
   self.assertEqual(record.read_text(),'original')
 def test_direct_tls_failure_uses_only_loopback_proxy(self):
  with tempfile.TemporaryDirectory(dir=client.LOCAL) as folder:
   root=Path(folder);(root/'clash-verge.yaml').write_text('mixed-port: 7890\n')
   response=MagicMock();response.__enter__.return_value.read.return_value=b'fixture'
   opener=MagicMock();opener.open.side_effect=[urllib.error.URLError('TLS EOF'),OSError('TLS EOF'),response]
   with patch.object(client,'root_path',return_value=root),patch.object(client.urllib.request,'build_opener',return_value=opener),patch.object(client.urllib.request,'ProxyHandler',side_effect=lambda routes:routes) as handler:
    self.assertEqual(client.rule_source_bytes(client.SOURCES['domains']),b'fixture')
    self.assertEqual(handler.call_args.args[0],{'https':'http://127.0.0.1:7890'})
    self.assertEqual(opener.open.call_count,3)
 def test_failure_is_bounded_and_actionable(self):
  with patch.object(client,'root_path',side_effect=OSError),patch.object(client.urllib.request,'build_opener') as build:
   build.return_value.open.side_effect=urllib.error.URLError('sensitive detail')
   with self.assertRaisesRegex(RuntimeError,'规则下载失败') as error:client.rule_source_bytes(client.SOURCES['ips'])
   self.assertNotIn('sensitive detail',str(error.exception))
   self.assertEqual(build.return_value.open.call_count,2)
 def test_unknown_source_never_opens_network(self):
  with patch.object(client.urllib.request,'build_opener') as build:
   with self.assertRaises(Exception):client.rule_source_bytes('https://invalid.example/rules')
   build.assert_not_called()
 def test_oversize_is_not_retried(self):
  response=MagicMock();response.__enter__.return_value.read.return_value=b'x'*4_000_001
  with patch.object(client,'root_path',side_effect=OSError),patch.object(client.urllib.request,'build_opener') as build:
   build.return_value.open.return_value=response
   with self.assertRaisesRegex(Exception,'Oversized'):client.rule_source_bytes(client.SOURCES['ips'])
   self.assertEqual(build.return_value.open.call_count,1)
