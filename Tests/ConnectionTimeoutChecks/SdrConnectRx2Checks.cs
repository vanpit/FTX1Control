using System;
using System.Buffers.Binary;
using System.IO;
using System.Reflection;
using FTX1Control.Services;
using FTX1Control.ViewModels;
using FTX1Control.Views;
using Avalonia;

internal static class SdrConnectRx2Checks
{
    internal static void Run()
    {
        CheckDemodulation(SdrConnectMode.Usb, 1000);
        CheckDemodulation(SdrConnectMode.Lsb, -1000);
        CheckDigitalTuning();
        CheckClickFrequencyMapping();
        CheckFilterVisualization();
        CheckRangeAndLifecycle();
        CheckAudioSettingsPersistence();
    }

    internal static void CheckBandModeSelection(MainViewModel model)
    {
        const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        model.IsConnected = true;
        using var service = new EncoderOsdService(model);
        var type = typeof(MainViewModel);
        var activeBand = type.GetField("_activeSdrBand", privateInstance)!;
        var enabled = type.GetField("_sdrConnectEnabled", privateInstance)!;
        var radioMode = type.GetProperty("_mainModeCode", privateInstance)!;
        var radioFrequency = type.GetProperty("_mainFrequencyHz", privateInstance)!;
        var request = typeof(EncoderOsdService).GetMethod("OnRx2TuneRequested", privateInstance)!;
        var receiver = (SdrConnectRx2Receiver)typeof(EncoderOsdService)
            .GetField("_rx2", privateInstance)!.GetValue(service)!;
        enabled.SetValue(model, true);
        type.GetField("_sdrConnectRx2AudioDeviceId", privateInstance)!
            .SetValue(model, "rx2-test-endpoint-not-present");

        foreach (var (band, frequency, vfoMode, expected) in new[]
        {
            ("40 m", 7_100_000L, '2', SdrConnectMode.Lsb),
            ("20 m", 14_200_000L, '1', SdrConnectMode.Usb),
            ("80 m", 3_700_000L, '5', SdrConnectMode.Lsb),
            ("15 m", 21_300_000L, '5', SdrConnectMode.Usb),
            ("10 m", 28_500_000L, '5', SdrConnectMode.Usb)
        })
        {
            activeBand.SetValue(model, band);
            radioFrequency.SetValue(model, (int)frequency);
            radioMode.SetValue(model, vfoMode);
            request.Invoke(service, new object[] { frequency + 1000 });
            Assert(receiver.Snapshot.Active && receiver.Snapshot.Mode == expected,
                $"RX2 did not select {expected} for {band} independently of VFO mode {vfoMode}.");
            Assert((int?)radioFrequency.GetValue(model) == frequency && (char?)radioMode.GetValue(model) == vfoMode,
                "RX2 tuning changed the main VFO frequency or mode.");
        }
        model.ActiveSdrBand = "10 m";
        Assert(receiver.Snapshot.Active, "Selecting the current band unexpectedly stopped RX2.");
        model.ActiveSdrBand = "15 m";
        Assert(!receiver.Snapshot.Active, "Changing the active HAM band did not stop RX2.");
    }

    private static void CheckDemodulation(SdrConnectMode mode, int audioOffsetHz)
    {
        const uint sampleRate = 500_000;
        const int sampleCount = 150_000;
        var iq = CreateIq(sampleRate, sampleCount, audioOffsetHz, 0.18);
        var dsp = new SdrConnectRx2Dsp(14_200_000, sampleRate, 14_200_000, mode);
        var output = new short[16_384];
        var written = dsp.Process(iq, output, 0.75);
        var rms = CalculateRms(output.AsSpan(2000, written - 3000));
        var frequency = EstimateFrequency(output.AsSpan(2000, written - 3000), 48_000);
        Assert(rms > 1000, $"{mode} demodulation output was unexpectedly quiet (RMS {rms:F0}).");
        Assert(frequency is >= 900 and <= 1100,
            $"{mode} demodulation produced {frequency:F0} Hz instead of the 1 kHz test tone.");

        var oppositeIq = CreateIq(sampleRate, sampleCount, -audioOffsetHz, 0.18);
        var oppositeDsp = new SdrConnectRx2Dsp(14_200_000, sampleRate, 14_200_000, mode);
        var rejectedOutput = new short[16_384];
        var rejectedCount = oppositeDsp.Process(oppositeIq, rejectedOutput, 0.75);
        var rejectedRms = CalculateRms(rejectedOutput.AsSpan(2000, rejectedCount - 3000));
        Assert(rejectedRms < rms * 0.2,
            $"{mode} filter did not reject the opposite sideband (RMS {rejectedRms:F0}, wanted {rms:F0}).");
    }

