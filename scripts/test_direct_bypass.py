"""Offline unit tests for temporary direct bypass rules, Mihomo rendering, mobile stripping, and GUI API."""
import copy
import json
import os
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest import mock

import client
import direct_bypass
import gui_server
import mobile_export


class BypassRuntimeSettingsTests(unittest.TestCase):
    def test_preserves_verge_settings_without_replacing_protection(self):
        candidate = {'tun': {'strict-route': True}, 'rules': ['PROCESS-NAME,ExampleApp.exe,DIRECT']}
        effective = {'tun': {'mtu': 1500, 'strict-route': False}, 'unified-delay': False,
                     'external-controller-cors': {'allow-origins': []}, 'rules': []}
        client.preserve_bypass_settings(candidate, effective)
        self.assertEqual(candidate['tun'], {'strict-route': True, 'mtu': 1500})
        self.assertFalse(candidate['unified-delay'])
        self.assertEqual(candidate['external-controller-cors'], effective['external-controller-cors'])
        self.assertEqual(candidate['rules'], ['PROCESS-NAME,ExampleApp.exe,DIRECT'])


def _run_secure_main(base, data, node='Chosen'):
    script = (client.PROJECT / 'assets/secure-main.js').read_text(encoding='utf-8')
    code = (
        script
        + '\nprocess.stdout.write(JSON.stringify(secureMain('
        + json.dumps(base) + ',' + json.dumps(data) + ',' + json.dumps(node) + ',' + json.dumps(client.GROUP)
        + ')));'
    )
    node_bin = (
        os.environ.get('CCN_NODE')
        or (str(client.PROJECT / '.runtime/node/node.exe') if (client.PROJECT / '.runtime/node/node.exe').is_file() else shutil.which('node') or 'node')
    )
    result = subprocess.run([node_bin, '-e', code], capture_output=True, text=True, encoding='utf-8', check=True)
    return json.loads(result.stdout)


def _sample_base_and_data(static_exit=False):
    policy = json.loads((client.PROJECT / 'assets/claude-policy.json').read_text(encoding='utf-8'))
    data = {
        **policy,
        'domains': ['+.cn'],
        'ips': ['192.0.2.0/24'],
        'privateDomains': ['+.lan'],
        'lanCidrs': ['10.0.0.0/8'],
        'lan': ['IP-CIDR,127.0.0.0/8,DIRECT,no-resolve'],
    }
    if static_exit:
        base = {
            'proxies': [{'name': 'Chosen', 'type': 'socks5', 'server': '203.0.113.10', 'port': 1080, 'udp': False}],
            'proxy-groups': [],
            'proxy-providers': {},
            'rule-providers': {},
            'rules': ['MATCH,DIRECT'],
            'dns': {},
            'x-portable-chain': {'name': 'Chosen', 'direct': True,
                                 'static_exit': {'protocol': 'socks5', 'ip': '203.0.113.10', 'port': 1080}},
        }
        data['chainPin'] = {
            'node': 'Chosen',
            'front': None,
            'staticExit': {'type': 'socks5', 'server': '203.0.113.10', 'port': 1080, 'tls': False},
        }
    else:
        base = {
            'proxies': [
                {'name': 'Chosen', 'type': 'socks5', 'server': 'example.invalid', 'port': 1234},
                {'name': 'Keep-Unknown', 'type': 'socks5', 'server': 'unrelated.invalid', 'port': 4321},
            ],
            'proxy-groups': [{'name': 'Old', 'type': 'select', 'proxies': ['Chosen', 'DIRECT']}],
            'proxy-providers': {},
            'rule-providers': {},
            'rules': ['MATCH,DIRECT'],
        }
    return base, data


