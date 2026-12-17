using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Collections;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using FTX1Control.Services;

internal static class SsbAcquisitionSessionReplay
{
    internal static void Run(string sessionDirectory, SsbMode mode, int sensitivity, string? verificationPath = null)
    {
        var options = new JsonSerializerOptions(SsbDiagnosticExport.JsonOptions)
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };
        var snapshotPath = Path.Combine(sessionDirectory, "snapshots", "diagnostics.jsonl.gz");
        using var snapshotFile = File.OpenRead(snapshotPath);
        using var snapshotGzip = new GZipStream(snapshotFile, CompressionMode.Decompress);
        using var snapshotReader = new StreamReader(snapshotGzip);
        SsbAcquisitionDiagnosticSnapshot? initialSnapshot = null;
        while (snapshotReader.ReadLine() is { } snapshotLine)
        {
            var candidate = JsonSerializer.Deserialize<SsbAcquisitionDiagnosticSnapshot>(
                snapshotLine, options);
            if (candidate?.TemporalStatistics is not null)
            {
                initialSnapshot = candidate;
                break;
            }
        }
        if (initialSnapshot is null)
            throw new InvalidDataException("The acquisition has no temporal diagnostic snapshot.");
        var temporalOptions = initialSnapshot.TemporalStatistics?.Options
            ?? throw new InvalidDataException("The temporal snapshot has no temporal options.");
        var detectorOptions = new SsbDetectorOptions
        {
            Temporal = temporalOptions
        };
        var radio = new SsbRecordingRadioState(mode == SsbMode.Usb ? "USB" : "LSB",
            null, true, sensitivity, detectorOptions, true, 2000);
        var frames = new List<SsbRecordingFrame>();
        var spectrumPath = Path.Combine(sessionDirectory, "spectrum", "frames.jsonl.gz");
        using (var spectrumFile = File.OpenRead(spectrumPath))
        using (var spectrumGzip = new GZipStream(spectrumFile, CompressionMode.Decompress))
        using (var spectrumReader = new StreamReader(spectrumGzip))
        {
            while (spectrumReader.ReadLine() is { } line)
            {
                var frame = JsonSerializer.Deserialize<SsbAcquisitionFrame>(line, options)
                    ?? throw new InvalidDataException("An acquisition spectrum frame is empty.");
                frames.Add(new SsbRecordingFrame(frame.ReceivedUtc, frame.SourceTimestampUs,
                    frame.ProtocolVersion, frame.SequenceNumber, frame.StreamId, frame.Flags,
                    frame.FrequencyTrusted, frame.IsTransmitting,
                    frame.CenterFrequencyHz, frame.SampleRateHz, frame.FftSize,
                    frame.BinSpacingHz, frame.FirstBinFrequencyHz, frame.SpectrumData, radio));
            }
        }

        if (frames.Count == 0)
            throw new InvalidDataException("The acquisition has no spectrum frames.");
        var recording = new SsbRecording(1,
            "frequencyHz(i) = centerFrequencyHz + (i - floor(binCount / 2)) * sampleRateHz / fftSize",
            "levelDb(i) = -160 + spectrumData[i] * 128 / 255",
            frames[0].ReceivedUtc, frames[^1].ReceivedUtc, frames);
        _ = SsbTemporalAnalyzer.Replay(recording);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        var started = Stopwatch.GetTimestamp();
        var replay = SsbTemporalAnalyzer.Replay(recording);
        var elapsed = Stopwatch.GetElapsedTime(started);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            FrameCount = frames.Count,
            Mode = radio.Mode,
            Sensitivity = sensitivity,
            TemporalOptions = temporalOptions,
            ReplayElapsedMilliseconds = elapsed.TotalMilliseconds,
            BaseProcessCalls = replay.BaseProcessCalls,
            MeanBaseProcessingMilliseconds = replay.AverageBaseProcessingMilliseconds,
            MaximumBaseProcessingMilliseconds = replay.MaximumBaseProcessingMilliseconds,
            replay.BaseAnalysisCount,
            replay.AverageCompletedBaseAnalysisMilliseconds,
            AnalyzedWindows = replay.TemporalDiagnostics.AnalyzedWindows,
            MeanTemporalAnalysisMilliseconds = replay.TemporalDiagnostics.AverageAnalysisMilliseconds,
            MaximumTemporalAnalysisMilliseconds = replay.TemporalDiagnostics.MaximumAnalysisMilliseconds,
            TemporalCoreAnalysisMilliseconds = replay.TemporalCoreAnalysisMilliseconds,
            ObservationMergeMilliseconds = replay.ObservationMergeMilliseconds,
            CandidateRefreshMilliseconds = replay.CandidateRefreshMilliseconds,
            MeanAllocatedBytesPerWindow = replay.TemporalDiagnostics.AverageAllocatedBytes,
            AdditionalDetections = replay.TemporalDiagnostics.AdditionalDetections,
            replay.TemporalDiagnostics.PotentialObservations,
            LatestNonMaximumFrequencies = replay.TemporalDiagnostics.LatestNonMaximumFrequencies.Count,
            SourceBinCount = frames[0].SpectrumData.Length,
            SourceBandwidthHz = frames[0].SampleRateHz,
            FrequenciesHz = replay.Detections.Select(detection => detection.FrequencyHz).ToArray()
        }, options));
        if (verificationPath is not null)
        {
            using var verification = new StreamWriter(verificationPath);
            var groupsField = typeof(SsbTemporalAnalyzer).GetField("_groups",
                BindingFlags.NonPublic | BindingFlags.Instance)!;
            _ = SsbTemporalAnalyzer.Replay(recording, verify: (time, basic, combined, temporal) =>
            {
                var snapshot = temporal.GetDiagnosticsSnapshot();
                var observations = ((IEnumerable)groupsField.GetValue(temporal)!).Cast<object>()
                    .Select(group => group.GetType().GetField("Observations",
                        BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(group)).ToArray();
                var candidates = snapshot.Candidates.Select(candidate => candidate with
                {
                    Components = candidate.Components.Where(pair => pair.Key != "ObservedInputRateHz")
                        .ToDictionary(pair => pair.Key, pair => pair.Value)
                }).ToArray();
                verification.WriteLine(JsonSerializer.Serialize(new
                {
                    Time = time, Basic = Hash(basic), Combined = Hash(combined),
                    Temporal = Hash(temporal.GetDetections()), Candidates = Hash(candidates),
                    Observations = Hash(observations)
                }, options));

                string Hash<T>(T value) => Convert.ToHexString(
                    SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, options)));
            });
            Console.WriteLine("Per-frame detection, candidate, observation and confirmation verification: " + verificationPath);
        }
    }
}