    private static void CheckDigitalTuning()
    {
        const uint sampleRate = 500_000;
        var iq = CreateIq(sampleRate, 150_000, 6000, 0.18);
        var dsp = new SdrConnectRx2Dsp(14_200_000, sampleRate, 14_205_000, SdrConnectMode.Usb);
        Assert(dsp.OffsetHz == 5000, "RX2 tuning offset did not remain independent of the IQ center.");
        var output = new short[16_384];
        var written = dsp.Process(iq, output, 0.75);
        var frequency = EstimateFrequency(output.AsSpan(2000, written - 3000), 48_000);
        Assert(frequency is >= 900 and <= 1100,
            $"Digital tuning did not shift the requested 6 kHz IQ tone to 1 kHz audio ({frequency:F0} Hz).");
    }

    private static void CheckClickFrequencyMapping()
    {
        var frame = new PanoramaSpectrumFrame(6_900_000, 20_000, new byte[20]);
        var mapped = HamBandPanoramaControl.TryMapClickToFrequency(
            new Point(200, 80), 800, 172, frame, 7_100_000, out var frequency);
        Assert(mapped && frequency == 7_050_000,
            $"Panorama cursor mapping returned {frequency} Hz instead of 7.05 MHz.");
        Assert(!HamBandPanoramaControl.TryMapClickToFrequency(
            new Point(200, 10), 800, 172, frame, 7_100_000, out _),
            "A click in the panorama heading unexpectedly tuned RX2.");
    }

    private static void CheckFilterVisualization()
    {
        const long carrier = 14_200_000;
        var range = new PanoramaRange(carrier - 5000, carrier + 5000, "20 m");
        var usb = HamBandPanoramaControl.GetRx2FilterBounds(range, 1000, carrier, SdrConnectMode.Usb);
        var lsb = HamBandPanoramaControl.GetRx2FilterBounds(range, 1000, carrier, SdrConnectMode.Lsb);
        Assert(usb is { Left: 530, Right: 800 } && lsb is { Left: 200, Right: 470 },
            $"RX2 filter shading did not reflect the 300–3000 Hz SSB passbands: USB={usb}, LSB={lsb}.");
        var shifted = new PanoramaRange(carrier + 1000, carrier + 11_000, "20 m");
        var clipped = HamBandPanoramaControl.GetRx2FilterBounds(shifted, 1000, carrier, SdrConnectMode.Usb);
        Assert(clipped is { Left: 0, Right: 200 },
            "The visible part of the USB passband was not retained when the carrier moved off-screen.");
        Assert(HamBandPanoramaControl.GetRx2FilterBounds(shifted, 1000, carrier, SdrConnectMode.Lsb) is null,
            "A passband outside the displayed spectrum was shaded.");
    }