class DirectBypassTests(unittest.TestCase):
    def test_new_install_starts_without_direct_bypass_groups(self):
        with tempfile.TemporaryDirectory() as tmp:
            self.assertEqual(direct_bypass.load_state(Path(tmp))['groups'], [])

    def test_security_redlines_reject_dangerous_inputs(self):
        # IPs
        for bad_ip in (
            '0.0.0.0/0', '1.0.0.0/8', '198.20.0.0/15',
            '198.18.0.1', '198.18.1.0/24', '198.19.1.0/24',
            '160.79.104.5', '160.79.104.0/23',
            '2001:db8::1', 'not-an-ip',
        ):
            with self.assertRaises(direct_bypass.BypassError, msg=f'Should reject IP {bad_ip}'):
                direct_bypass.normalize_ip_entry(bad_ip)
        self.assertEqual(direct_bypass.normalize_ip_entry('203.0.113.42'), '203.0.113.42/32')
        self.assertEqual(direct_bypass.normalize_ip_entry('203.0.113.5/24'), '203.0.113.0/24')

        # Domains
        for bad_domain in (
            'claude.ai', 'api.claude.ai', '+.anthropic.com', '+.cloudflare.com',
            'challenges.cloudflare.com', 'com', '*.cn', '203.0.113.42', 'bad domain.com',
        ):
            with self.assertRaises(direct_bypass.BypassError, msg=f'Should reject domain {bad_domain}'):
                direct_bypass.normalize_domain_entry(bad_domain)
        self.assertEqual(direct_bypass.normalize_domain_entry('*.Example.Invalid.'), '+.example.invalid')
        self.assertEqual(direct_bypass.normalize_domain_entry('api.example.invalid'), 'api.example.invalid')

        # Processes
        for bad_proc in (
            'Claude.exe', 'claude.exe', 'chrome.exe', 'msedge.exe', 'firefox.exe',
            'verge-mihomo.exe', 'svchost.exe', 'python.exe', 'C:\\Program Files\\foo.exe',
            'example-app', '*.exe',
        ):
            with self.assertRaises(direct_bypass.BypassError, msg=f'Should reject process {bad_proc}'):
                direct_bypass.normalize_process_entry(bad_proc)
        self.assertEqual(direct_bypass.normalize_process_entry('ExampleApp.exe'), 'ExampleApp.exe')

    def test_secure_main_and_validate_with_temp_direct(self):
        base, data = _sample_base_and_data(static_exit=False)
        groups = [{'id': 'sample', 'domains': ['+.example.invalid', 'api.example.invalid'],
                   'processes': ['ExampleApp.exe']}]
        groups[0]['enabled'] = True
        groups[0]['ips'] = ['203.0.113.42/32']
        payload = direct_bypass.build_temp_direct_payload(groups)
        data['tempDirect'] = payload

        candidate = _run_secure_main(base, data)
        client.validate(candidate, base, 'Chosen')

        rules = candidate['rules']
        claude_idx = rules.index('DOMAIN,challenges.cloudflare.com,' + client.GROUP)
        foreign_idx = rules.index('GEOSITE,geolocation-!cn,' + client.GROUP)
        domain_idx = rules.index('DOMAIN-SUFFIX,example.invalid,DIRECT')
        process_idx = rules.index('PROCESS-NAME,ExampleApp.exe,DIRECT')
        ip_idx = rules.index('IP-CIDR,203.0.113.42/32,DIRECT,no-resolve')
        self.assertGreater(domain_idx, claude_idx)
        self.assertLess(domain_idx, foreign_idx)
        self.assertGreater(process_idx, claude_idx)
        self.assertLess(process_idx, foreign_idx)
        self.assertGreater(ip_idx, claude_idx)
        self.assertLess(ip_idx, foreign_idx)

        # Fake-IP filter, domestic DNS with Type 64/65 filter, and sniffer skip-domain
        self.assertIn('+.example.invalid', candidate['dns']['fake-ip-filter'])
        self.assertIn('api.example.invalid', candidate['dns']['fake-ip-filter'])
        policy_servers = candidate['dns']['nameserver-policy']['+.example.invalid']
        self.assertTrue(all('disable-qtype-64=true' in s and 'disable-qtype-65=true' in s for s in policy_servers))
        self.assertIn('+.example.invalid', candidate['sniffer']['skip-domain'])
        self.assertLess(list(candidate['dns']['nameserver-policy']).index('+.example.invalid'),
                        list(candidate['dns']['nameserver-policy']).index('geosite:geolocation-!cn'))

        # Tampering inside temporary direct section must be rejected by validate()
        tampered = copy.deepcopy(candidate)
        tampered['rules'].insert(claude_idx + 1, 'PROCESS-NAME,chrome.exe,DIRECT')
        with self.assertRaises(AssertionError):
            client.validate(tampered, base, 'Chosen')

        tampered2 = copy.deepcopy(candidate)
        tampered2['rules'].insert(claude_idx + 1, 'IP-CIDR,160.79.104.0/23,DIRECT,no-resolve')
        with self.assertRaises(AssertionError):
            client.validate(tampered2, base, 'Chosen')

    def test_static_exit_allows_udp_for_temp_direct_rules(self):
        base, data = _sample_base_and_data(static_exit=True)
        groups = [
            {
                'id': 'sample-app',
                'name': '测试分组',
                'enabled': True,
                'ips': ['203.0.113.42/32'],
                'domains': ['+.remote.example.invalid'],
                'processes': ['ExampleApp.exe'],
                'note': '',
            }
        ]
        data['tempDirect'] = direct_bypass.build_temp_direct_payload(groups)
        candidate = _run_secure_main(base, data)
        client.validate(candidate, base, 'Chosen')
        rules = candidate['rules']
        self.assertIn('PROCESS-NAME,ExampleApp.exe,DIRECT', rules)
        self.assertIn('IP-CIDR,203.0.113.42/32,DIRECT,no-resolve', rules)
        self.assertFalse(any('ExampleApp.exe' in r and 'REJECT' in r for r in rules))
        self.assertIn('NETWORK,udp,REJECT', rules)

    def test_mobile_export_strips_local_temp_direct(self):
        base, data = _sample_base_and_data(static_exit=False)
        groups = [{'id': 'sample', 'domains': ['+.example.invalid', 'api.example.invalid'],
                   'processes': ['ExampleApp.exe']}]
        groups[0]['enabled'] = True
        groups[0]['ips'] = ['203.0.113.42/32']
        data['tempDirect'] = direct_bypass.build_temp_direct_payload(groups)
        candidate = _run_secure_main(base, data)

        candidate['dns']['fake-ip-filter'] += ['example.invalid', '*.example.invalid']
        exported = mobile_export.pinned_profile(candidate, 'Chosen')
        self.assertNotIn('IP-CIDR,203.0.113.42/32,DIRECT,no-resolve', exported['rules'])
        self.assertNotIn('DOMAIN-SUFFIX,example.invalid,DIRECT', exported['rules'])
        self.assertNotIn('DOMAIN,api.example.invalid,DIRECT', exported['rules'])
        self.assertNotIn('PROCESS-NAME,ExampleApp.exe,DIRECT', exported['rules'])
        self.assertNotIn('example.invalid', exported['dns']['fake-ip-filter'])
        self.assertNotIn('*.example.invalid', exported['dns']['fake-ip-filter'])
        self.assertNotIn('+.example.invalid', exported['dns']['fake-ip-filter'])
        self.assertNotIn('api.example.invalid', exported['dns']['fake-ip-filter'])
        self.assertNotIn('+.example.invalid', exported['dns']['nameserver-policy'])
        self.assertNotIn('api.example.invalid', exported['dns']['nameserver-policy'])

    def test_flush_matching_connections_is_selective(self):
        deleted = []

        def fake_api(_root, method, path, body=None, timeout=15.0):
            if method == 'GET' and path == '/connections':
                return {
                    'connections': [
                        {'id': 'c-domain', 'metadata': {'host': 'example.invalid', 'destinationIP': '198.18.0.5', 'process': 'ExampleApp.exe'}},
                        {'id': 'c-ip', 'metadata': {'host': '', 'destinationIP': '203.0.113.42', 'process': 'dst.exe'}},
                        {'id': 'c-keep', 'metadata': {'host': 'example.org', 'destinationIP': '198.51.100.34', 'process': 'other.exe'}},
                        {'id': 'c-proc', 'metadata': {'processPath': r'C:\Program Files\Tool\helper.exe'}},
                    ]
                }
            if method == 'DELETE':
                deleted.append(path)
                return None
            return None

        retained = 'DOMAIN,example.org,DIRECT'
        payload = {'rules': ['DOMAIN-SUFFIX,example.invalid,DIRECT', 'IP-CIDR,203.0.113.42/32,DIRECT,no-resolve',
                             'PROCESS-NAME,helper.exe,DIRECT', retained]}
        count = direct_bypass.flush_matching_connections(Path('.'), {'rules': [retained]}, payload, api_fn=fake_api)
        self.assertEqual(count['closed'], 3)
        self.assertTrue(count['complete'])
        self.assertEqual(deleted, ['/connections/c-domain', '/connections/c-ip', '/connections/c-proc'])

    def test_invalid_state_is_unknown_and_preserved(self):
        with tempfile.TemporaryDirectory() as tmp:
            local = Path(tmp)
            app = gui_server.App(local=local, open_browser=False, idle_exit=False)
            path = direct_bypass.state_path(local)
            for raw in ('{', '{}', '{"version":1,"groups":[{}]}', '{"version":2,"groups":[]}'):
                path.write_text(raw, encoding='utf8')
                self.assertIsNone(app.direct_bypass_status()['has_active'])
                with self.assertRaises(gui_server.ApiError):
                    app.save_direct_bypass({'action': 'disable_all'})
                self.assertEqual(path.read_text(encoding='utf8'), raw)

    def test_retry_only_cleans_connections_without_publishing(self):
        with tempfile.TemporaryDirectory() as tmp:
            app = gui_server.App(local=Path(tmp), open_browser=False, idle_exit=False)
            state = app.direct_bypass_status()
            payload = dict(action='retry_cleanup', revision=state['revision'])
            app._cleanup_retry = (state['revision'], (Path(tmp), None, None))
            with mock.patch.object(direct_bypass, 'cleanup_result', return_value={
                    'cleanup': {'complete': True}, 'dns_flushed': True}) as cleanup:
                with self.assertRaises(gui_server.ApiError):
                    app.save_direct_bypass(dict(payload, revision='stale'))
                cleanup.assert_not_called()
                self.assertFalse(app.save_direct_bypass(payload)['state']['cleanup_pending'])
                cleanup.assert_called_once()
                with self.assertRaises(gui_server.ApiError):
                    app.save_direct_bypass(payload)

    def test_cleanup_errors_and_budget(self):
        payload = {'rules': ['DOMAIN,example.invalid,DIRECT']}
        def run(api):
            return direct_bypass.flush_matching_connections(Path('.'), payload, None, api_fn=api)
        self.assertFalse(run(mock.Mock(side_effect=TimeoutError))['complete'])
        self.assertFalse(run(mock.Mock(return_value={}))['complete'])
        snapshot = {'connections': [{'id': key, 'metadata': {'host': 'example.invalid'}} for key in ('a','b')]}
        result = run(mock.Mock(side_effect=[snapshot, OSError(), None]))
        self.assertEqual((result['closed'], result['failed']), (1, 1))
        self.assertFalse(result['complete'])
        api = mock.Mock(return_value=snapshot)
        with mock.patch.object(direct_bypass.time, 'monotonic', side_effect=[0, 100]):
            self.assertTrue(run(api)['timed_out'])
        self.assertEqual(api.call_count, 1)

    def test_deactivate_all_preserves_custom_groups(self):
        with tempfile.TemporaryDirectory() as tmp:
            local = Path(tmp)
            state = direct_bypass.load_state(local)
            state['groups'].append({
                'id': 'custom-dst',
                'name': '测试分组',
                'enabled': True,
                'ips': ['203.0.113.42/32'],
                'domains': [],
                'processes': [],
                'note': '',
            })
            state['groups'][0]['enabled'] = True
            direct_bypass.save_state(state, local)
            self.assertTrue(direct_bypass.deactivate_all(local))
            after = direct_bypass.load_state(local)
            self.assertTrue(all(not g['enabled'] for g in after['groups']))
            self.assertIn('custom-dst', [g['id'] for g in after['groups']])

    def test_gui_server_save_direct_bypass_without_plan_and_validation(self):
        with tempfile.TemporaryDirectory() as tmp:
            local = Path(tmp)
            app = gui_server.App(local=local, open_browser=False, idle_exit=False)
            summary = app.direct_bypass_status()
            self.assertFalse(summary['has_active'])

            # Valid save when unconfigured persists state cleanly without touching Clash
            groups = [{'id': 'sample-app', 'name': '示例程序', 'enabled': True,
                       'domains': ['example.invalid']}]
            res = app.save_direct_bypass({'action': 'apply', 'revision': summary['revision'], 'groups': groups})
            self.assertTrue(res['success'])
            self.assertFalse(res['applied_to_clash'])
            self.assertEqual(res['state']['active_count'], 1)

            # Reject Claude domain via API
            bad_groups = copy.deepcopy(groups)
            bad_groups[0]['domains'].append('claude.ai')
            with self.assertRaises(gui_server.ApiError) as ctx:
                app.save_direct_bypass({'action': 'apply', 'revision': res['state']['revision'], 'groups': bad_groups})
            self.assertEqual(ctx.exception.status, 400)

            # Disable all works cleanly
            for revision in (None, summary['revision']):
                with self.assertRaises(gui_server.ApiError) as conflict:
                    app.save_direct_bypass({'action': 'apply', 'groups': [], 'revision': revision})
                self.assertEqual(conflict.exception.status, 409)
                self.assertTrue(app.direct_bypass_status()['has_active'])
            res2 = app.save_direct_bypass({'action': 'disable_all', 'revision': res['state']['revision']})
            self.assertFalse(res2['state']['has_active'])


if __name__ == '__main__':
    unittest.main()
