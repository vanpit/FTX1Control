"""Matched geometry controls, peak annotations and full RF likelihood histories."""
from hce_audit import (B,ROOT,OUT,CASES,Counter,rows,windows,save,base64,np,csv,defaultdict)


def read(name):
    with (OUT/name).open(encoding='utf-8-sig') as f:
        yield from csv.DictReader(f)


def run():
    labels={(r['case'],round(float(r['t']),4)):r['state'] for r in read('segments.csv')}
    controls=[]; evidence=[]; peaks=[]; metadata=[]; weights=[]
    for i,path in enumerate(sorted(B.glob('HCE-IQ*/*.cs16'))):
        for shift in ['137','-171','F137','F-171','F0','native']:
            native=shift=='native'
            prefix='' if native else 'probe'+shift+'_'
            grouped=defaultdict(list)
            for r in windows(rows(ROOT/(prefix+path.stem+'.jsonl.gz'))):
                if r['v'] not in 'PACD':continue
                for j,(idx,hz,a,b) in enumerate(CASES,1):
                    if i!=idx:continue
                    if native:
                        if not (a<=r['t']<b and abs(r['b']-hz)<=550):continue
                    elif r['b']!=hz+int(shift.lstrip('F')):continue
                    name=f'E{j:02d}'
                    state=labels.get((name,round(r['t'],4)))
                    grouped[name,r['v']].append((r,state))
                    if shift in ('137','-171','native'):
                        metadata.append(dict(case=name,probe=shift,v=r['v'],id=r['id'],t=r['t'],
                                             anchor=r['anchor'],step=2*r['sign']))
                        weights.append(np.frombuffer(base64.b64decode(r['votes']),'<f4'))
                    if shift=='137' and r['v']=='P':
                        for p in r['peaks']:
                            if not r['grids']:continue
                            g=r['grids'][0]
                            k=round((p['OffsetHz']-g['OffsetHz'])/g['PitchHz'])
                            residual=p['OffsetHz']-g['OffsetHz']-k*g['PitchHz']
                            if abs(residual)<=15:
                                peaks.append(dict(case=name,t=r['t'],state=state,rf=r['b']-p['OffsetHz'],
                                    audio=hz-r['b']+p['OffsetHz'],f0=g['PitchHz'],tooth=k,
                                    residual=residual,energy=p['Power'],snr=p['SnrDb']))
            for (name,v),series in grouped.items():
                voice=[r for r,s in series if s=='speech']
                controls.append(dict(case=name,probe=shift,v=v,n=len(series),speech=len(voice),
                    locked=sum(r['strict']!=None for r,s in series),
                    speechLocked=sum(r['strict']!=None for r in voice),fits=sum(bool(r['grids']) for r in voice)))
                if shift!='137':continue
                hist=np.sum([np.frombuffer(base64.b64decode(r['votes']),'<f4') for r in voice],axis=0)
                axis=voice[0]['anchor']-2*np.arange(-500,501)
                hist[abs(axis-voice[0]['anchor'])>500]=0
                ix=hist.argmax(); x=axis[ix]; top=hist[ix]
                hist[abs(axis-x)<=20]=0
                iy=hist.argmax()
                good=[r for r in voice if r['rf'] and abs(r['rf']-x)<=20 and r['dom']>=.2 and r['support']>=5]
                evidence.append(dict(case=name,v=v,top=x,second=axis[iy],ratio=round(hist[iy]/top,3),
                    strong=len(good),rejected=sum(r['strict']==None for r in good),
                    veto=';'.join(f'{k}:{n}' for k,n in Counter(k for r in good for k in r['veto']).most_common())))
    np.savez_compressed(OUT/'votes.npz',likelihood=np.array(weights))
    for k,data in [('controls',controls),('evidence',evidence),('teeth',peaks),('votes-index',metadata)]:
        save(k+'.csv',data)


def whole_clip():
    # Post-hoc diagnostic only: same total of overlapping likelihoods, no clean speech labels.
    results=[]
    for shift in (137,-171):
        for path in sorted(ROOT.glob(f'probe{shift}_blind-*.jsonl.gz')):
            name=path.name.split('_')[1].removesuffix('.jsonl.gz')
            truth=float(name.split('-')[3])
            sums=defaultdict(list)
            for r in rows(path):
                if 'pub' in r or not r['votes']:continue
                axis=r['anchor']+2*r['sign']*np.arange(-500,501)
                w=np.frombuffer(base64.b64decode(r['votes']),'<f4')
                for end in (3,6,9,12,16):
                    if r['t']<=end:sums[r['v'],end].append(w)
            for (v,end),frames in sums.items():
                total=np.sum(frames,axis=0)
                total[abs(axis-axis[500])>500]=0
                if total.max()<=0:continue
                x=axis[total.argmax()]
                dominance=1-total[abs(axis-x)>20].max()/total.max()
                results.append(dict(name=name,shift=shift,v=v,end=end,rf=x,error=x-truth,dominance=dominance))
    save('whole-clip.csv',results)


if __name__=='__main__':
    run()
    whole_clip()
