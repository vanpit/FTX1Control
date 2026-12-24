"""Audit of the *unrounded* RF decisions. All rules are causal and blind to labels."""
import base64, csv, gzip, json, math
from collections import defaultdict, Counter
import numpy as np
from hce_audit_replay import ROOT, B, CASES, MODES
from hce_extract_report import source, label, comb_hits

OUT = ROOT/'report'
OUT.mkdir(exist_ok=True)
SHIFTS = (0,137,-171)


def rows(path):
    with gzip.open(path) as f:
        for line in f:
            yield json.loads(line)


def save(name, table):
    with (OUT/name).open('w',newline='',encoding='utf-8-sig') as f:
        if table:
            w = csv.DictWriter(f, fieldnames=table[0].keys())
            w.writeheader()
            w.writerows(table)


def aliases(r):
    for i,g in enumerate(r['grids']):
        p,o = g['PitchHz'],g['OffsetHz']
        lo = math.ceil((max(-500,g['LastHz']-3250)-o)/p)
        hi = math.floor((min(500,g['FirstHz']-25)-o)/p)
        for k in range(lo,hi+1):
            yield i+1,k,r['b']+r['sign']*(o+k*p),p,g['Quality'],g['Quality']>=.82*r['grids'][0]['Quality']


def veto(r):
    g = r['gates']
    if not g:
        return ['noVotes']
    fail = [key for key,ok in g.items() if ok is False]
    if g['rawConfidence'] < g['threshold']:
        fail.append('confidence')
    if not fail and r['state']!='Locked':
        fail.append('confirmation')
    return fail


def windows(data):
    history = defaultdict(list)
    for r in data:
        if 'pub' in r:
            continue
        r['candidates'] = list(aliases(r))
        r['active'] = [x[2] for x in r['candidates'] if x[-1]]
        r['veto'] = veto(r)
        h = history[r['id'],r['v']]
        h.append(r)
        while r['t']-h[0]['t']>3.002:
            h.pop(0)
        rf = r['rf']
        r['strict'] = r['locked'] if r['state']=='Locked' else None
        r['simple'] = r['loose'] = None
        if rf is not None and r['active'] and min(abs(x-rf) for x in r['active'])<=20:
            votes = [min(abs(x-rf) for x in a['active'])<=20 for a in h if a['active']]
            stable = len(h)>=3 and all(a['rf'] is not None and abs(a['rf']-rf)<=20 for a in h[-3:])
            if stable and sum(votes)>=5 and sum(votes)>=.45*len(votes):
                r['loose'] = rf
                if r['dom']>=.15:
                    r['simple'] = rf
        yield r


def check_modes(data):
    groups = defaultdict(dict)
    for r in data:
        if 'pub' not in r:
            groups[r['id'],r['t']][r['v']] = r
    count = Counter()
    for g in groups.values():
        assert set(g)==set(MODES)
        assert g['P']['grids']==g['A']['grids']
        excluded = g['P']['gate']!='InsufficientHarmonics'
        count['n']+=1
        count['blocked']+=excluded
        for v in 'CD':
            if not excluded:
                assert g[v]['grids']==g[v.lower()]['grids']
            else:
                assert not g[v]['grids']
            count[v+'extra']+=int(excluded and bool(g[v.lower()]['grids']))
            count[v+'changed']+=int((g[v]['state']=='Locked')!=(g[v.lower()]['state']=='Locked'))
    return count


def audit_blind():
    records,errors,summary,counts,files = [],[],[],[],[]
    for shift in SHIFTS:
        prefix = f'probe{shift}_' if shift else ''
        checks = Counter()
        grouped = defaultdict(list)
        for path in sorted(ROOT.glob(prefix+'blind-*.jsonl.gz')):
            name = path.name.removeprefix(prefix).removesuffix('.jsonl.gz')
            _,speaker,snr,truth,side = name.split('-')
            truth = float(truth)
            wav = source(ROOT/'blind'/(speaker+'.wav'))
            data = list(rows(path))
            checks.update(check_modes(data))
            labels = {}
            n = 0
            for r in windows(data):
                if r['v']=='P':
                    n+=1
                t = round(r['t'],6)
                if t not in labels:
                    labels[t] = label(wav,t,.065536,False)
                f0 = labels[t]
                fits = [(g['PitchHz'],r['b']+r['sign']*g['OffsetHz'],g['Quality']) for g in r['grids']]
                phase,absolute = comb_hits(fits,truth)
                rec = dict(shift=shift,name=name,snr=snr,side=side,id=r['id'],v=r['v'],t=t,truth=truth,
                           f0=f0,comb=fits[0][0] if fits else 0,phase11=int(any(phase[:1])),
                           origin11=int(any(absolute[:1])),phase3=int(any(phase)),origin3=int(any(absolute)),
                           winner=r['rf'],strict=r['strict'],simple=r['simple'],loose=r['loose'])
                records.append(rec)
                grouped[r['v']].append(rec)
            files.append(dict(shift=shift,name=name,windows=n))
            for r in data:
                if 'pub' in r and abs(r['rf']-truth)>20:
                    errors.append(dict(shift=shift,name=name,id=r['id'],v=r['v'],rule='pub-'+r['state'],
                                       t=r['t'],rf=r['rf'],error=r['rf']-truth,f0='',comb='',aliasWav='',aliasFit=''))
        assert len([x for x in files if x['shift']==shift])==24
        counts.append(dict(shift=shift,**checks))
        for v,group in grouped.items():
            voiced = [a for a in group if a['f0']]
            for rule in ('winner','strict','simple','loose'):
                used = [a for a in group if a[rule] is not None]
                err = np.array([abs(a[rule]-a['truth']) for a in used])
                bad = [a for a in used if abs(a[rule]-a['truth'])>20]
                def alias(e,p):
                    return round(e/p) if p and round(e/p) and abs(e-round(e/p)*p)<=20 else 0
                if rule!='winner':
                    for a in bad:
                        e=a[rule]-a['truth']
                        errors.append(dict(shift=shift,name=a['name'],id=a['id'],v=v,rule=rule,t=a['t'],
                                           rf=a[rule],error=e,f0=a['f0'],comb=a['comb'],
                                           aliasWav=alias(e,a['f0']),aliasFit=alias(e,a['comb'])))
                summary.append(dict(shift=shift,v=v,rule=rule,n=len(group),voiced=len(voiced),
                    phase=sum(a['phase11'] for a in voiced),origin=sum(a['origin11'] for a in voiced),
                    used=len(used),files=len(set(a['name'] for a in used)),ok10=int(sum(err<=10)),
                    ok20=int(sum(err<=20)),bad=len(bad),badFiles=len(set(a['name'] for a in bad)),
                    wavAliases=sum(bool(alias(a[rule]-a['truth'],a['f0'])) for a in bad),
                    fitAliases=sum(bool(alias(a[rule]-a['truth'],a['comb'])) for a in bad),
                    mae=np.mean(err) if len(err) else '',p95=np.percentile(err,95) if len(err) else '',
                    worst=max(err,default='')))
    for name,table in [('validation',records),('false-locks',errors),('summary',summary),
                       ('eligibility',counts),('trials',files)]:
        save(name+'.csv',table)


if __name__=='__main__':
    audit_blind()
