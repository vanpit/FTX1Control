"""Cross-check the diagnostic export without requesting a device or modifying fixtures."""
from collections import Counter
import csv
import numpy as np
from hce_audit import B, ROOT, OUT, rows, comb_hits
from hce_controls import read
from hce_extract_report import unpack


def check():
    assert comb_hits([(115,7115115,1),(115,7115001,1)],7115000)==([True,True],[False,True])
    n=0
    for log in sorted((B/'HceRfAB/windows-ABCD/air').glob('*.log')):
        old={}
        for fields in csv.reader(log.open()):
            if fields[0]=='window' and fields[1] in 'ACD':
                old[fields[1],int(fields[2]),float(fields[3])]=fields
        for r in rows(ROOT/(log.stem+'.jsonl.gz')):
            if 'pub' in r or r['v'] not in 'ACD':continue
            f=old.pop((r['v'],r['id'],round(r['t'],6)))
            assert (f[8]=='Locked')==(r['state']=='Locked')
            if f[8]=='Locked':assert abs(float(f[9])-r['locked'])<.00001
            for (p,rf,q),g in zip(unpack(f[6]),r['grids'],strict=True):
                assert abs(p-g['PitchHz'])<1e-6 and abs(rf-r['b']-r['sign']*g['OffsetHz'])<1e-6
                assert abs(q-g['Quality'])<.0001
            n+=1
        assert not old
    assert n==3*10482
    print(n,'archived window/grids/LOCKED matches')
    votes=np.load(OUT/'votes.npz')['likelihood']
    index=list(read('votes-index.csv'))
    assert len(index)==len(votes) and votes.shape[1]==1001
    assert np.isfinite(votes).all()
    assert len(set(r['case'] for r in index))==10
    for r in read('air.csv'):
        assert sum(int(r[k]) for k in ('speech','quiet','tone','other'))==int(r['n'])
    tally=Counter()
    for r in read('pcm-blind.csv'):
        if r['v']!='C' or not r['clip'].endswith('_flat') or r['state']!='Locked':continue
        truth=float(r['clip'].split('-')[3])
        rx=round(truth/1000)*1000+137
        assert abs(float(r['rf'])-truth)<=20
        assert (float(r['rf'])-rx)*(truth-rx)>0
        tally[r['clip'].split('-')[-1].split('_')[0],int(truth>rx)]+=1
    assert len(tally)==4
    print('Signed USB/LSB decisions',tally)
    for table in ['summary.csv','audio-blind-metrics.csv']:
        for r in read(table):
            assert int(r['ok20'])+int(r['bad'])==int(r.get('used',r.get('locked')))
    print('Export and error counts OK')


if __name__=='__main__':
    check()
