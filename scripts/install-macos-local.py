"""Install the local Mac test build at a stable path, retaining application settings."""
import argparse
import importlib.util
from pathlib import Path
import plistlib
import shutil
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[1]
DESTINATION = Path('/Applications/MiPlay.app')
LEGACY_DESTINATION = Path('/Applications/MiPlay Desktop.app')
BUNDLE_ID = 'com.zrim.miplaydesktop'


def validate(app):
    if app.is_symlink() or not app.is_dir():
        raise RuntimeError(f'Expected a regular application directory: {app}')
    with (app / 'Contents/Info.plist').open('rb') as file:
        info = plistlib.load(file)
    if info.get('CFBundleIdentifier') != BUNDLE_ID:
        raise RuntimeError('Refusing to replace an application with a different identifier.')
    return info['CFBundleShortVersionString']


def validate_installed_path(app):
    # is_symlink also rejects dangling links, for which exists() is false.
    if app.is_symlink():
        raise RuntimeError(f'Refusing to replace an application symlink: {app}')
    if app.exists():
        validate(app)


def stop_running_applications(run):
    # NSRunningApplication terminates only this bundle, without scripting the player.
    script = r'''
import AppKit
let apps = NSRunningApplication.runningApplications(withBundleIdentifier: "com.zrim.miplaydesktop")
for app in apps { guard app.terminate() else { fputs("MiPlay refused graceful shutdown\n", stderr); exit(1) } }
let deadline = Date().addingTimeInterval(12)
while apps.contains(where: { !$0.isTerminated }) && Date() < deadline {
    RunLoop.main.run(until: Date().addingTimeInterval(0.1))
}
guard apps.allSatisfy({ $0.isTerminated }) else { fputs("MiPlay is still shutting down\n", stderr); exit(1) }
'''
    run(['xcrun', 'swift', '-module-cache-path', str(Path(tempfile.gettempdir()) / 'miplay-swift-cache'), '-e', script], check=True)


def install(source, destination=DESTINATION, legacy_destination=LEGACY_DESTINATION, run=subprocess.run):
    destination, legacy_destination = Path(destination).absolute(), Path(legacy_destination).absolute()
    if destination == legacy_destination:
        raise RuntimeError('The current and legacy installation paths must be different.')
    installed_paths = (destination, legacy_destination)
    for app in installed_paths:
        validate_installed_path(app)
    requested_source = Path(source).absolute()
    source = requested_source.resolve(strict=True)
    for app in installed_paths:
        if requested_source.is_relative_to(app) or source.is_relative_to(app.resolve()):
            raise RuntimeError('Expected a test build outside the installed applications.')
    version = validate(source)
    run(['codesign', '--verify', '--deep', '--strict', str(source)], check=True)
    # Retain this directory if rollback fails: never delete the only remaining backup.
    folder = Path(tempfile.mkdtemp(prefix='.MiPlay-update-', dir=destination.parent))
    keep_backups = False
    backups = []
    installed_new = False
    try:
        stage = folder / 'new.app'
        run(['ditto', str(source), str(stage)], check=True)
        run(['codesign', '--verify', '--deep', '--strict', str(stage)], check=True)
        stop_running_applications(run)
        try:
            for index, app in enumerate(installed_paths):
                validate_installed_path(app)
                if app.exists():
                    previous = folder / f'previous-{index}.app'
                    app.rename(previous)
                    backups.append((app, previous))
            stage.rename(destination)
            installed_new = True
            run(['codesign', '--verify', '--deep', '--strict', str(destination)], check=True)
            run(['open', '-a', str(destination)], check=True)
        except BaseException as error:
            recovery_errors = []
            if installed_new:
                try:
                    if destination.is_symlink():
                        raise RuntimeError('Installation path became a symlink during update.')
                    if destination.exists():
                        shutil.rmtree(destination)
                except Exception as recovery_error:
                    recovery_errors.append(recovery_error)
            for app, previous in reversed(backups):
                try:
                    previous.rename(app)
                except Exception as recovery_error:
                    recovery_errors.append(recovery_error)
            if recovery_errors:
                keep_backups = True
                raise RuntimeError(f'Update failed and rollback was incomplete; backups retained at {folder}') from error
            raise
    finally:
        if not keep_backups:
            shutil.rmtree(folder)
    print(f'Installed and opened MiPlay {version}: {destination}')


def main():
    spec = importlib.util.spec_from_file_location('desktop_package', ROOT / 'scripts/package-desktop.py')
    package = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(package)
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--source', type=Path, default=ROOT / 'artifacts/desktop' / package.VERSION / 'osx-arm64/MiPlay.app')
    args = parser.parse_args()
    install(args.source)


if __name__ == '__main__':
    main()
