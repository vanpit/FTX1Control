using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using FTX1Control.Services;

// Mono float32, 16 kHz. Map only the real signal's positive half into its RF sideband.
// No image of the other half, raster, expected RF or pitch is supplied to the estimator.
internal static class HarmonicPcmReplay
{
    internal static void Run(string manifest)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        if (ReceiverReference.ReceiveHz(0, 7100000, 14200000, 1, -125) != 7099875 ||
            ReceiverReference.ReceiveHz(1, 7100000, 14200000, 3, 125) != 14200125 ||
            ReceiverReference.ReceiveHz(1, 7100000, 14200000, 2, 125) != 14200000 ||
            ReceiverReference.ReceiveHz(0, 7100000, null, 0, null) != 7100000 ||
            ReceiverReference.ReceiveHz(1, 7100000, null, 1, 100) != null ||
            ReceiverReference.ReceiveHz(0, 7100000, null, 1, null) != null)
            throw new InvalidDataException("RX reference or CLAR mapping failed.");
        var bench = Environment.GetEnvironmentVariable("HCE_PCM_BENCH");
        using var process = Process.GetCurrentProcess();
        int frames = 0;
        var cpu = process.TotalProcessorTime;
        foreach (var line in File.ReadLines(manifest))
        {
            var fields = line.Split('|');
            var pcm = MemoryMarshal.Cast<byte,float>(File.ReadAllBytes(fields[0]).AsSpan());
            var rx = long.Parse(fields[1]);
            var mode = Enum.Parse<SsbMode>(fields[2], true);
            var sign = mode == SsbMode.Usb ? 1 : -1;
            var options = new SsbDetectorOptions();
            var settings = new HarmonicAnalysisSettings();
            var d = new SsbDetection(rx,mode,1,0,2600,DateTime.UnixEpoch,DateTime.UnixEpoch)
            {
                BandStartFrequencyHz = rx + (sign > 0 ? 300 : -2900),
                BandEndFrequencyHz = rx + (sign > 0 ? 2900 : -300)
            };
            const int size = 1024, rate = 16000;
            var fft = new float[size*2];
            var power = new double[size];
            var weights = new float[size];
            for (int i=0;i<size;i++)
                weights[i]=(float)(.5-.5*Math.Cos(2*Math.PI*i/(size-1)));
            foreach (var variant in Environment.GetEnvironmentVariable("HCE_V2_AB") == "P,V2"
                ? new[] { "P", "V2" } : new[] { "P", "A", "C" })
            {
                if (bench != null && bench != variant) continue;
                var policy = variant == "V2" ? HarmonicEvidencePolicy.Version2 :
                    variant == "P" ? HarmonicEvidencePolicy.Baseline : HarmonicEvidencePolicy.Stationary;
                var engine = new HarmonicCarrierEstimator(policy) { TimingOnly = true,
                    ExtractionMode = variant == "C" ? 'C' : (char)0 };
                var track = new HarmonicTrackState(1,mode,d.FirstDetectedUtc,rx,d.BandwidthHz,settings,policy);
                foreach (var time in fields[3].Split(','))
                {
                    var t = double.Parse(time);
                    int end = (int)Math.Round(t*rate);
                    if (end < size || end > pcm.Length) continue;
                    long start = Stopwatch.GetTimestamp();
                    for (int i=0;i<size;i++)
                    {
                        fft[2*i]=pcm[end-size+i]*weights[i];
                        fft[2*i+1]=0;
                    }
                    ComplexFft.Transform(fft);
                    for (int i=0;i<size/2;i++)
                        power[size/2+sign*i]=fft[2*i]*fft[2*i]+fft[2*i+1]*fft[2*i+1];
                    var now = TimeSpan.FromSeconds(10+t).Ticks;
                    var spectrum = new HarmonicSpectrum(rx-rate/2,rate/(double)size,rate,size,
                        HarmonicSpectrumSource.LocalIqFft,now);
                    engine.Analyze(track,d,spectrum,power,default,options,settings,start);
                    var result = track.GetResult(now,rx,settings);
                    var us = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
                    if (bench != null)
                    {
                        if (++frames == 1000) cpu = process.TotalProcessorTime;
                        continue;
                    }
                    Console.WriteLine($"{Path.GetFileNameWithoutExtension(fields[0])},{variant},{t:F6},{result.State},{result.OutputCarrierHz:F5},{result.PitchHz:F4},{result.EstimatedCarrierHz:F5},{result.Dominance:F5},{us:F2}");
                }
            }
        }
        if (bench != null && frames > 1000)
            Console.WriteLine($"{bench}: {(process.TotalProcessorTime-cpu).TotalMicroseconds/(frames-1000):F2} CPU us/frame, {frames-1000} frames");
    }
}
