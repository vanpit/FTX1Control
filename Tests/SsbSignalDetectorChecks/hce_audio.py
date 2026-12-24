"""Passive audio replay. Input: recorded CS16 or synchronized raw PCM. No device API."""
import csv, subprocess, time
from pathlib import Path
import numpy as np
from scipy import signal, ndimage, fft
from hce_audit import B, ROOT, OUT, CASES, rows, save, windows
from hce_extract_report import source, label

RATE=16000
AUDIO=ROOT/'audio'
AUDIO.mkdir(exist_ok=True)
FILTERS=['flat','narrow','wide','notch','contour','agc','nb','dnr']


def demod(iq,rate,center,rx,side):
    # Positive analytic baseband for either side; keep the positive audio half only.
    z=iq*np.exp(-2j*np.pi*(rx-center)/rate*np.arange(len(iq)))
    if side=='lsb': z=z.conj()
    from math import gcd
    d=gcd(RATE,rate)
    y=signal.resample_poly(z,RATE//d,rate//d)
    f=fft.fftfreq(len(y),1/RATE)
    return fft.ifft(fft.fft(y)*((f>=100)&(f<=3600))).real.astype('f')


def effect(x,kind):
    lo,hi={'narrow':(500,2200),'wide':(150,3300)}.get(kind,(300,2850))
    y=signal.sosfilt(signal.butter(5,[lo,hi],fs=RATE,btype='bandpass',output='sos'),x)
    if kind=='notch': y=signal.lfilter(*signal.iirnotch(1000,10,RATE),y)
    if kind=='contour': y-=.8*signal.sosfiltfilt(signal.butter(2,[900,1600],fs=RATE,btype='bandpass',output='sos'),y)
    if kind=='agc': y/=np.sqrt(np.maximum(np.mean(y*y)*.005,ndimage.uniform_filter1d(y*y,800)))
    if kind=='nb': y[abs(y)>4*np.std(y)]=0
    if kind=='dnr':
        f,t,z=signal.stft(y,RATE,nperseg=512,noverlap=384)
        z*=np.maximum(.1,1-np.percentile(abs(z),20,axis=1)[:,None]/np.maximum(abs(z),1e-12))
        y=signal.istft(z,RATE,nperseg=512,noverlap=384)[1][:len(x)]
    return (y/max(np.std(y),1e-10)*.1).astype('<f4')


def clips(known):
    if known:
        for path in sorted((ROOT/'blind').glob('*.cs16')):
            _,speaker,snr,truth,side=path.stem.split('-')
            rx=round(float(truth)/1000)*1000+137
            yield path.stem,path,14200000,rx,side,0,16,float(truth)
    else:
        for j,(i,hz,start,end) in enumerate(CASES,1):
            path=sorted(B.glob('HCE-IQ*/*.cs16'))[i]
            yield 'E%02d'%j,path,7100000,hz+137,'lsb',start,end,None


def prepare(known):
    manifest=[]
    reference=[]
    for name,path,center,rx,side,start,end,truth in clips(known):
        iq=np.memmap(path,'<i2','r').reshape(-1,2)[start*500000:end*500000].astype('f').view('F').ravel()
        audio=demod(iq,500000,center,rx,side)
        probe=list(windows(rows(ROOT/('probe137_'+path.stem+'.jsonl.gz'))))
        ts=[r['t']-start for r in probe if r['v']=='P' and r['b']==rx and r['t']-start>=.1]
        assert len(ts)>10
        for r in probe:
            if r['v'] in 'PAC' and r['b']==rx and r['t']-start>=.1:
                reference.append(dict(name=name,v=r['v'],t=round(r['t']-start,6),rx=rx,truth=truth,
                    state=r['state'],rf=r['locked'] if r['state'] in ('Locked','Hold') else '',
                    simple=r['simple'],winner=r['rf']))
        for kind in FILTERS if known else ['flat']:
            dest=AUDIO/(name+'_'+kind+'.f32')
            effect(audio,kind).tofile(dest)
            manifest.append('|'.join([str(dest),str(rx),side,','.join(f'{t:.6f}' for t in ts)]))
    run_engine('blind' if known else 'air',manifest,reference)


def run_engine(tag,manifest,reference):
    (AUDIO/(tag+'.txt')).write_text('\n'.join(manifest),encoding='utf8')
    save('rf-'+tag+'.csv',reference)
    with (OUT/('pcm-'+tag+'.csv')).open('w') as stream:
        print('clip,v,t,state,rf,pitch,winner,dom,us',file=stream,flush=True)
        subprocess.run(['dotnet',ROOT/'pcm/SsbSignalDetectorChecks.dll','--hce-pcm',AUDIO/(tag+'.txt')],
                       stdout=stream,check=True)


def pitch_phase(x,method,prior=None):
    # Complex correlation phase at one period measures the displacement modulo F0.
    # ACF uses the analytic samples. Cepstrum uses the real log-magnitude spectrum.
    n=len(x)
    size=fft.next_fast_len(2*n)
    z=signal.hilbert(x-x.mean())
    lags=np.arange(35,min(n//2,248))
    if method=='cep':
        log=np.log(np.maximum(abs(fft.rfft(x*np.hanning(n),size)),1e-7))
        score=fft.irfft(log,size)[lags]
    else:
        ac=fft.ifft(abs(fft.fft(z,size))**2)
        energy=np.r_[0,np.cumsum(abs(z)**2,dtype=float)]
        score=abs(ac[lags])/np.sqrt(np.maximum(1e-12,energy[n-lags]*(energy[-1]-energy[lags])))
    peaks=signal.find_peaks(score)[0]
    if not len(peaks): return None
    if method!='cep' and max(score[peaks])<.42:return None
    if method=='cep' and max(score[peaks])<.025:return None
    weights=score[peaks]/max(score[peaks])
    if prior:
        weights+=.13*np.exp(-.5*((RATE/lags[peaks]-prior)/18)**2)
    i=peaks[np.flatnonzero(weights>=.93*max(weights))[0]]
    left,middle,right=score[i-1:i+2]
    shift=np.clip(.5*(left-right)/(left+right-2*middle+1e-15),-.5,.5)
    lag=lags[i]+shift
    k=int(lag)
    delayed=(1-(lag-k))*z[k:-1]+(lag-k)*z[k+1:]
    early=z[:len(delayed)]
    cross=np.vdot(early,delayed)
    quality=abs(cross)/max(1e-12,np.linalg.norm(early)*np.linalg.norm(delayed))
    if quality<.35:return None
    f0=RATE/lag
    return f0,np.angle(cross)*f0/(2*np.pi),float(quality)


def analyze(x,ts,rx,side,ms,method):
    sign=1 if side=='usb' else -1
    grid=np.arange(-500,501,2)
    history=[]
    best=[]
    last=None
    pitch=None
    for t in ts:
        end=round(t*RATE)
        begin=end-ms*16
        if begin<0:continue
        then=time.perf_counter_ns()
        fit=pitch_phase(x[begin:end],method,pitch if method=='tracked' else None)
        pitch,off,q=fit or (None,None,0)
        if fit:
            # Each eligible origin receives the same vote, with no proximity prior.
            residual=(grid-sign*off+pitch/2)%pitch-pitch/2
            history.append((t,np.maximum(0,1-(residual/18)**2)*q,pitch))
        history=[a for a in history if t-a[0]<=3.002]
        winner=None
        lock=False
        if history:
            votes=np.sum([a[1] for a in history],axis=0)
            i=int(votes.argmax())
            winner=grid[i]
            margin=1-max(votes[abs(grid-winner)>25])/max(1e-8,votes[i])
            best=(best+[winner])[-3:]
            support=[a for a in history if a[1][i]>0]
            lock=bool(fit and abs(residual[i])<=18 and margin>=.20 and len(support)>=6
                      and len(support)>=.5*len(history) and np.ptp([a[2] for a in support])>=20
                      and len(best)==3 and np.ptp(best)<=20 and abs(winner)<500)
        else:
            best=[]
        if lock:last=(t,rx+winner)
        state='Locked' if lock else 'Hold' if last and t-last[0]<=5 else 'Acquiring'
        yield dict(t=t,pitch=pitch,phase=off,winner=rx+winner if winner is not None else None,
                   state=state,rf=last[1] if state!='Acquiring' else None,us=(time.perf_counter_ns()-then)/1000)


def alternative(known):
    tag='blind' if known else 'air'
    with (OUT/('alt-'+tag+'.csv')).open('w',newline='') as stream:
        writer=None
        for line in (AUDIO/(tag+'.txt')).read_text(encoding='utf8').splitlines():
            raw,rx,side,times=line.split('|')
            if not raw.endswith('_flat.f32'): continue
            x=np.fromfile(raw,'<f4')
            ts=list(map(float,times.split(',')))
            for ms in [20,40,60,80,100]:
                for method in ['acf','cep','tracked']:
                    for r in analyze(x,ts,int(rx),side,ms,method):
                        record=dict(clip=Path(raw).stem,v=method+str(ms),**r)
                        if writer is None:
                            writer=csv.DictWriter(stream,fieldnames=record.keys())
                            writer.writeheader()
                        writer.writerow(record)


if __name__=='__main__':
    for known in [True,False]:
        prepare(known)
        alternative(known)
