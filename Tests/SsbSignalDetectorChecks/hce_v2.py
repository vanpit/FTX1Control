"""Run from repository root after building SsbSignalDetectorChecks in Release."""
import argparse
import base64
import csv
import os
from collections import Counter, defaultdict
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
import subprocess
import sys
import numpy as np
from hce_extract import group
from hce_extract_report import source, label

B = Path('bin')
D = B/'HceRfAB'
A = B/'HceAudit'
DLL = Path(__file__).parent/'bin/Release/net10.0/SsbSignalDetectorChecks.dll'
AIR = sorted(B.glob('HCE-IQ-*/*.cs16'))
ABLATE = 'P,stationary,V2,moving,full,peaks,strict,equal,prior,divide,noalias,nohold,3s,6s,18s,low,pad150,pad300,unguarded'


def truth(p):
    if p.stem[0].isdigit():
        return None
    if p.stem.startswith('blind'):
        return float(p.stem.split('-')[-2])
    return 14305036.35 if p.stem.startswith('radio') else 14200036.35


def replay(p):
    g = p.parent.name if p.parent.name in ('blind', 'v2test') else group(p)
    if g not in args.sets:
        return
    dest = args.out/g
    dest.mkdir(parents=True, exist_ok=True)
    hz = truth(p)
    options = ['lsb', '7100000', '500000'] if hz is None else [p.stem.split('-')[-1], '14200000', '500000', str(hz)]
    env = dict(os.environ, HCE_V2_AB=args.variants, HCE_V2_BUDGET=str(int(args.budget)),
               HCE_V2_MAP=str(int(args.maps)))
    with (dest/(p.stem+'.csv')).open('x') as out:
        subprocess.run(['dotnet', DLL, '--hce-iq', p, *options], env=env, stdout=out, check=True)


def report():
    tracks = defaultdict(lambda: defaultdict(list))
    voiced = Counter()
    reasons = defaultdict(Counter)
    matches = {}
    if (A/'report/segments.csv').exists():
        cases = {r['case']: r for r in csv.DictReader((A/'report/air.csv').open(encoding='utf-8-sig')) if r['v'] == 'P'}
        for s in csv.DictReader((A/'report/segments.csv').open(encoding='utf-8-sig')):
            if s['state'] == 'speech':
                c = cases[s['case']]
                matches.setdefault(c['file'], []).append((float(s['t']), float(c['hz'])))
    for g in args.sets:
        for path in sorted((args.out/g).glob('*.csv')):
            hz = truth(path)
            clocks = defaultdict(list)
            pitch = {}
            if hz:
                speaker = path.stem.split('-')[1].removeprefix('speaker')
                wav = A/g/f'{speaker}.wav' if g in ('blind','v2test') else D/f'speech/speaker{speaker}.wav'
                samples = source(wav)
            with path.open() as stream:
                for r in csv.reader(stream):
                    if r[0] != 'row' or r[1] not in variants:
                        continue
                    v, t, base, out, state, stamp = r[1], float(r[2]), float(r[4]), float(r[5]), r[6], float(r[19])
                    clocks[v].append((t, base, stamp if not args.budget else None))
                    if hz and stamp > .066 and stamp not in pitch:
                        pitch[stamp] = label(samples, stamp, .065536, path.name.startswith('stress'))
                    speech = pitch.get(stamp, 0) if hz else any(abs(t-u) <= .061 and abs(base-f) <= 550
                                                               for u,f in matches.get(path.stem, []))
                    voiced[v, 'all'] += bool(speech)
                    voiced[v, state] += bool(speech)
                    key = (g, path.stem, r[3])
                    # Counterfactual only: both leading RF hypotheses in one cell.
                    cell = None
                    if state == 'Candidate' and r[8] and r[9] and int(r[12]) >= 7 and r[7] == 'RivalTooClose':
                        if grid(float(r[8])) == grid(float(r[9])):
                            cell = grid(float(r[8]))
                    tracks[v][key].append((t, stamp, base, out, state, hz, pitch.get(stamp, 0), int(r[21]), r[7], float(r[10] or 0), cell))
            if clocks:
                assert set(clocks) == variants and all(x == next(iter(clocks.values())) for x in clocks.values())
    def pct(a, b):
        return round(100*a/b, 3) if b else None
    def med(x):
        return round(float(np.median(x)), 3) if x else None
    for v, series in tracks.items():
        first, lengths, reacq, jumps = [], [], [], []
        errors = defaultdict(list)
        count = Counter()
        for key, rows in series.items():
            previous = start = ended = last = None
            bad = acquired = False
            count['skip'] += rows[-1][7]
            for t, stamp, base, out, state, hz, f0, _, reason, fit, cell in rows:
                count['N'] += 1
                count[state] += 1
                used = state in ('Locked', 'Hold')
                if stamp != previous and stamp > 0:
                    count['fft'] += 1
                    reasons[v][reason] += 1
                    count['fresh'] += state == 'Locked'
                previous = stamp
                if used and start is None:
                    start, bad = t, False
                    if not acquired:
                        first.append(t-rows[0][0])
                        acquired = True
                    elif ended is not None:
                        reacq.append(t-ended)
                if not used and start is not None:
                    lengths.append(t-start)
                    start, ended = None, t
                if used and last is not None:
                    jumps.append(abs(out-last))
                    count['stepAlias'] += fit > 0 and abs(out-last) > 50 and abs((abs(out-last)+fit/2)%fit-fit/2) < 12
                last = out if used else None
                if hz:
                    e = abs(out-hz)
                    errors['base'].append(abs(base-hz))
                    errors['all'].append(e)
                    ok, was = grid(out) == grid(hz), grid(base) == grid(hz)
                    count['baseOk'] += was
                    count['ok'] += ok
                    count['fix'] += ok and not was
                    count['break'] += was and not ok
                    if cell is not None:
                        count['cell'] += 1
                        count['cellFix'] += not was and cell == grid(hz)
                        count['cellBreak'] += was and cell != grid(hz)
                    if used:
                        errors[state].append(e)
                        errors['used'].append(e)
                        if e > 20 and not bad:
                            count['badEpisodes'] += 1
                            bad = True
                        count['alias'+state] += f0 > 0 and e >= .5*f0 and abs((e+f0/2)%f0-f0/2) <= 12
            if start is not None:
                lengths.append(rows[-1][0]+.04-start)
        n = count['N']
        print(v, n, 'L/H/use%', *[pct(x,n) for x in (count['Locked'],count['Hold'],count['Locked']+count['Hold'])],
              'fresh/fft', count['fresh'], count['fft'], 'tracks', len(first), len(series), 'episodes', len(lengths),
              'first/duration/reacq', med(first), med(lengths), med(reacq), 'speech L/H/N', voiced[v,'Locked'],
              voiced[v,'Hold'], voiced[v,'all'], 'skip', count['skip'], 'jumps', round(max(jumps, default=0),2), count['stepAlias'])
        print('  ', reasons[v].most_common())
        if errors:
            print('  top2 raster experiment N/fixed/broken', count['cell'], count['cellFix'], count['cellBreak'])
            print('  grid base/final/fixed/broken badEpisodes aliasL/H', *(count[k] for k in
                ('baseOk','ok','fix','break','badEpisodes','aliasLocked','aliasHold')))
            for k, values in errors.items():
                a = np.array(values)
                print('  ', k, len(a), 'mean/p50/90/95/99/max', *np.round([a.mean(), *np.percentile(a,[50,90,95,99,100])],3),
                      'gt5/10/20/50/100%', *[pct(np.sum(a > x),len(a)) for x in (5,10,20,50,100)])


