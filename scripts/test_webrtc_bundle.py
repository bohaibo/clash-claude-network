"""Offline source bundle preparation and tamper tests, without any browser."""
import json
import os
import tempfile
import unittest
import subprocess
from pathlib import Path
from unittest.mock import patch
import atomic_files
import client
import webrtc_bundle as bundle


class OfflineAddonTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(dir=client.LOCAL, prefix='addon-test-')
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)

    def test_open_child_blocks_first_rename_then_same_bundle_is_published(self):
        rename = os.rename
        attempts = []
        def publish(source, target):
            attempts.append(source)
            self.assertFalse(target.exists())
            if len(attempts) == 1:
                # On Windows a reader without delete sharing blocks a parent rename.
                with (source / 'manifest.json').open('rb'):
                    return rename(source, target)
            return rename(source, target)

        with patch.object(os, 'rename', publish):
            target = bundle.prepare(self.root)
        self.assertGreaterEqual(len(attempts), 2)
        self.assertEqual(len(set(attempts)), 1)
        self.assertEqual(list(self.root.iterdir()), [target])
        self.assertEqual({p.name: p.read_bytes() for p in target.iterdir()}, bundle.payload())

    def test_persistent_denial_stops_and_cleans_staging_directory(self):
        with patch.object(os, 'rename', side_effect=PermissionError('locked')) as rename, \
             patch.object(atomic_files.time, 'sleep') as sleep:
            with self.assertRaises(PermissionError):
                bundle.prepare(self.root)
        self.assertEqual(rename.call_count, 5)
        self.assertEqual(sleep.call_count, 4)
        self.assertEqual(list(self.root.iterdir()), [])

    def test_destination_created_during_retry_is_not_overwritten(self):
        target = self.root / '1.0.0'
        def create_destination(delay):
            target.mkdir()
            (target / 'block.js').write_text('later change')

        rename = os.rename
        def publish(source, destination):
            if not destination.exists():
                raise PermissionError('busy')
            return rename(source, destination)

        with patch.object(os, 'rename', publish), patch.object(atomic_files.time, 'sleep', create_destination):
            with self.assertRaises(FileExistsError):
                bundle.prepare(self.root)
        self.assertEqual(list(self.root.iterdir()), [target])
        self.assertEqual((target / 'block.js').read_text(), 'later change')

    def test_reuses_exact_payload_and_refuses_to_replace_changed_files(self):
        target = bundle.prepare(self.root / 'destination')
        before = {p.name: (p.read_bytes(), p.stat().st_mtime_ns) for p in target.iterdir()}
        self.assertEqual(bundle.prepare(self.root / 'destination'), target)
        self.assertEqual(before, {p.name: (p.read_bytes(), p.stat().st_mtime_ns) for p in target.iterdir()})
        (target / 'block.js').write_text('later user change')
        with self.assertRaises(ValueError):
            bundle.prepare(self.root / 'destination')
        self.assertEqual((target / 'block.js').read_text(), 'later user change')

    def test_corrupt_source_never_creates_a_destination(self):
        source = self.root / 'project' / 'assets' / 'webrtc-addon'
        source.mkdir(parents=True)
        for name, raw in bundle.payload().items():
            (source / name).write_bytes(raw)
        (source / 'bundle.json').write_bytes((bundle.PROJECT / 'assets/webrtc-addon/bundle.json').read_bytes())
        (source / 'block.js').write_text('corrupted')
        destination = self.root / 'destination'
        with self.assertRaises(ValueError):
            bundle.prepare(destination, self.root / 'project')
        self.assertFalse(destination.exists())

    def test_manifest_has_no_store_update_or_remote_code(self):
        manifest = json.loads(bundle.payload()['manifest.json'])
        self.assertNotIn('update_url', manifest)
        self.assertEqual(manifest['permissions'], ['privacy'])
        self.assertEqual(manifest['content_scripts'][0]['world'], 'MAIN')
        self.assertTrue(manifest['content_scripts'][0]['all_frames'])

    def test_offline_addon_behavior(self):
        node = client.PROJECT / '.runtime/node/node.exe'
        result = subprocess.run([str(node), 'scripts/test_webrtc_addon.js'], cwd=client.PROJECT,
                                capture_output=True, text=True, timeout=15)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)


if __name__ == '__main__':
    unittest.main()
