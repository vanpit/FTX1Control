"""Offline labels only: neither F0 nor truth is accessible to any extraction variant."""
from collections import Counter, defaultdict
from pathlib import Path
import sys
import wave
import numpy as np


def source(path):
    with wave.open(str(path)) as f:
        assert (f.getframerate(), f.getnchannels(), f.getsampwidth()) == (16000, 1, 2)
        x = np.frombuffer(f.readframes(f.getnframes()), '<i2').astype(float)
    return x / x.std()


def label(x, end, duration, stress):
    # Normalized autocorrelation of the original speech, not the demodulated IQ.
    y = x[round((end-duration)*16000):round(end*16000)].copy()
    if stress:
        y[(end-duration+np.arange(len(y))/16000) % 2.4 < .24] = 0
    y -= y.mean()
    if np.mean(y*y) < .003:
        return 0
    lags = np.arange(34, 249)
    sums = np.r_[0, np.cumsum(y*y)]
    r = np.correlate(y, y, 'full')[len(y)-1+lags]
    r /= np.sqrt(np.maximum(1e-12, sums[-1-lags]*(sums[-1]-sums[lags])))
    maxima = np.where((r[1:-1] > r[:-2]) & (r[1:-1] >= r[2:]))[0]+1
    if not len(maxima) or max(r[maxima]) < .58:
        return 0
    i = maxima[r[maxima] >= .92*max(r[maxima])][0]
    return 16000 / (lags[i]+.5*(r[i-1]-r[i+1])/(r[i-1]+r[i+1]-2*r[i]))


def unpack(field):
    return [tuple(map(float, s.split(':'))) for s in field.split(';') if s]


def comb_hits(fits, truth, tolerance=11):
    # The unshifted origin is not a resolved carrier. Never fold a selected RF estimate.
    phase = [abs((rf-truth+p/2)%p-p/2) <= tolerance for p,rf,q in fits]
    absolute = [abs(rf-truth) <= tolerance for p,rf,q in fits]
    return phase, absolute


def oracle(points, truth, f0):
    # One peak per tooth. RF fixed, pitch constrained by independent speech label.
    if len(points) < 5:
        return False
    hz, energy = np.array(points).T
    hz = np.abs(hz-truth)
    pitch = (f0*np.linspace(.97, 1.03, 31) if f0 else np.arange(65,450.01,.5))[:, None]
    order = np.rint(hz/pitch)
    ok = (order >= 1) & (np.abs(hz-order*pitch) <= 15) & (hz >= 250) & (hz <= 3000)
    for i in np.flatnonzero(ok.sum(axis=1) >= 5):
        teeth = {}
        for n, e in zip(order[i, ok[i]], energy[ok[i]]):
            teeth[n] = max(e, teeth.get(n, 0))
        if len(teeth) >= 5 and (max(teeth)-min(teeth))*pitch[i, 0] >= 600 and sum(teeth.values()) >= .18:
            return True
    return False


def report(root, logs, sets):
    counts, stages = defaultdict(Counter), Counter()
    costs, delays, errors = (defaultdict(list) for _ in range(3))
    for group in sets:
        for path in sorted((logs/group).glob('*.log')):
            air = group == 'air'
            truth = None if air else (14305036.35 if path.name.startswith('radio') else 14200036.35)
            if not air:
                speaker = path.name.split('-')[1].removeprefix('speaker')
                x = source(root / 'speech' / ('speaker'+speaker+'.wav'))
            labels, timestamps = {}, defaultdict(list)
            for line in path.open():
                row = line.strip().split(',')
                if row[0] == 'ab':
                    v = row[1]
                    for name, value in zip(['total','locked','hold','episodes','tracks','seen'],row[2:8]):
                        counts[v][name] += int(value)
                    delays[v].extend(float(a) for a in row[-2].split(';') if a)
                    errors[v].extend(float(a) for a in row[-1].split(';') if a)
                if row[0] != 'window':
                    continue
                _, v, track, t, duration, us, grids, points, state, output = row
                timestamps[v].append((track,t,duration))
                costs[v].append(float(us))
                c = counts[v]
                c['n'] += 1
                fits = unpack(grids)
                c['fit'] += bool(fits)
                c['fresh'] += state == 'Locked'
                if air:
                    c['fresh40m'] += state == 'Locked' and 7000000 <= float(output) <= 7200000
                    continue
                if t not in labels:
                    labels[t] = label(x, float(t), float(duration), path.name.startswith('stress'))
                f0 = labels[t]
                c['voiced'] += bool(f0)
                phase, absolute = comb_hits(fits, truth)
                pitch = [abs(p-f0) <= .03*f0 for p,rf,q in fits]
                first = bool(phase and phase[0])
                for k, flag in [('phase1',first),('phase3',any(phase)),
                                ('origin1',bool(absolute and absolute[0])),('origin3',any(absolute)),
                                ('phaseOnly1',first and not absolute[0]),('f0',bool(pitch and pitch[0])),
                                ('f03',any(pitch)), ('phaseAndPitch',bool(first and pitch[0]))]:
                    c[k] += flag
                    c['v'+k] += flag and bool(f0)
                if state == 'Locked' and abs(float(output)-truth)>20:
                    c['badFresh'] += 1
                    error = abs(float(output)-truth)
                    if f0 and round(error/f0) >= 1 and abs(error-round(error/f0)*f0) <= 20:
                        c['aliasFresh'] += 1
                if v != 'A':
                    continue
                compatible = oracle(unpack(points),truth,0)
                c['fixedRF'] += compatible
                c['vfixedRF'] += compatible and bool(f0)
                c['controlRF'] += oracle(unpack(points),truth+47,0)
                recover = bool(f0) and oracle(unpack(points),truth,f0)
                c['oracle'] += recover
                c['oracleControl'] += bool(f0) and oracle(unpack(points),truth+47,f0)
                c['vnoGrids'] += bool(f0) and not fits
                c['vnoPeaks'] += bool(f0) and not recover
                if not f0:
                    stages['unvoiced'] += 1
                elif first:
                    stages['accepted' if state=='Locked' and abs(float(output)-truth)<=20 else 'later'] += 1
                elif any(phase):
                    stages['alternative'] += 1
                elif not recover:
                    stages['peaks'] += 1
                elif not any(pitch):
                    stages['pitch/no fit'] += 1
                    c['noFit'] += not fits
                else:
                    stages['phase'] += 1
            if timestamps:
                assert set(timestamps) == set(logs.name.split('-')[-1])
                assert all(ts == next(iter(timestamps.values())) for ts in timestamps.values())
            else:
                print('No detections:', path.name)
    print(sets, 'phase-based stages, not absolute RF', stages)
    for v,c in counts.items():
        assert c['n'] > 0
        print(v,dict(c))
        if c['voiced']:
            fields = ['phase1','phase3','origin1','origin3','phaseOnly1','f0','f03','phaseAndPitch']
            print('all/voiced %', *fields, *[round(100*c[p+k]/c[n],2)
                for p,n in [('','n'),('v','voiced')] for k in fields])
        print('us median/p95',np.percentile(costs[v],[50,95]), 'first',np.median(delays[v]) if delays[v] else '-',
              'locked/hold %',np.round(np.array([c['locked'],c['hold']])*100/c['total'],3),
              'MAE/P95/max',np.round([np.mean(errors[v]),np.percentile(errors[v],95),max(errors[v])],3) if errors[v] else '-')


if __name__ == '__main__':
    root = Path(sys.argv[1])
    report(root,root/('windows-'+sys.argv[2]),sys.argv[3:])