    private static void CheckRangeAndLifecycle()
    {
        const long targetHz = 14_200_000;
        Assert(SdrConnectRx2Receiver.IsFrequencyInRange(targetHz, targetHz, 500_000),
            "RX2 rejected a frequency at the IQ center.");
        Assert(!SdrConnectRx2Receiver.IsFrequencyInRange(targetHz, targetHz + 230_000, 500_000),
            "RX2 accepted a frequency in the unusable IQ edge.");

        using var receiver = new SdrConnectRx2Receiver();
        receiver.Start(targetHz, SdrConnectMode.Usb, "rx2-test-endpoint-not-present", 0.7);
        receiver.UpdateSourceState(true, true, true, false, targetHz, 500_000);
        Assert(receiver.Snapshot.Active && receiver.Snapshot.FrequencyHz == targetHz,
            "RX2 did not retain its selected frequency independently of a VFO.");
        receiver.UpdateSourceState(true, true, true, false, targetHz - 230_000, 500_000);
        Assert(receiver.Snapshot.MuteReason == SdrConnectRx2MuteReason.OutsideIqRange,
            "RX2 did not mute outside its usable IQ range.");
        receiver.UpdateSourceState(true, true, true, false, targetHz, 500_000);
        Assert(receiver.Snapshot.FrequencyHz == targetHz
            && receiver.Snapshot.MuteReason != SdrConnectRx2MuteReason.OutsideIqRange,
            "RX2 did not restore its in-range state.");
        receiver.UpdateSourceState(true, true, true, true, targetHz, 500_000);
        Assert(receiver.Snapshot.MuteReason == SdrConnectRx2MuteReason.Transmitting,
            "RX2 did not mute while transmitting.");
        receiver.UpdateSourceState(true, true, true, false, targetHz, 500_000);
        Assert(receiver.Snapshot.MuteReason != SdrConnectRx2MuteReason.Transmitting,
            "RX2 did not unmute after transmission ended.");
        receiver.Start(targetHz + 5000, SdrConnectMode.Lsb, "rx2-test-endpoint-not-present", 0.7);
        Assert(receiver.Snapshot.FrequencyHz == targetHz + 5000
            && receiver.Snapshot.Mode == SdrConnectMode.Lsb,
            "RX2 retuning did not replace the active receiver settings.");
        receiver.UpdateSourceState(false, false, false, false, targetHz, 500_000);
        Assert(!receiver.Snapshot.Active, "Changing away from SDRconnect did not stop RX2.");
        receiver.Start(targetHz, SdrConnectMode.Usb, "rx2-test-endpoint-not-present", 0.7);
        receiver.Stop();
        Assert(!receiver.Snapshot.Active, "Stopping RX2 did not clear the active session.");
        receiver.Dispose();
        Assert(!receiver.Snapshot.Active, "Disposing RX2 did not release its session.");
    }

    private static void CheckAudioSettingsPersistence()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ftx1-rx2-{Guid.NewGuid():N}.json");
        try
        {
            var store = new SdrSpectrumSettingsStore(path);
            store.Save(new SdrSpectrumSettings
            {
                ActiveSource = SdrDataSource.SdrConnect,
                SdrConnect = new SdrConnectSettings(
                    Rx2AudioDeviceId: "stable-endpoint-id",
                    Rx2VolumePercent: 37)
            });
            var loaded = store.Load();
            Assert(loaded.SdrConnect.Rx2AudioDeviceId == "stable-endpoint-id"
                && loaded.SdrConnect.Rx2VolumePercent == 37,
                "RX2 endpoint ID and independent volume were not persisted.");
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    private static byte[] CreateIq(uint sampleRate, int sampleCount, double frequencyHz, double amplitude)
    {
        var iq = new byte[sampleCount * 4];
        for (var i = 0; i < sampleCount; i++)
        {
            var phase = 2 * Math.PI * frequencyHz * i / sampleRate;
            var inPhase = (short)Math.Round(Math.Cos(phase) * amplitude * short.MaxValue);
            var quadrature = (short)Math.Round(Math.Sin(phase) * amplitude * short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(iq.AsSpan(i * 4, 2), inPhase);
            BinaryPrimitives.WriteInt16LittleEndian(iq.AsSpan(i * 4 + 2, 2), quadrature);
        }
        return iq;
    }

    private static double CalculateRms(ReadOnlySpan<short> samples)
    {
        double sum = 0;
        foreach (var sample in samples)
            sum += (double)sample * sample;
        return Math.Sqrt(sum / samples.Length);
    }

    private static double EstimateFrequency(ReadOnlySpan<short> samples, int sampleRate)
    {
        var crossings = 0;
        for (var i = 1; i < samples.Length; i++)
            if ((samples[i - 1] < 0 && samples[i] >= 0) || (samples[i - 1] >= 0 && samples[i] < 0))
                crossings++;
        return crossings * sampleRate / (2d * samples.Length);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
