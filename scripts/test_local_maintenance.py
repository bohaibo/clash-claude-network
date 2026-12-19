"""Only generated files in disposable .local trees. No live cleanup."""
import hashlib
import json
import os
from pathlib import Path
import tempfile
import time
import unittest
from unittest.mock import patch

import client
import gui_server
import local_maintenance as lm
from operation_lock import operation_lock


class MaintenanceTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory(dir=client.LOCAL, prefix='storage-fixture-')
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.store = lm.Maintenance(self.root)
        self.token = 'a' * 32
        self.path = 'performance/' + self.token + '.123.jsonl'
        self.old = time.time() - 40 * 86400

    def file(self, name, content, age=True):
        path = self.root / name
        path.parent.mkdir(exist_ok=True, parents=True)
        path.write_text(content, encoding='utf8')
        if age:
            os.utime(path, (self.old, self.old))
        return path

    def sample(self, elapsed=100, stage='config.build', status='passed'):
        return json.dumps(dict(stage=stage, action='apply', status=status, elapsed_ms=elapsed))

    def test_stats_exclude_untrusted_labels_and_group_steps(self):
        self.file(self.path, '\n'.join([self.sample(), self.sample(500, status='failed'),
                  self.sample(1, 'fixture-private'), self.sample(float('nan')), '{invalid']))
        self.file('performance/'+self.token+'.22.steps.jsonl', self.sample(300, 'step.1', 'cancelled'))
        result = lm.inspect(self.root)
        stats = result['performance']
        self.assertEqual((stats['operations'], stats['samples'], stats['invalid']), (1, 3, 3))
        rows = {row['stage']: row for row in stats['rows']}
        self.assertEqual(rows['生成候选']['mean'], 300)
        self.assertEqual(rows['生成候选']['p95'], 500)
        self.assertEqual(rows['生成候选']['failed'], 1)
        self.assertEqual(rows['步骤 1']['cancelled'], 1)
        self.assertNotIn('fixture-private', json.dumps(result))
        self.assertNotIn(self.token, json.dumps(result))

    def test_protected_and_recent_records_never_selected(self):
        candidate = self.file(self.path, self.sample())
        protected = [self.file(name, self.sample()) for name in (
            'snapshots/first/manifest.json','baseline/manifest.json','plan.json','rule-update-pending.json',
            'rule-updates/old/transaction.json','gui/browser-profile/cache','performance/notes.jsonl',
            'browser/history','performance/'+'b'*32+'.1.jsonl')]
        protected[-1].write_text('{bad', encoding='utf8')
        os.utime(protected[-1], (self.old, self.old))
        protected.append(self.file('performance/'+'c'*32+'.4.jsonl',self.sample(),False))
        for cat in ('other', 'snapshots', '../', None):
            with self.assertRaises(ValueError):
                self.store.preview(cat,30,{})
        for days in (0,True,'30',-1):
            with self.assertRaises(ValueError):
                self.store.preview('performance',days,{})
        self.assertEqual(self.store.preview('performance',90,{})['files'],[])
        preview = self.store.preview('performance',30,{})
        self.assertEqual([f['name'] for f in preview['files']], [self.path])
        self.assertTrue(candidate.exists())
        self.assertEqual(self.store.clean(preview['token'],{})['count'],1)
        self.assertFalse(candidate.exists())
        self.assertTrue(all(p.exists() for p in protected))
        with self.assertRaises(ValueError):
            self.store.clean(preview['token'],{})

    def test_changed_contents_invalid_token_expiry_and_hardlinks(self):
        target = self.file(self.path,self.sample())
        preview = self.store.preview('performance',30,{})
        self.file(self.path,self.sample(200))
        with self.assertRaises(ValueError):
            self.store.clean(preview['token'],{})
        with self.assertRaises(ValueError):
            self.store.clean('../plan.json',{})
        preview = self.store.preview('performance',30,{})
        with patch.object(lm.time,'monotonic',return_value=time.monotonic()+301):
            with self.assertRaises(ValueError):
                self.store.clean(preview['token'],{})
        os.link(target,self.root/'pinned')
        self.assertFalse(self.store.preview('performance',30,{})['files'])
        self.assertTrue(target.exists())

    def test_console_cleanup_only_for_terminal_old_jobs(self):
        for i, status in enumerate(('running', 'unknown', 'success', 'failed')):
            folder = 'gui/jobs/'+f'{i:032x}'+'/'
            self.file(folder+'status.json',json.dumps(dict(state=status,finished='2020-01-01T00:00:00Z')),i!=3)
            self.file(folder+'console.log','private')
            self.file(folder+'events.jsonl','fixture')
        preview = self.store.preview('jobs',30,{})
        self.assertEqual(len(preview['files']),1)
        self.assertEqual(preview['files'][0]['name'],'gui/jobs/'+f'{2:032x}'+'/console.log')
        self.file('gui/jobs/'+f'{2:032x}'+'/status.json','{"state":"running"}')
        with self.assertRaises(ValueError):
            self.store.clean(preview['token'],{})

    def test_package_integrity_and_active_downloads(self):
        folder = 'packages/'+self.token+'/'
        filename = 'clash-claude-network-1.2.3-windows.zip'
        data = 'fixture'
        digest = hashlib.sha256(data.encode()).hexdigest()
        self.file(folder+filename,data)
        self.file(folder+filename+'.sha256',digest+'  '+filename)
        self.file(folder+'result.json',json.dumps(dict(id=self.token,filename=filename,sha256=digest)))
        extra = self.file(folder+'other.txt','keep')
        self.assertFalse(self.store.preview('packages',7,{self.token:True})['files'])
        preview=self.store.preview('packages',7,{})
        self.assertEqual(len(preview['files']),3)
        self.assertEqual(self.store.clean(preview['token'],{})['count'],3)
        self.assertTrue(extra.exists())

    def test_gui_requires_confirmation_lock_and_no_pending_recovery(self):
        app = gui_server.App(local=self.root,open_browser=False,idle_exit=False)
        target = self.file(self.path,self.sample())
        result = app.maintain_local(dict(action='preview', category='performance', days=30))
        payload = dict(action='clean', token=result['token'])
        with self.assertRaises(gui_server.ApiError):
            app.maintain_local(payload)
        payload['confirm']='CLEAN'
        with operation_lock(self.root):
            with self.assertRaises(gui_server.ApiError):
                app.maintain_local(payload)
        self.file('rule-update-pending.json','{}')
        with self.assertRaises(gui_server.ApiError):
            app.maintain_local(payload)
        self.assertTrue(target.exists())
