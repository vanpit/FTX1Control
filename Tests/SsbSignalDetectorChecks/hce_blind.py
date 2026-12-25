"""New speakers from OpenSLR 12 test-clean. Only reads local files; no transmission."""
from hce_audit_replay import ROOT, B
from hce_radio import speech
import io, tarfile, soundfile as sf
import numpy as np

speakers = '6930 1320 5639 260 7729 2094 3575 7127 2961 8463 8230 7176'.split()


def prepare(v2=False):
    dest = ROOT/('v2test' if v2 else 'blind')
    dest.mkdir(exist_ok=not v2)
    selected = '61 121 908 237 1089 1221 1188 1284 2830 1995 4077 3570'.split() if v2 else speakers
    clips = {s:[] for s in selected}
    with tarfile.open(ROOT/'test-clean.tar.gz') as archive, (dest/'sources.txt').open('w') as log:
        for entry in archive:
            if not entry.name.endswith('.flac'):
                continue
            s = entry.name.split('/')[2]
            if s not in clips or sum(map(len,clips[s])) >= 16*16000:
                continue
            x,sr = sf.read(io.BytesIO(archive.extractfile(entry).read()))
            assert sr == 16000
            clips[s].append(x)
            print(entry.name,file=log)
    for s,parts in clips.items():
        x = np.concatenate(parts)[:16*16000]
        assert len(x)==16*16000
        sf.write(dest/(s+'.wav'),x,16000)
    backgrounds = sorted(B.glob('HCE-IQ*/*.cs16'))
    for i,s in enumerate(selected):
        a = speech(dest/(s+'.wav'),True)
        b = speech(dest/(selected[(i+5)%len(selected)]+'.wav'), False)
        data = np.memmap(backgrounds[i%3],'<i2','r').reshape(-1,2)
        start = (i//3)*9000000
        data = data[start:start+8000000]
        for sign,mode in [(1,'usb'),(-1,'lsb')]:
            db = [6,10,16][(i+i//3)%3]
            base = [125000,146000,166000,188000][i//3]
            offset = base + [-193.6,58.4,131.7,-77.3,219.2,-138.8][i%6]
            if v2:
                db = [12,16,22][i%3]
                offset = base + [241.8,-237.9,103.3,-156.1,45.7,-84.2][i%6]
            bins = base//100 + sign*np.arange(3,30)
            z = data.astype('f').view('F').reshape(-1,5000)
            rms = np.sqrt(np.mean(np.sum(abs(np.fft.fft(z)[:,bins])**2,axis=1)))/5000
            with (dest/f'blind-{s}-{db}-{14200000+offset:.1f}-{mode}.cs16').open('wb') as out:
                for k in range(0,len(data),250000):
                    t = np.arange(k,k+250000)/500000
                    def audio(y,delay=0):
                        v = np.interp((t-delay)*16000,np.arange(len(y)),y,left=0,right=0)
                        return v if sign>0 else v.conj()
                    voice = audio(a)+.65*np.exp(2j*np.pi*.43*t)*audio(a,.00073)
                    voice *= .3+.7*np.sin(np.pi*t/3.7)**2
                    voice += .95*audio(b)*np.exp(2j*np.pi*sign*3050*t)
                    iq = data[k:k+len(t)].astype('f').view('F').ravel()
                    iq += rms*10**(db/20)*voice*np.exp(2j*np.pi*offset*t)
                    assert max(abs(iq.view('f'))) < 32767
                    np.rint(iq.view('f')).astype('<i2').tofile(out)


if __name__ == '__main__':
    import sys
    prepare('--v2' in sys.argv)
