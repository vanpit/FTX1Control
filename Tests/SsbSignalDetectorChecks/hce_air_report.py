"""Generate per-emission data tables and time-aligned plots from the offline replay."""
from hce_audit import (B,ROOT,OUT,CASES,SHIFTS,MODES,Counter,rows,windows,check_modes,save,base64)
from collections import defaultdict
import numpy as np
from scipy.ndimage import gaussian_filter1d
from scipy.signal import find_peaks
import matplotlib
matplotlib.use('Agg')
import matplotlib.pyplot as plt


def measurements(path,hz,times):
    a = np.load(ROOT/(path.stem+'.npz'))
    idx = list(a['freqs']).index(hz)
    prob,power = a['prob'][idx],a['power'][idx]
    floor = np.percentile(power,10)
    vad = np.interp(times-.033,np.arange(len(prob))*.032+.016,prob)
    ratio = np.interp(times-.033,np.arange(len(power))*.1+.1,power)/floor
    snr = 10*np.log10(np.maximum(.01,ratio-1))
    iq = np.memmap(path,'<i2','r').reshape(-1,2)
    bins = np.arange(round((hz-7100000)/500000*32768),round((hz-7100000)/500000*32768)-212,-1)
    freq = hz-7100000-bins*500000/32768
    db = []
    for t in times:
        k = round(t*500000)
        x = iq[k-32768:k].astype('f').view('F').ravel()
        db.append(abs(np.fft.fft(x*np.hanning(len(x)))[bins])**2)
    db = np.array(db)
    band = db[:,(freq>=300)&(freq<=2900)]
    tone = np.max(band,axis=1)/band.sum(1)
    state = np.where(snr<2,'quiet',np.where(tone>.65,'tone',
                     np.where(vad>=.65,'speech','other')))
    return vad,snr,state,freq,10*np.log10(np.maximum(db,1e-8))


def common(series):
    a,b = series
    result = []
    for x,y in zip(a,b,strict=True):
        assert abs(x['t']-y['t'])<1e-6
        if x['simple'] is not None and y['simple'] is not None and abs(x['rf']-y['rf'])<=20:
            result.append(x['rf'])
        else:
            result.append(np.nan)
    return np.array(result)


def stable(pair,ts,speech):
    # Longest cluster of paired supports, not a held estimate. Allow short syllabic gaps.
    valid = np.flatnonzero(np.isfinite(pair)&speech)
    best = []
    for j,k in enumerate(valid):
        run = [k]
        for m in valid[j+1:]:
            if ts[m]-ts[run[-1]]>.51 or np.ptp(pair[run+[m]])>40:
                break
            run.append(m)
        if len(run)>len(best):
            best=run
    if not best:
        return 0,'',0
    return len(best),round(float(np.median(pair[best])),1),round(ts[best[-1]]-ts[best[0]],2)


def plot(name,hz,ts,states,snr,freq,db,tracks,actual):
    fig,ax=plt.subplots(6,1,figsize=(13,10),sharex=True,gridspec_kw={'height_ratios':[1,2,1.25,2,2,2]})
    fig.suptitle(f'{name}    |    LSB {hz:,} Hz    |    RF relative to channel, not truth',x=.08,ha='left',weight='bold')
    for s,c in [('speech','#00876c'),('quiet','#a3acb4'),('other','#d78a1e'),('tone','#be3e50')]:
        mask=states==s
        ax[0].scatter(ts[mask],snr[mask],s=13,color=c,label=s)
    ax[0].legend(loc='upper right',ncol=4,fontsize=8)
    ax[0].set_ylabel('SNR* [dB]')
    ax[0].set_ylim(-6,max(23,max(snr)+2))
    def mesh(a,ys,z,vmin,vmax):
        a.pcolormesh(ts,ys,z.T,shading='nearest',cmap='magma',vmin=vmin,vmax=vmax,rasterized=True)
    mesh(ax[1],freq,db,*np.percentile(db,[15,99.9]))
    ax[1].set_ylabel('LSB [Hz]')
    for r in tracks['P']:
        ax[1].scatter([r['t']]*len(r['peaks']),[hz-r['b']+p['OffsetHz'] for p in r['peaks']],
                      s=2,color='cyan',alpha=.55)
    ax[1].set_ylim(0,3200)
    for v,color in [('P','#2562bb'),('c','#d15f12'),('d','#01865d')]:
        ax[2].scatter(ts,[r['grids'][0]['PitchHz'] if r['grids'] else np.nan for r in tracks[v]],
                      s=10,label=v,c=color,alpha=.72)
    ax[2].legend(ncol=3,loc='upper right',fontsize=8)
    ax[2].set_ylabel('F0 [Hz]')
    ax[2].set_ylim(50,460)
    for r in tracks['P']:
        for g,k,x,p,q,active in r['candidates']:
            ax[3].plot(r['t'],x-hz,'.',color=['#205bac','#c86412','#1c856a'][g-1],
                       alpha=.77 if active else .17,ms=3)
    ax[3].set_ylabel('P aliases [Hz]')
    ax[3].set_ylim(-380,655)
    for a,v in zip(ax[4:],'PC'):
        z = np.array([np.frombuffer(base64.b64decode(r['votes']),'<f4') for r in tracks[v]])
        grid = tracks[v][0]['anchor']-hz-np.arange(-500,501)*2
        mesh(a,grid,z,0,max(.01,z.max()))
        for key,color in [('rf','white'),('rival','#f69ea8'),('simple','cyan'),('strict','lime')]:
            a.scatter(ts,[(r[key]-hz) if r[key] is not None else np.nan for r in tracks[v]],c=color,s=8,label=key)
        a.set_ylim(-380,655)
        a.set_ylabel(v+' votes [Hz]')
    for r in actual:
        if r['v']=='P':
            ax[3].plot(r['t'],r['b']-hz,'k|',ms=6)
    ax[-1].legend(ncol=4,fontsize=8,loc='lower right',facecolor='#384352',labelcolor='white')
    ax[-1].set_xlabel('IQ time [s]   /   probe +137 Hz   /   black ticks: standard detector')
    ax[-1].set_xlim(ts[0]-.05,ts[-1]+.05)
    fig.subplots_adjust(hspace=.16,top=.94,bottom=.06,left=.09,right=.98)
    fig.savefig(OUT/(name+'.png'),dpi=120)
    plt.close(fig)


