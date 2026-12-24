"""Run from repo root: python Tests/SsbSignalDetectorChecks/hce_extract.py bin/HceRfAB ABCD."""
import concurrent.futures
import os
from pathlib import Path
import subprocess
import sys


def group(path):
    if path.parent.name == 'holdout':
        return 'holdout'
    if path.name[0].isdigit():
        return 'air'
    speaker = path.name.split('-')[1].removeprefix('speaker')
    held = speaker in {'2277', '777', '7976', '84'}
    if path.name.startswith('radio'):
        if (path.parent.name == 'validation') != held:
            return 'extra'
    return 'validation' if held else 'train'


def replay(path):
    air = group(path) == 'air'
    args = ['lsb', '7100000', '500000'] if air else [
        path.stem.split('-')[-1], '14200000', '500000',
        '14305036.35' if path.name.startswith('radio') else '14200036.35']
    out = root / ('windows-' + modes) / group(path)
    out.mkdir(parents=True, exist_ok=True)
    with (out / (path.stem + '.log')).open('w') as stream:
        subprocess.run(['dotnet', root / 'extract/SsbSignalDetectorChecks.dll', '--hce-iq', path, *args],
                       stdout=stream, check=True, env=dict(os.environ, HCE_RF_AB='1', HCE_EXTRACT=modes))


if __name__ == '__main__':
    root, modes = Path(sys.argv[1]), sys.argv[2]
    paths = [*root.glob('*.cs16'), *root.glob('holdout/*.cs16'), *root.glob('validation/*.cs16'), *root.parent.glob('HCE-IQ*/*.cs16')]
    if len(sys.argv) > 3:
        paths = [p for p in paths if group(p) in sys.argv[3:]]
    with concurrent.futures.ThreadPoolExecutor(4) as pool:
        list(pool.map(replay, paths))
