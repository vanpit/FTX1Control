"""Build a disposable instrumented test assembly. No edits to linked production sources."""
from pathlib import Path
import concurrent.futures, gzip, os, subprocess, sys
from hce_extract import group

T = Path(__file__).resolve().parent
B = T.parents[1] / 'bin'
ROOT = B / 'HceAudit'
SRC = ROOT / 'src'
MODES = 'PACDcdTU'
# recording index, nominal LSB channel, start and stop seconds (including shoulders)
CASES = [(0,7148000,16,36),(0,7168500,89,97),(0,7189000,90,101),(0,7090000,134,140),
         (1,7196000,0,9),(1,7113000,92,99),(1,7148000,71,96),(1,7168500,67,76),
         (2,7127000,0,11),(2,7168500,62,70)]


def build():
    SRC.mkdir(exist_ok=True, parents=True)
    project = (T/'SsbSignalDetectorChecks.csproj').read_text()
    # Older scratch directories may still contain the former test-only copy.
    project = project.replace('<ItemGroup>', '<ItemGroup><Compile Remove="SpectrumComb.cs" />', 1)
    services = T.parents[1]/'Services'
    for p in [*T.glob('*.cs'), *services.glob('Harmonic*.cs')]:
        (SRC/p.name).write_bytes(p.read_bytes())
    project = '\n'.join(l for l in project.splitlines() if 'Harmonic*.cs' not in l)
    (SRC/'audit.csproj').write_text(project.replace('..\\..\\Services\\', str(services) + '/'))
    def patch(name, target, replacement):
        path = SRC/(name+'.cs')
        src = path.read_text(encoding='utf-8-sig')
        assert src.count(target) == 1, target
        path.write_text(src.replace(target, replacement), encoding='utf8')
    patch('HarmonicIqReplay', 'Policy: HarmonicEvidencePolicy.Stationary),\n                truth',
          "Policy: c == 'P' ? HarmonicEvidencePolicy.Baseline : HarmonicEvidencePolicy.Stationary),\n                truth")
    patch('HarmonicIqReplay', 'foreach (var experiment in experiments)\n                experiment.Observe',
          """if (Environment.GetEnvironmentVariable("HCE_PROBE") is string probe)
            {
                var elapsed = count / (double)Pace;
                var side = mode == SsbMode.Usb ? 1 : -1;
                detections = probe.Split(';').Select(p => p.Split(':').Select(int.Parse).ToArray())
                    .Where(p => elapsed >= p[1] && elapsed < p[2])
                    .Select(p => new SsbDetection(p[0], mode, 1, 0, 2600, Epoch.AddSeconds(p[1]), Epoch.AddTicks(now))
                    {
                        BandStartFrequencyHz = p[3] + (side > 0 ? 300 : -2900),
                        BandEndFrequencyHz = p[3] + (side > 0 ? 2900 : -300),
                        LastActivityUtc = Epoch.AddTicks(now)
                    }).ToArray();
            }
            foreach (var experiment in experiments)
                experiment.Observe""")
    patch('HarmonicIqReplay', '_engine.WriteExtraction(report);', """if (report.UsesHarmonicCarrier)
                    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { pub=true, v=variant.Name,
                        id=report.TrackId, t=now/1e7-10, state=report.State.ToString(), rf=report.OutputCarrierHz }));
                _engine.WriteExtraction(report);""")
    # Independent negative control: no calls to A, not just ignoring its return value.
    patch('HarmonicCarrierEstimator', 'var peakCount = unsupported ?', """var bypass = ExtractionMode is 'c' or 'd';
        if (bypass && !unsupported) reason = HarmonicReason.InsufficientHarmonics;
        var peakCount = unsupported || bypass ?""")
    patch('HarmonicCarrierEstimator', 'var weak = reason', 'var weak = !bypass && reason')
    patch('HarmonicCarrierEstimator', 'var fits = -1;', """track.ModeCode = ExtractionMode;
        track.Snr = detection.SignalToNoiseDb;
        track.Gate = reason.ToString();
        track.Level = features.LevelDb;
        var fits = -1;""")
    patch('HarmonicExtractionReplay', 'fits = !eligible ?', "fits = !eligible && ExtractionMode is not ('c' or 'd') ?")
    patch('HarmonicExtractionReplay', "'A' or 'B' =>", "'P' or 'T' or 'A' or 'B' =>")
    patch('HarmonicExtractionReplay', "'C' or 'D' =>", "'U' or 'C' or 'D' or 'c' or 'd' =>")
    patch('HarmonicExtractionReplay', "grids, ExtractionMode == 'D'", "grids, ExtractionMode is 'd' or 'D'")
    patch('HarmonicExtractionReplay', 'if (TimingOnly) return;', """track.Grids = grids[..fits].ToArray();
        track.Peaks = ExtractionMode == 'P' ? peaks.ToArray() : null;
        if (TimingOnly) return;""")
    n = 'HarmonicTrackState'
    # Ablation only: same votes, no tight/stationary veto, 20 Hz support & precision.
    patch(n, 'var stationary = !_policy', "var stationary = ModeCode is 'T' or 'U' || !_policy")
    patch(n, 'var precise = _uncertainty is <= 13;', "var precise = _uncertainty <= (ModeCode is 'T' or 'U' ? 20 : 13);")
    patch(n, '_policy.StationaryRf ? 11 :', "ModeCode is 'T' or 'U' ? 20 : _policy.StationaryRf ? 11 :")
    patch(n, 'private const int ObservationCapacity', """internal char ModeCode;
    internal double Snr, Level;
    internal string? Gate;
    internal HarmonicGrid[]? Grids;
    internal SpectralPeak[]? Peaks;
    private object? gates;
    private const int ObservationCapacity""")
    patch(n, 'EvaluateCarrier(observation, carrier, settings, reason);', """gates = null;
        EvaluateCarrier(observation, carrier, settings, reason);
        var row = new { v=ModeCode, id=Id, t=time/1e7-10, b=carrier, sign=_sign, snr=Snr,
            gate=Gate, level=Level, grids=Grids, peaks=Peaks, rf=_estimated, rival=_runnerUp,
            dom=_dominance, con=_consensus, support=_support, spread=_pitchSpread, folded=_independentPitchSpread,
            phase=_phaseAlias, duration=_duration, unc=_uncertainty, gates,
            state=_state.ToString(), reason=_reason.ToString(), locked=_lockedHz, anchor=_anchor,
            votes=ModeCode is 'P' or 'A' or 'C' or 'D' ? Convert.ToBase64String(
                System.Runtime.InteropServices.MemoryMarshal.AsBytes<float>(
                    Array.ConvertAll(_likelihood, v => (float)v).AsSpan())) : null };
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(row));""")
    patch(n, 'if (enough && diverse && unambiguous && precise && freshSupport && _confidence >= threshold)',
          """gates = new { enough, diverse, stationary, tight, dominanceOK=dominance >= _policy.MinimumDominance,
            consensusOK=consensus >= _policy.MinimumConsensus - (incumbent ? .08 : 0),
            phaseOK=_phaseAlias <= .72, continuity=speechContinuity >= _support*.60,
            interior=winner > from && winner < to, precise, freshSupport, threshold,
            rawConfidence=100*Math.Clamp(.20+.80*evidence,0,1), max, second };
        if (enough && diverse && unambiguous && precise && freshSupport && _confidence >= threshold)""")
    subprocess.run(['dotnet','build',SRC/'audit.csproj','-c','Release','-o',ROOT/'app'],check=True)


