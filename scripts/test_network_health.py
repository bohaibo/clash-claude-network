"""Offline snapshots only. No subprocess, controller, DNS or HTTP calls."""
import datetime
import io
import json
import tempfile
from pathlib import Path
import unittest
import client
import zipfile

import network_health as health


class NetworkHealth(unittest.TestCase):
    def setUp(self):
        self.now = datetime.datetime.now().astimezone()
        names = health.DRIFT + health.REGION + ('启用的 IPv6 绑定数',)
        self.current = dict(
            health={'checks': [dict(title=key, status='passed') for key in names]},
            rule_files=True, recorded_node=True, tun_simple='开启', strict_route_simple='开启', dns_protection='开启',
            dns_filter_simple='开启', firewall_state='开启',
            webrtc={'browsers': [dict(browser=key, configuration_state='已配置')
                                 for key in ['Chrome', 'Edge', 'Firefox']]})
        self.report = dict(available=True, success=True, time=self.now.isoformat(),
                           configuration_matches_current=True, source_matches_current=True,
                           coverage='full-network', stages=[dict(id=k, status='passed') for k in health.STAGES])
        self.state = dict(
            configured=True, service=dict(service='Running', core_running=True),
            baseline='original', baseline_status='reuse', snapshots=[dict(name='original', sealed=True)],
            operation=dict(pending_tun=[]), direct_bypass=dict(has_active=False),
            update=dict(last=dict(time=self.now.isoformat(), success=True)), verification=self.report,
            collection={k: dict(read_at=self.now.isoformat(), stale=False)
                        for k in ('service', 'preview', 'update')},
            preview=dict(current=self.current))

    def rows(self):
        return {item['code']: item for item in health.summarize(self.state)['rows']}

    def test_current_settings_do_not_prove_network_status(self):
        rows = self.rows()
        self.assertEqual({item['status'] for item in rows.values()}, {'ok', 'history'})
        self.assertEqual(rows['audit']['status'], 'history')
        self.report['stages'].pop()
        self.assertEqual(self.rows()['audit']['status'], 'unknown')
        self.report['success'] = False
        self.report['checks'] = [dict(title='DNS A/64/65', status='failed')]
        self.assertIn('DNS', self.rows()['audit']['detail'])
        self.report['configuration_matches_current'] = False
        self.assertEqual(self.rows()['audit']['status'], 'unknown')

    def test_exact_source_and_rule_files(self):
        with tempfile.TemporaryDirectory(dir=client.LOCAL) as temp:
            root = Path(temp)
            (root / 'profiles').mkdir()
            (root / 'profiles.yaml').write_text('items: [{uid: A, file: a.yaml}, {uid: B, file: b.yaml}]')
            file = root / 'profiles/a.yaml'
            (root / 'profiles/b.yaml').write_text('proxies: [{name: Exact}]')
            file.write_text('proxies: [{name: Other}]')
            plan = dict(node='Exact', subscription_uid='A')
            self.assertEqual(health.inventory(root, plan), dict(rule_files=False, recorded_node=False))
            for name in ['geosite.dat','geoip.dat']:
                (root / name).write_bytes(b'fixture')
            file.write_text('proxies: [{name: Exact}]')
            self.assertEqual(health.inventory(root, plan), dict(rule_files=True, recorded_node=True))
            file.write_text('proxies: [{name: Exact},{name: Exact}]')
            self.assertFalse(health.inventory(root, plan)['recorded_node'])
            file.write_text('proxies: [')
            self.assertNotIn('recorded_node', health.inventory(root, plan))

    def test_old_report_and_unrelated_failure(self):
        self.report['time'] = (self.now - datetime.timedelta(days=2)).isoformat()
        self.assertEqual(self.rows()['audit']['status'], 'warn')
        self.state['configuration_time'] = self.now.isoformat()
        self.assertEqual(self.rows()['audit']['status'], 'unknown')
        self.report['time'] = 'invalid'
        self.assertEqual(self.rows()['audit']['status'], 'unknown')

    def test_automatic_actions_and_recovery_priority(self):
        self.state['operation'].update(pending_rule_update=True, pending_tun=[{}])
        self.current.update(tun_simple='关闭', firewall_state='部分开启')
        self.current['health']['checks'][-1]['status'] = 'failed'
        self.state['service']['core_running'] = False
        self.state['direct_bypass']['cleanup_pending'] = True
        rows = self.rows()
        self.assertEqual(next(iter(rows)), 'pending_tun')
        self.assertEqual(rows['pending_tun']['action'], 'logs')
        self.assertEqual(rows['pending_rule_update']['action'], 'updates')
        self.assertEqual(rows['tun']['action'], 'overview')
        self.assertEqual(rows['ipv6']['action'], 'supplement')
        self.assertEqual(rows['firewall']['action'], 'supplement')
        self.assertEqual(rows['core']['status'], 'bad')
        self.assertEqual(rows['bypass']['action'], 'bypass')

    def test_stale_and_missing_data(self):
        self.state['collection']['preview']['error'] = 'offline'
        self.state['collection']['service']['refreshing'] = True
        self.state['collection']['update']['stale'] = True
        for key in ['service', 'core', 'tun', 'dns', 'rules', 'ipv6', 'webrtc', 'region', 'updates']:
            self.assertEqual(self.rows()[key]['status'], 'unknown')
        self.state['configured'] = False
        self.assertNotIn('tun', self.rows())
        self.state['plan'] = dict(exists=True)
        self.assertEqual(self.rows()['configuration']['status'], 'bad')

    def test_zip_rebuilds_only_fixed_values(self):
        canary = 'SENSITIVE-FIXTURE'
        private = canary + r' C:\Users\Example 203.0.113.44 https://example.invalid/?token=example'
        self.state.update(plan=dict(node=private, root=private, secret=private),
                          network_health={'rows': [private]}, log_files=[private], version=private,
                          last_run=dict(error=private), baseline=private, snapshots=[dict(name=private, sealed=True)])
        self.current.update(fixed_node=private, proxy=private, environment=private)
        self.current['health']['checks'][0].update(current=private, target=private, action=private)
        self.report.update(run_id=private, error=private, egress=dict(city=private),
                           checks=[dict(title=private, status='failed'), dict(title='Git/GitHub', status=private)])
        self.report['stages'][0]['status'] = private
        self.state['update']['last'].update(reason=private, reviews=[private])
        self.state['direct_bypass'].update(active_names=[private], groups=[private])
        with zipfile.ZipFile(io.BytesIO(health.diagnostic_zip(self.state))) as archive:
            self.assertIsNone(archive.testzip())
            self.assertEqual(set(archive.namelist()), {'diagnostics.json', 'summary.txt'})
            for name in archive.namelist():
                text = archive.read(name).decode('utf-8-sig')
                for marker in (canary, '203.0.113.44', 'example.invalid', 'Users', 'token=', 'secret'):
                    self.assertNotIn(marker, text)
            data = json.loads(archive.read('diagnostics.json'))
            self.assertEqual(data['tests']['Git/GitHub'], 'unknown')
            self.assertEqual(data['stages']['firewall-before'], 'unknown')
            self.assertEqual(data['schema'], 1)
