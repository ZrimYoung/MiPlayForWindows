"""Compile MiPlay's native light/dark app icon before the app is signed."""
import argparse
import json
from pathlib import Path
import plistlib
import subprocess
import sys


ROOT = Path(__file__).resolve().parents[1]
SOURCE = ROOT / 'native/macos/Branding/AppIcon.icon'
ICON_NAME = 'AppIcon'


def run_checked(arguments):
    result = subprocess.run(arguments, capture_output=True, text=True)
    if result.returncode:
        if result.stdout:
            print(result.stdout, file=sys.stderr, end='')
        if result.stderr:
            print(result.stderr, file=sys.stderr, end='')
        raise RuntimeError(f'Icon tool failed ({result.returncode}): {arguments[0]}')
    return result.stdout


def compile_icons(output):
    output = Path(output).resolve()
    if not (SOURCE / 'icon.json').is_file():
        raise RuntimeError(f'Native app icon source is missing: {SOURCE}')
    if output == SOURCE or SOURCE in output.parents:
        raise RuntimeError('Icon build output must be outside the icon source package.')
    output.mkdir(parents=True, exist_ok=True)
    partial = output / 'AppIcon-info.plist'
    run_checked([
        'xcrun', 'actool', str(SOURCE),
        '--compile', str(output),
        '--platform', 'macosx', '--target-device', 'mac',
        '--minimum-deployment-target', '14.2',
        '--app-icon', ICON_NAME,
        '--output-partial-info-plist', str(partial),
        '--output-format', 'human-readable-text',
        '--notices', '--warnings',
    ])
    with partial.open('rb') as file:
        info = plistlib.load(file)
    if info.get('CFBundleIconName') != ICON_NAME or info.get('CFBundleIconFile') not in (ICON_NAME, ICON_NAME + '.icns'):
        raise RuntimeError('Compiled icon metadata does not identify AppIcon.')
    for filename in ('Assets.car', 'AppIcon.icns'):
        path = output / filename
        if not path.is_file() or path.stat().st_size == 0:
            raise RuntimeError(f'Compiled app icon output is missing or empty: {path}')

    rows = json.loads(run_checked(['/usr/bin/assetutil', '--info', str(output / 'Assets.car')]))
    if not isinstance(rows, list):
        raise RuntimeError('Unexpected compiled icon catalog metadata.')
    app_rows = [row for row in rows if isinstance(row, dict) and row.get('Name') == ICON_NAME]
    appearances = {row.get('Appearance') for row in app_rows if row.get('AssetType') == 'IconImageStack'}
    if not {'NSAppearanceNameAqua', 'NSAppearanceNameDarkAqua'}.issubset(appearances):
        raise RuntimeError('Compiled icon catalog is missing its native light or dark icon stack.')
    if not any(row.get('AssetType') == 'MultiSized Image' for row in app_rows):
        raise RuntimeError('Compiled icon catalog is missing its legacy multi-size icon.')
    sizes = {row.get('PixelWidth') for row in app_rows
             if row.get('AssetType') == 'Icon Image' and row.get('PixelWidth') == row.get('PixelHeight')}
    if not {32, 64, 128, 256, 512, 1024}.issubset(sizes):
        raise RuntimeError('Compiled icon catalog is missing required legacy icon sizes.')
    print(f'Compiled MiPlay icon: native light/dark stacks and legacy sizes verified in {output}')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('output', type=Path, help='The app Contents/Resources directory.')
    args = parser.parse_args()
    compile_icons(args.output)


if __name__ == '__main__':
    main()