def grid(x):
    return int(x / 500 + .5)


def plot(path, track):
    import matplotlib.pyplot as plt
    with path.open() as stream:
        rows = list(csv.reader(stream))
    data = [r for r in rows if r[:2] == ['row','V2'] and r[3] == track]
    anchor = float(data[0][4])
    times = {float(r[19]) for r in data}
    maps = [r for r in rows if r[0] == 'map' and abs(float(r[1])-anchor) < .001 and float(r[3]) in times]
    z = np.array([np.frombuffer(base64.b64decode(r[4]), '<f8') for r in maps])
    x = np.array([float(r[3]) for r in maps])
    y = (np.arange(z.shape[1])-z.shape[1]//2)*2*int(maps[0][2])
    fig, ax = plt.subplots(figsize=(11,4.7), layout='constrained')
    im = ax.pcolormesh(x, y, z.T, cmap='inferno', shading='nearest')
    fig.colorbar(im, ax=ax, label='Suma wag')
    hz = truth(path)
    if hz:
        ax.axhline(hz-anchor, color='white', ls='--', lw=1, label='Wzorzec RF')
    for state, col, color in [('Candidate',8,'#a8b7e5'), ('Locked',5,'#24ffcb'), ('Hold',5,'#48a2ff')]:
        pts = [(float(r[2]),float(r[col])-anchor) for r in data if r[6] == state and r[col]]
        if pts:
            ax.scatter(*zip(*pts), s=14, c=color, label=state, linewidths=0, zorder=3)
    ax.set(title=f'HCE V2   /   {path.stem}   /   ID {track}', xlabel='Czas sygnału [s]',
           ylabel=f'RF względem {anchor:.2f} Hz [Hz]', ylim=(-550,550), xlim=(x[0],x[-1]))
    ax.legend(loc='upper left', ncol=4, facecolor='#191830', labelcolor='white', framealpha=.96)
    fig.savefig(path.with_suffix(f'.{track}.png'), dpi=150)


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('out', type=Path)
    parser.add_argument('sets', nargs='*')
    parser.add_argument('--variants', default='P,V2')
    parser.add_argument('--ablate', action='store_true')
    parser.add_argument('--budget', action='store_true')
    parser.add_argument('--read', action='store_true')
    parser.add_argument('--maps', action='store_true', help='include V2 evidence arrays in CSV')
    parser.add_argument('--plot', nargs=2, metavar=('CSV','TRACK'))
    args = parser.parse_args()
    if args.ablate:
        args.variants = ABLATE
    variants = set(args.variants.split(','))
    if args.plot:
        plot(Path(args.plot[0]), args.plot[1])
        sys.exit(0)
    if not args.sets:
        parser.error('Choose at least one set')
    if args.maps and args.variants != 'P,V2':
        parser.error('Map export requires P,V2')
    if not args.read:
        paths = [*AIR, *D.glob('*.cs16'), *D.glob('holdout/*.cs16'), *D.glob('validation/*.cs16'),
                 *A.glob('blind/*.cs16'), *A.glob('v2test/*.cs16')]
        with ThreadPoolExecutor(1 if args.budget else 5) as pool:
            list(pool.map(replay, paths))
    report()
