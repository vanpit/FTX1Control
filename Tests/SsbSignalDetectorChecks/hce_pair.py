"""Parse a bounded capture from the opt-in paired recorder. Reject discontinuities."""
import os, struct, json, gzip, sys
from pathlib import Path
from hce_audio import (ROOT, OUT, AUDIO, RATE, np, signal, fft, effect, demod, subprocess, run_engine,
                       windows, rows, analyze, save)
from hce_air_scan import vad


def unpack(path):
    with path.open('rb') as f:
        freq=struct.unpack('<q',f.read(8))[0]
        meta=[]; streams={1:[],2:[]}; formats={1:set(),2:set()}
        while True:
            kind=struct.unpack('<i',f.read(4))[0]
            if kind==-1:
                assert struct.unpack('<i',f.read(4))[0]==0, 'dropped blocks'
                break
            t,rate,hz,session,n=struct.unpack('<qiqqi',f.read(32))
            raw=f.read(n)
            if kind==0:
                meta.append((t/freq,json.loads(raw)))
            else:
                formats[kind].add((rate,hz,session))
                streams[kind].append((t/freq,raw))
    valid=[i for i,(_,m) in enumerate(meta) if m]
    assert valid,'No confirmed RX'
    state=meta[valid[0]][1]
    assert all(m==state for _,m in meta[valid[0]:valid[-1]+1]), 'split capture at state changes'
    assert all(len(v)==1 for v in formats.values()), 'changed format or missing stream'
    (rate,ch,_),=formats[1]
    (sr,center,_),=formats[2]
    assert ch==state['vfo'] and state['mode'] in ['1','2']
    assert state['rx']==state['hz']+(state['offset'] if state['clar'] in (1,3) else 0)
    assert abs(state['rx']-center)<sr/2-4000
    start=meta[valid[0]][0]+.8
    stop=meta[valid[-1]][0]-.8
    def load(kind,rate):
        seq=streams[kind]
        times=np.array([t for t,b in seq])
        ends=np.cumsum([len(b)//4 for t,b in seq])/rate
        origin=np.median(times-ends)
        jitter=np.percentile(times-ends-origin,[1,99])
        print('stream',kind,'rate',rate,'duration',ends[-1],'clock residual p1/p99 ms',jitter*1000)
        assert np.max(np.diff(times))<.5 and np.ptp(jitter)<.25
        first=round((start-origin)*rate)
        count=int(stop-start)*rate
        assert first>=0 and first+count<=round(ends[-1]*rate)
        return b''.join(b for t,b in seq)[first*4:(first+count)*4]
    iqpath=ROOT/'live'/('stream-'+path.stem+'.cs16')
    iqpath.write_bytes(load(2,sr))
    pcm=np.frombuffer(load(1,rate),'<f4')
    assert np.isfinite(pcm).all()
    return state,sr,center,iqpath,signal.resample_poly(pcm,RATE,rate)


def align(b,c):
    # Envelope and whitened spectrogram. Positive delay means USB PCM arrives later.
    def spec(x):
        f,t,z=signal.stft(x,RATE,nperseg=1024,noverlap=944,nfft=2048)
        m=np.log(np.maximum(abs(z[45:345]),1e-10))
        return (m-m.mean(1,keepdims=True))/np.maximum(.05,m.std(1,keepdims=True))
    def fit(x,y):
        corr=signal.fftconvolve(y,x[::-1,::-1],mode='same')/x.size
        m,n=np.array(corr.shape)//2
        sl=corr[m-16:m+17,n-100:n+101]
        i,j=np.unravel_index(sl.argmax(),sl.shape)
        def delta(u,v,w):
            return .5*(u-w)/(u+w-2*v+1e-20)
        a,b=m+i-16,n+j-100
        return float((j-100+delta(*corr[a,b-1:b+2]))*.005),float((i-16+delta(*corr[a-1:a+2,b]))*RATE/2048),float(sl[i,j])
    x=spec(b);y=spec(c)
    assert x.shape==y.shape
    blocks=[fit(x[:,i:i+2000],y[:,i:i+2000]) for i in range(0,x.shape[1]-1999,2000)]
    return fit(x,y),blocks


def live(path):
    state,sr,center,iqpath,pcm=unpack(path)
    print(state)
    rx=state['rx']
    side='usb' if state['mode']=='2' else 'lsb'
    sign=1 if side=='usb' else -1
    iq=np.memmap(iqpath,'<i2','r').reshape(-1,2)
    assert len(iq)%sr==0
    def part(i):
        padding=sr//10
        a=max(0,i-padding)
        b=min(len(iq),i+sr*4+padding)
        x=demod(iq[a:b].astype('f').view('F').ravel(),sr,center,rx,side)
        j=round((i-a)*RATE/sr)
        return x[j:j+RATE*4]
    audio=effect(np.concatenate([part(i) for i in range(0,len(iq),sr*4)]),'flat')
    pcm=pcm/max(1e-9,pcm.std())*.1
    (delay,offset,corr),blocks=align(audio,pcm)
    print('delay, audio offset, correlation',delay,offset,corr,'blocks',blocks,flush=True)
    tag='live-'+path.stem
    save(tag+'-alignment.csv',[dict(block=i,delay=d,offset=f,correlation=c) for i,(d,f,c) in enumerate(blocks)])
    reliable=[(10*i+5,d) for i,(d,f,c) in enumerate(blocks) if c>.10]
    timeline=np.arange(len(pcm))/RATE
    lag=np.interp(timeline,*zip(*reliable)) if reliable else delay
    aligned=np.interp(timeline+lag,timeline,pcm,left=0,right=0).astype('f')
    prob=vad(np.stack([signal.resample_poly(x,1,2) for x in (audio,aligned)]).astype('f'))
    print('VAD seconds',np.sum(prob>.65,axis=1)*.032,'shared',sum(np.min(prob,axis=0)>.65)*.032)
    save(tag+'-vad.csv',[dict(t=i*.032,b=b,c=c) for i,(b,c) in enumerate(prob.T)])
    reference=[]
    for mode in ['actual','probe']:
        env=dict(os.environ,HCE_EXTRACT='PACDcdTU')
        if mode=='probe':
            env['HCE_PROBE']=f'{rx}:0:{len(iq)//sr}:{rx}'
        dest=ROOT/(tag+'-'+mode+'.jsonl.gz')
        with gzip.open(dest,'wb',compresslevel=2) as out:
            with subprocess.Popen(['dotnet',ROOT/'app/audit.dll','--hce-iq',iqpath,side,str(center),str(sr),str(rx)],
                                  stdout=subprocess.PIPE,env=env) as proc:
                for line in proc.stdout:
                    if line.startswith(b'{'):out.write(line)
                assert proc.wait()==0
        for r in windows(rows(dest)):
            if r['t']<.1 or r['t']>=len(iq)/sr-.5:continue
            reference.append(dict(name=mode,v=r['v'],t=round(r['t'],6),rx=rx,truth=None,state=r['state'],
                rf=r['locked'] if r['state'] in ('Locked','Hold') else '',simple=r['simple'],winner=r['rf']))
    ts=[r['t'] for r in reference if r['name']=='probe' and r['v']=='P']
    manifest=[]; alternatives=[]
    for name,x in [('B',audio),('C',aligned)]:
        dest=AUDIO/(tag+'-'+name+'_flat.f32')
        x.astype('<f4').tofile(dest)
        manifest.append('|'.join([str(dest),str(rx),side,','.join(map(str,ts))]))
        for method in ('acf','cep','tracked'):
            for ms in (20,40,60,80,100):
                for r in analyze(x,ts,rx,side,ms,method):
                    alternatives.append(dict(clip=dest.stem,v=method+str(ms),**r))
    run_engine(tag,manifest,reference)
    save('alt-'+tag+'.csv',alternatives)
    (OUT/(tag+'.json')).write_text(json.dumps(dict(state=state,rate=sr,center=center,
        delay=delay,offset=offset,rfDifference=sign*offset,corr=corr,seconds=len(audio)/RATE),indent=2))


if __name__=='__main__':
    live(Path(sys.argv[1]))
