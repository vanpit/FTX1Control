"""Independent LSB channel scan. Neither HCE nor track selection feeds the VAD."""
import importlib.util
import numpy as np
import onnxruntime as rt
from scipy import fft
from hce_audit_replay import ROOT, B, Path


def vad(audio):
    opt = rt.SessionOptions()
    opt.intra_op_num_threads = opt.inter_op_num_threads = 1
    model = Path(importlib.util.find_spec('silero_vad').origin).parent/'data/silero_vad.onnx'
    net = rt.InferenceSession(str(model), opt, providers=['CPUExecutionProvider'])
    state = np.zeros((2,len(audio),128),'f')
    samples = np.pad(audio, ((0,0),(32,0)))
    result = []
    for k in range(0,samples.shape[1]-287,256):
        out,state = net.run(None,dict(input=samples[:,k:k+288],state=state,sr=np.array(8000,'int64')))
        result.append(out[:,0])
    return np.array(result).T


def scan(path, freqs):
    data = np.memmap(path, '<i2', 'r').reshape(-1,2)
    n = len(data)//50000-1
    w = np.hanning(100001)[:-1].astype('f')
    audio = np.zeros((len(freqs),(n+1)*800),'f')
    bins = ((freqs[:,None]-7100000)//5-np.arange(50,585)) % len(w)
    power = []
    for i in range(n):
        z = data[i*50000:i*50000+100000].astype('f').view('F').ravel()
        spec = fft.fft(z*w)[bins]
        power.append(np.sum(abs(spec)**2,axis=1))
        audio[:,i*800:i*800+1600] += fft.irfft(np.pad(spec,((0,0),(50,0))),1600)
    power = np.array(power).T
    audio /= np.maximum(1, np.percentile(abs(audio[:,::8]),99.8,axis=1)[:,None]*2)
    prob = vad(np.clip(audio,-1,1))
    np.savez(ROOT/(path.stem+'.npz'),freqs=freqs,power=power,prob=prob)


if __name__ == '__main__':
    for path in sorted(B.glob('HCE-IQ*/*.cs16')):
        scan(path,np.arange(7060000,7200001,500))
        print(path,flush=True)
