"""Join the paired windows; agreement is a selection, never an average."""
from collections import defaultdict, Counter
import csv, json
from hce_audio import OUT, ROOT, AUDIO, np, save, source, label


def read(name):
    with (OUT/name).open(encoding='utf-8-sig') as f:
        yield from csv.DictReader(f)


def summarize(tag):
    known=tag=='blind'
    live=tag.startswith('live')
    metadata=json.loads((OUT/(tag+'.json')).read_text()) if live else {}
    groups=defaultdict(list)
    refs={}
    for r in read('rf-'+tag+'.csv'):
        name=r['name']
        if live and name!='probe':continue
        t=float(r['t'])
        r.update(t=t,clip=name+'_flat',us='',pitch='',source='RF')
        groups['RF',r['v'],'flat'].append(r)
        refs[name,t,r['v']]=r
    for kind in ['pcm','alt']:
        for r in read(kind+'-'+tag+'.csv'):
            clip,fx=r['clip'].rsplit('_',1)
            path=clip[-1] if live else 'B'
            r.update(t=float(r['t']),name='probe' if live else clip,source=path)
            groups[path,r['v'],fx].append(r)
    metrics=[]; errors=[]; joint=[]; cases=[]
    wav={}; labels={}
    for (path,v,fx),rr in groups.items():
        seen=set(); epochs=0; first={}; locked=[]; holds=[]; times=[]; e=[]; eh=[]; names=set()
        hits=voiced=0
        for r in rr:
            name=r['name']; t=r['t']
            names.add(name)
            if r['us']: times.append(float(r['us']))
            if known:
                speaker=name.split('-')[1]
                truth=float(name.split('-')[3])
                if speaker not in wav: wav[speaker]=source(ROOT/'blind'/(speaker+'.wav'))
                if (speaker,t) not in labels:labels[speaker,t]=label(wav[speaker],t,.064,False)
                f0=labels[speaker,t]
                if f0 and path!='RF':
                    voiced+=1
                    hits+=int(bool(r['pitch']) and abs(float(r['pitch'])-f0)<=.03*f0)
            if r['state'] not in ['Hold','Locked']:
                seen.discard(name)
                continue
            rf=float(r['rf'])
            if r['state']=='Locked':
                locked.append(r)
                if name not in seen:
                    epochs+=1
                    first.setdefault(name,t)
                    seen.add(name)
            else:
                holds.append(r)
            if known:
                err=rf-truth
                (e if r['state']=='Locked' else eh).append(abs(err))
                if abs(err)>20:
                    k=round(err/f0) if f0 else 0
                    errors.append(dict(path=path,v=v,fx=fx,name=name,t=t,state=r['state'],truth=truth,
                                       rf=rf,error=err,f0=f0,alias=k if k and abs(err-k*f0)<=20 else 0))
        metrics.append(dict(path=path,v=v,fx=fx,n=len(rr),files=len(names),locked=len(locked),hold=len(holds),
            acquisitions=epochs,lockedFiles=len(first),ttfl=np.median(list(first.values())) if first else '',
            ok10=sum(x<=10 for x in e),ok20=sum(x<=20 for x in e),bad=sum(x>20 for x in e),
            badHold=sum(x>20 for x in eh),mae=np.mean(e) if e else '',p95=np.percentile(e,95) if e else '',
            max=max(e,default=''),cpu50=np.median(times) if times else '',cpu95=np.percentile(times,95) if times else '',
            f0hits=hits,voiced=voiced))
        if not known:
            for field in ('ok10','ok20','bad','badHold','f0hits','voiced'):
                metrics[-1][field]=''
        if fx!='flat': continue
        if not known:
            for name in sorted(names):
                use=[float(r['rf']) for r in locked if r['name']==name]
                cases.append(dict(name=name,path=path,v=v,locked=len(use),hold=sum(r['name']==name for r in holds),
                                  first=first.get(name,''),median=np.median(use) if use else '',
                                  low=min(use,default=''),high=max(use,default='')))
        if path=='RF': continue
        for refv in 'PAC':
            for key in ['strict','simple','winner']:
                pairs=[]
                for r in rr:
                    a=refs[r['name'],r['t'],refv]
                    x=a['rf'] if key=='strict' and a['state']=='Locked' else a.get(key)
                    if not x or r['state']!='Locked':continue
                    y=float(r['rf'])-(metadata.get('rfDifference',0) if path=='C' else 0)
                    error=abs(float(x)-float(a['truth'])) if known else None
                    pairs.append((abs(y-float(x)),error))
                agree=[err for gap,err in pairs if gap<=20]
                joint.append(dict(path=path,v=v,rf=refv,rule=key,both=len(pairs),agree=len(agree),
                    badBefore=sum(err>20 for _,err in pairs) if known else '',
                    badAfter=sum(err>20 for err in agree) if known else ''))
    for key,table in [('metrics',metrics),('errors',errors),('joint',joint),('cases',cases)]:
        if table:save('audio-'+tag+'-'+key+'.csv',table)


if __name__=='__main__':
    for tag in ['blind','air',*[p.stem for p in OUT.glob('live-*.json')]]:
        summarize(tag)
