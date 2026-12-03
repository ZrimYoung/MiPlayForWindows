"""Exercise installation transactions in temporary directories; no macOS apps are touched."""
import importlib.util
from pathlib import Path
import plistlib
import shutil
import subprocess
import tempfile
import unittest
from unittest.mock import patch


ROOT = Path(__file__).resolve().parents[1]
SPEC = importlib.util.spec_from_file_location('install_macos_local', ROOT / 'scripts/install-macos-local.py')
INSTALLER = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(INSTALLER)


class InstallationTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.apps = self.root / 'Applications'
        self.apps.mkdir()
        self.destination = self.apps / 'MiPlay.app'
        self.legacy = self.apps / 'MiPlay Desktop.app'
        self.source = self.make_app(self.root / 'build/MiPlay.app', '0.6.9')
        self.commands = []

    def make_app(self, path, version, bundle_id=INSTALLER.BUNDLE_ID):
        (path / 'Contents').mkdir(parents=True)
        with (path / 'Contents/Info.plist').open('wb') as file:
            plistlib.dump({'CFBundleIdentifier': bundle_id, 'CFBundleShortVersionString': version}, file)
        (path / 'Contents/version.txt').write_text(version)
        return path

    def fake_process(self, command, check):
        self.commands.append(command)
        if command[0] == 'ditto':
            shutil.copytree(command[1], command[2])
        return subprocess.CompletedProcess(command, 0)

    def install(self, run=None, source=None):
        INSTALLER.install(source or self.source, self.destination, self.legacy, run or self.fake_process)

    def assert_clean_transaction(self):
        self.assertEqual([], list(self.apps.glob('.MiPlay-update-*')))

    def test_migrates_legacy_install_and_leaves_settings_unchanged(self):
        self.make_app(self.legacy, '0.6.8')
        settings = self.root / 'settings.json'
        settings.write_text('{"audioSource":{"mode":"system"}}')
        self.install()
        self.assertEqual('0.6.9', INSTALLER.validate(self.destination))
        self.assertFalse(self.legacy.exists())
        self.assertEqual('0.6.9', INSTALLER.validate(self.source))
        self.assertEqual('{"audioSource":{"mode":"system"}}', settings.read_text())
        self.assertEqual(['open', '-a', str(self.destination)], self.commands[-1])
        self.assert_clean_transaction()

    def test_replaces_current_named_install(self):
        self.make_app(self.destination, '0.6.8')
        self.install()
        self.assertEqual('0.6.9', INSTALLER.validate(self.destination))
        self.assertFalse(self.legacy.exists())
        self.assert_clean_transaction()

    def test_coexisting_current_and_legacy_installations_are_consolidated(self):
        self.make_app(self.destination, '0.6.7')
        self.make_app(self.legacy, '0.6.8')
        self.install()
        self.assertEqual('0.6.9', INSTALLER.validate(self.destination))
        self.assertFalse(self.legacy.exists())
        self.assert_clean_transaction()

    def test_open_failure_restores_both_original_paths(self):
        self.make_app(self.destination, '0.6.7')
        self.make_app(self.legacy, '0.6.8')

        def failing_open(command, check):
            self.fake_process(command, check)
            if command[0] == 'open':
                raise subprocess.CalledProcessError(1, command)

        with self.assertRaises(subprocess.CalledProcessError):
            self.install(run=failing_open)
        self.assertEqual('0.6.7', INSTALLER.validate(self.destination))
        self.assertEqual('0.6.8', INSTALLER.validate(self.legacy))
        self.assert_clean_transaction()

    def test_second_backup_failure_restores_already_moved_current_app(self):
        self.make_app(self.destination, '0.6.7')
        self.make_app(self.legacy, '0.6.8')
        original_rename = Path.rename

        def failing_legacy_backup(path, target):
            if path == self.legacy:
                raise OSError('Simulated legacy backup failure')
            return original_rename(path, target)

        with patch.object(Path, 'rename', failing_legacy_backup):
            with self.assertRaises(OSError):
                self.install()
        self.assertEqual('0.6.7', INSTALLER.validate(self.destination))
        self.assertEqual('0.6.8', INSTALLER.validate(self.legacy))
        self.assert_clean_transaction()

    def test_wrong_bundle_at_either_installed_path_fails_before_commands(self):
        for path in (self.destination, self.legacy):
            with self.subTest(path=path):
                self.make_app(path, 'other', 'com.example.unrelated')
                with self.assertRaises(RuntimeError):
                    self.install()
                self.assertTrue(path.exists())
                self.assertEqual([], self.commands)
                shutil.rmtree(path)

    def test_installed_symlinks_are_rejected_including_dangling_links(self):
        for path in (self.destination, self.legacy):
            for target in (self.source, self.root / 'missing.app'):
                with self.subTest(path=path, target=target):
                    path.symlink_to(target, target_is_directory=True)
                    with self.assertRaises(RuntimeError):
                        self.install()
                    self.assertTrue(path.is_symlink())
                    self.assertEqual([], self.commands)
                    path.unlink()

    def test_sources_inside_either_installation_are_rejected(self):
        for path in (self.destination, self.legacy):
            with self.subTest(path=path):
                self.make_app(path, '0.6.8')
                nested = self.make_app(path / 'Contents/nested.app', '0.6.9')
                for source in (path, nested):
                    with self.assertRaises(RuntimeError):
                        self.install(source=source)
                self.assertEqual('0.6.8', INSTALLER.validate(path))
                self.assertEqual([], self.commands)
                shutil.rmtree(path)

    def test_source_alias_to_installed_app_is_rejected(self):
        self.make_app(self.destination, '0.6.8')
        alias = self.root / 'alias.app'
        alias.symlink_to(self.destination, target_is_directory=True)
        with self.assertRaises(RuntimeError):
            self.install(source=alias)
        self.assertEqual([], self.commands)
        self.assertEqual('0.6.8', INSTALLER.validate(self.destination))

    def test_stage_signature_failure_does_not_stop_or_move_apps(self):
        self.make_app(self.legacy, '0.6.8')

        def failing_stage_check(command, check):
            self.fake_process(command, check)
            if command[0] == 'codesign' and command[-1].endswith('/new.app'):
                raise subprocess.CalledProcessError(1, command)

        with self.assertRaises(subprocess.CalledProcessError):
            self.install(run=failing_stage_check)
        self.assertFalse(self.destination.exists())
        self.assertEqual('0.6.8', INSTALLER.validate(self.legacy))
        self.assertFalse(any(command[0] in ('xcrun', 'open') for command in self.commands))
        self.assert_clean_transaction()

    def test_rollback_failure_keeps_only_remaining_backup(self):
        self.make_app(self.destination, '0.6.7')
        self.make_app(self.legacy, '0.6.8')
        original_rename = Path.rename

        def failing_legacy_restore(path, target):
            if path.name == 'previous-1.app':
                raise OSError('Simulated restore failure')
            return original_rename(path, target)

        def failing_open(command, check):
            self.fake_process(command, check)
            if command[0] == 'open':
                raise subprocess.CalledProcessError(1, command)

        with patch.object(Path, 'rename', failing_legacy_restore):
            with self.assertRaisesRegex(RuntimeError, 'backups retained at'):
                self.install(run=failing_open)
        self.assertEqual('0.6.7', INSTALLER.validate(self.destination))
        folders = list(self.apps.glob('.MiPlay-update-*'))
        self.assertEqual(1, len(folders))
        self.assertEqual('0.6.8', INSTALLER.validate(folders[0] / 'previous-1.app'))
        self.assertFalse(self.legacy.exists())


if __name__ == '__main__':
    unittest.main()