def run():
    totals,checks,features,events,decisions,peakrows,candidates,envelopes=[],[],[],[],[],[],[],[]
    for i,path in enumerate(sorted(B.glob('HCE-IQ*/*.cs16'))):
        data={}
        for shift in SHIFTS:
            prefix=f'probe{shift}_' if shift else ''
            raw=list(rows(ROOT/(prefix+path.stem+'.jsonl.gz')))
            checks.append(dict(file=path.stem,shift=shift,**check_modes(raw)))
            if not shift:
                for r in windows(raw):
                    if r['state']=='Locked':
                        events.append(dict(file=path.stem,v=r['v'],id=r['id'],t=r['t'],base=r['b'],rf=r['locked']))
            data[shift]=[r for r in raw if 'pub' not in r and 7000000<=r['b']<=7200000]
        for num,(rec,hz,start,end) in enumerate(CASES,1):
            if rec!=i:continue
            name='E%02d'%num
            actual=[r for r in data[0] if start<=r['t']<end and abs(r['b']-hz)<=550]
            probes={s:[r for r in windows(data[s]) if r['b']==hz+s] for s in SHIFTS[1:]}
            tracks={v:[r for r in probes[137] if r['v']==v] for v in MODES}
            ts=np.array([r['t'] for r in tracks['P']])
            vad,snr,states,freq,db=measurements(path,hz,ts)
            speech=states=='speech'
            plot(name,hz,ts,states,snr,freq,db,tracks,actual)
            env=gaussian_filter1d(10*np.log10(np.mean(10**(db[speech]/10),axis=0)),4)
            peaks=find_peaks(env,distance=14,prominence=1)[0]
            best=sorted(peaks,key=lambda j:-env[j])[:3]
            for f,e in zip(freq,env):
                envelopes.append(dict(case=name,audio_hz=f,relative_db=e-max(env)))
            at=np.array([r['t'] for r in actual if r['v']=='P'])
            covered=np.array([np.any(abs(at-t)<=.065) for t in ts])
            for j,t in enumerate(ts):
                features.append(dict(case=name,t=t,vad=vad[j],snr=snr[j],state=states[j],detected=int(covered[j])))
            byv={}
            for shift,rr in [(0,actual),*probes.items()]:
                for r in rr:
                    j=np.argmin(abs(ts-r['t']))
                    info=dict(case=name,shift=shift,v=r['v'],id=r['id'],t=r['t'],base=r['b'])
                    if r['v']=='P':
                        for p in r['peaks']:
                            peakrows.append(dict(**info,rf=r['b']-p['OffsetHz'],**p))
                    for rank,k,x,f,q,on in r['candidates']:
                        candidates.append(dict(**info,rank=rank,k=k,rf=x,f0=f,quality=q,voted=int(on)))
                    g=r['gates'] or {}
                    decisions.append(dict(**info,segment=states[j],snr=snr[j],gate=r['gate'],
                        f0=r['grids'][0]['PitchHz'] if r['grids'] else None,level=r['level'],
                        winner=r['rf'],rival=r['rival'],score=g.get('max'),second=g.get('second'),
                        dominance=r['dom'],consensus=r['con'],support=r['support'],duration=r['duration'],
                        spread=r['spread'],folded=r['folded'],phase=r['phase'],unc=r['unc'],tight=g.get('tight'),
                        veto=';'.join(r['veto']),strict=r['strict'],simple=r['simple'],loose=r['loose']))
            for v in 'PACDcd':
                track=tracks[v]
                pair=common([track,[r for r in probes[-171] if r['v']==v]])
                n,center,length=stable(pair,ts,speech)
                voice=[r for r,s in zip(track,speech) if s]
                rejects=Counter(k for r in voice for k in r['veto'])
                f0=[r['grids'][0]['PitchHz'] for r in voice if r['grids']]
                totals.append(dict(case=name,file=path.stem,hz=hz,start=start,end=end,v=v,n=len(ts),
                    speech=sum(speech),quiet=sum(states=='quiet'),tone=sum(states=='tone'),other=sum(states=='other'),
                    snr50=round(float(np.median(snr[speech])),1),snr90=round(float(np.percentile(snr[speech],90)),1),
                    envelope=';'.join(str(round(freq[j])) for j in best),
                    native=sum(covered&speech),nativeLocked=sum(r['strict'] is not None for r in actual if r['v']==v),
                    nativeSimple=sum(r['simple'] is not None for r in actual if r['v']==v),
                    grids=len(f0),pitch=round(float(np.median(f0)),1) if f0 else '',
                    strict=sum(r['strict'] is not None for r in voice),simple=sum(r['simple'] is not None for r in voice),
                    both=sum(np.isfinite(pair)&speech),run=n,rf=center,span=length,
                    veto=';'.join('%s:%s'%x for x in rejects.most_common())))
            print(name,flush=True)
    for key,table in [('air',totals),('air-eligibility',checks),('segments',features),('air-locks',events),
                      ('decisions',decisions),('peaks',peakrows),('aliases',candidates),('envelopes',envelopes)]:
        save(key+'.csv',table)


if __name__=='__main__':
    run()
