"""Build paired USB/LSB IQ fixtures on unmodified antenna noise (numpy, mono PCM16)."""
import sys, wave
from pathlib import Path
import numpy as np

def speech(path, compress):
    with wave.open(str(path)) as f:
        assert (f.getframerate(), f.getnchannels(), f.getsampwidth()) == (16000, 1, 2)
        x = np.frombuffer(f.readframes(f.getnframes()), '<i2').astype(float)
    if compress:
        x = np.tanh(x / x.std())
    freq = np.fft.fftfreq(len(x), 1/16000)
    y = np.fft.ifft(np.fft.fft(x) * ((freq >= 300) & (freq <= 2850)))
    return y / np.sqrt(np.mean(abs(y)**2))

def generate(air, wav, dest):
    background = np.memmap(air, dtype='<i2', mode='r').reshape(-1, 2)
    files = sorted(Path(wav).glob('speaker*.wav'))
    for i, path in enumerate(files):
        target = speech(path, True)
        neighbor = speech(files[(i+1) % len(files)], False)
        start = i * 7500000
        n = min(15000000, int((len(target)-1)*31.25), len(background)-start)
        assert n > 0
        for sign, mode in [(1,'usb'),(-1,'lsb')]:
            # Measure co-channel background RMS before injecting the known signal.
            block = background[start:start+n//5000*5000].astype('f').view('F').reshape(-1,5000)
            bins = 1050 + sign*np.arange(3,30)
            rms = np.sqrt(np.mean(np.sum(abs(np.fft.fft(block)[:, bins])**2,axis=1)))/5000
            db = (10,16,22)[i%3]
            with (Path(dest)/f'radio-{path.stem}-{db}-{mode}.cs16').open('wb') as out:
                for k in range(0,n,250000):
                    t = np.arange(k,min(k+250000,n))/500000
                    def sample(y, delay=0):
                        u = (t-delay)*16000
                        v = np.interp(u, np.arange(len(y)), y, left=0, right=0)
                        return v if sign == 1 else v.conj()
                    # Time-varying two-ray channel; 0.85 ms excess path delay.
                    s = sample(target) + 0.78*np.exp(2j*np.pi*0.37*t)*sample(target,0.00085)
                    s += 1.25*sample(neighbor)*np.exp(2j*np.pi*sign*3100*t)
                    z = background[start+k:start+k+len(t)].astype('f').view('F').ravel()
                    z += rms*10**(db/20)*s*np.exp(2j*np.pi*105036.35*t)
                    assert np.max(abs(z.view('f'))) < 32767
                    np.rint(z.view('f')).astype('<i2').tofile(out)

if __name__ == '__main__':
    generate(*sys.argv[1:])