def run(job):
    path, shift = job
    fresh = path.parent.name == 'blind'
    air = not fresh and group(path) == 'air'
    mode = 'lsb' if air else path.stem.split('-')[-1]
    truth = [] if air else [path.stem.split('-')[-2] if fresh else '14305036.35']
    env = dict(os.environ,HCE_EXTRACT=MODES)
    if shift:
        fixed = isinstance(shift,str)
        delta = int(shift[1:]) if fixed else shift
        if air:
            index = sorted(B.glob('HCE-IQ*/*.cs16')).index(path)
            probes = [(hz,a,b) for i,hz,a,b in CASES if i==index]
        else:
            probes = [(round(float(truth[0])/1000)*1000,0,16)]
        env['HCE_PROBE'] = ';'.join(f'{hz+delta}:{a}:{b}:{hz if fixed else hz+delta}' for hz,a,b in probes)
    dest = ROOT / (('probe'+str(shift)+'_' if shift else '')+path.stem+'.jsonl.gz')
    with gzip.open(dest.with_suffix('.tmp'),'wb',compresslevel=2) as out:
        with subprocess.Popen(['dotnet',ROOT/'app/audit.dll','--hce-iq',path,mode,
                               '7100000' if air else '14200000','500000',*truth],
                              stdout=subprocess.PIPE,env=env) as proc:
            for line in proc.stdout:
                if line.startswith(b'{'):
                    out.write(line)
            assert proc.wait() == 0, path
    dest.with_suffix('.tmp').replace(dest)
    print(path.stem,flush=True)


if __name__ == '__main__':
    build()
    paths = []
    if 'air' in sys.argv:
        paths += sorted(B.glob('HCE-IQ*/*.cs16'))
    if 'blind' in sys.argv:
        paths += sorted((ROOT/'blind').glob('*.cs16'))
    assert paths
    with concurrent.futures.ThreadPoolExecutor(4) as pool:
        shifts = ('F137','F-171','F0') if 'fixed' in sys.argv else (0,137,-171)
        list(pool.map(run,[(p,s) for s in shifts for p in paths]))
