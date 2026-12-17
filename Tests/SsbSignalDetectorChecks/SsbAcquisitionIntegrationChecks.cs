using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FTX1Control.Services;

internal static class SsbAcquisitionIntegrationChecks
{
    internal static async Task RunAsync()
    {
        VerifyFrameIdentityTracking();
        var root = Path.Combine(Path.GetTempPath(), "FTX1Control-ssb-analysis-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var fastestRoot = Path.Combine(root, "fastest");
        var smallestRoot = Path.Combine(root, "smallest");
        Directory.CreateDirectory(fastestRoot);
        Directory.CreateDirectory(smallestRoot);
        var fastestSettings = new SsbAcquisitionSettings(
            OutputFolder: fastestRoot, MaximumSessionMinutes: 0, MaximumSessionGigabytes: 0, CompressData: true);
        var smallestSettings = fastestSettings with { OutputFolder = smallestRoot };
        using var fastest = new SsbAcquisitionService(fastestSettings, CompressionLevel.Fastest);
        using var smallest = new SsbAcquisitionService(smallestSettings, CompressionLevel.SmallestSize);
        using var worker = new SsbDetectionWorker();
        var identityTracker = new SsbFrameIdentityTracker();
        var analyses = new ConcurrentQueue<SsbDetectionAnalysisSnapshot>();
        var callbackErrors = new ConcurrentQueue<Exception>();
        var callbackAcceptance = new ConcurrentQueue<(bool Fastest, bool Smallest)>();
        worker.AnalysisCompleted += snapshot =>
        {
            analyses.Enqueue(snapshot);
            try
            {
                callbackAcceptance.Enqueue((
                    fastest.TryRecordAnalysis(snapshot),
                    smallest.TryRecordAnalysis(snapshot)));
            }
            catch (Exception exception)
            {
                callbackErrors.Enqueue(exception);
            }
        };

        try
        {
            var temporal = new SsbTemporalOptions(
                SsbTemporalMode.AdditionalDetections, HistorySeconds: 5, WindowMilliseconds: 500,
                OverlapPercent: 50, SampleRateHz: 20, MinimumIndependentConfirmations: 2,
                MinimumConfidence: 0.4);
            var options = new SsbDetectorOptions(AdjacentEmissionDetectionEnabled: true)
            {
                Temporal = temporal
            };
            worker.ConfigureDetector(options, diagnostics: true);
            worker.Configure(true, SsbMode.Usb, 50, transmitting: false, timeoutMilliseconds: 3000);

            var crowded = new[]
            {
                new Signal(14_197_500, SsbMode.Usb, Level: 25, Irregular: true, BandwidthHz: 2700),
                new Signal(14_202_500, SsbMode.Usb, Level: 17, Irregular: true, BandwidthHz: 2700)
            };
            var sequence = 1;
            var preSessionStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            while (System.Diagnostics.Stopwatch.GetElapsedTime(preSessionStarted) < TimeSpan.FromSeconds(2))
            {
                var preSessionFrame = SsbTestFixtures.Frame(sequence, crowded) with
                {
                    SequenceNumber = (uint)sequence,
                    StreamId = 19,
                    TimestampUs = (ulong)sequence * 30_000
                };
                Submit(preSessionFrame);
                sequence++;
                Thread.Sleep(20);
            }

            Require(await fastest.StartAsync(fastestSettings).ConfigureAwait(false), "Fastest session failed to start.");
            Require(await smallest.StartAsync(smallestSettings).ConfigureAwait(false), "SmallestSize session failed to start.");

            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            while (System.Diagnostics.Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(10))
            {
                var frame = sequence < 300
                    ? SsbTestFixtures.Frame(sequence, crowded)
                    : SsbTestFixtures.BroadbandInterferenceFrame(sequence);
                frame = frame with
                {
                    SequenceNumber = (uint)sequence,
                    StreamId = 19,
                    TimestampUs = (ulong)sequence * 30_000
                };
                Submit(frame);
                sequence++;
                Thread.Sleep(20);
            }

            var fastStopStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            var fastestFinalization = fastest.StopAsync("real worker load");
            var smallestFinalization = smallest.StopAsync("real worker load");
            var fastAtCutoff = fastest.GetStats();
            var smallAtCutoff = smallest.GetStats();
            var postStopFeed = Task.Run(() =>
            {
                var feedUntil = System.Diagnostics.Stopwatch.GetTimestamp();
                while (System.Diagnostics.Stopwatch.GetElapsedTime(feedUntil) < TimeSpan.FromSeconds(2))
                {
                    var frame = SsbTestFixtures.BroadbandInterferenceFrame(sequence) with
                    {
                        SequenceNumber = (uint)sequence,
                        StreamId = 19,
                        TimestampUs = (ulong)sequence * 30_000
                    };
                    Submit(frame);
                    sequence++;
                    Thread.Sleep(20);
                }
            });
            var bothFinalizations = Task.WhenAll(fastestFinalization, smallestFinalization);
            var finalizationBound = await Task.WhenAny(bothFinalizations,
                Task.Delay(TimeSpan.FromSeconds(30))).ConfigureAwait(false);
            Require(ReferenceEquals(finalizationBound, bothFinalizations),
                "The real-worker acquisition sessions did not finalize within 30 seconds.");
            await bothFinalizations.ConfigureAwait(false);
            var finalizationMilliseconds = System.Diagnostics.Stopwatch.GetElapsedTime(fastStopStarted).TotalMilliseconds;
            await postStopFeed.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            var fastFinal = fastest.GetStats();
            var smallFinal = smallest.GetStats();
            Require(callbackErrors.IsEmpty, "A worker analysis callback failed: " + callbackErrors.FirstOrDefault());
            Require(fastFinal.Status == SsbAcquisitionStatus.Standby
                && smallFinal.Status == SsbAcquisitionStatus.Standby,
                "A live diagnostic session did not finish and return to Standby.");
            Require(fastFinal.AcceptedFftFrames == fastAtCutoff.AcceptedFftFrames
                && fastFinal.AcceptedAnalyses == fastAtCutoff.AcceptedAnalyses
                && smallFinal.AcceptedFftFrames == smallAtCutoff.AcceptedFftFrames
                && smallFinal.AcceptedAnalyses == smallAtCutoff.AcceptedAnalyses,
                "The acquisition gate accepted data after STOP while the detector was still receiving FFTs.");
            Require(fastAtCutoff.AcceptedFftFrames > 100 && fastAtCutoff.AcceptedAnalyses > 0,
                "The real worker load did not produce enough accepted data and analyses.");
            Require(fastFinal.AcceptedAnalyses == fastFinal.WrittenAnalyses
                && smallFinal.AcceptedAnalyses == smallFinal.WrittenAnalyses
                && fastFinal.WrittenBaseAnalyses == fastFinal.AcceptedBaseAnalyses
                && fastFinal.WrittenTemporalAnalyses == fastFinal.AcceptedTemporalAnalyses
                && smallFinal.WrittenBaseAnalyses == smallFinal.AcceptedBaseAnalyses
                && smallFinal.WrittenTemporalAnalyses == smallFinal.AcceptedTemporalAnalyses,
                "Saved analysis/run counts differ from the accepted completed worker analyses.");
            Require(callbackAcceptance.All(pair => pair.Fastest == pair.Smallest),
                "The two compression variants accepted different worker analysis snapshots.");

            var maxBaseCandidates = analyses.Max(snapshot =>
                snapshot.DiagnosticProfile?.Candidates.Count ?? 0);
            var maxTemporalCandidates = analyses.Max(snapshot => snapshot.TemporalStatistics.Candidates.Count);
            Require(maxBaseCandidates > 0 && maxTemporalCandidates > 0,
                $"The real worker did not populate both candidate arrays: base={maxBaseCandidates}, temporal={maxTemporalCandidates}.");
            Require(analyses.Any(snapshot => snapshot.BaseAnalysisId.HasValue)
                && analyses.Any(snapshot => snapshot.TemporalAnalysisId.HasValue),
                "The worker did not separately identify newly completed base and temporal analysis runs.");
            Require(fastFinal.AcceptedAnalyses < fastFinal.AcceptedFftFrames / 2,
                "Analysis logging still tracks incoming SDR packet rate rather than completed analysis runs.");

            var fastDirectory = Path.Combine(fastestRoot, fastFinal.SessionId!);
            var smallDirectory = Path.Combine(smallestRoot, smallFinal.SessionId!);
            var fastLines = ReadGZipLines(Path.Combine(fastDirectory, "analysis.jsonl.gz"));
            var smallLines = ReadGZipLines(Path.Combine(smallDirectory, "analysis.jsonl.gz"));
            Require(fastLines.Length == fastFinal.WrittenAnalyses
                && smallLines.Length == smallFinal.WrittenAnalyses,
                "The analysis journal line count does not equal the written-analysis count.");
            VerifyWorkerStatistics(fastLines, analyses);
            Require(ValidateFrameReferences(fastDirectory, fastLines)
                && ValidateFrameReferences(smallDirectory, smallLines),
                "The session did not explicitly preserve and link pre-session temporal history.");

            var fastPhysicalBytes = Directory.EnumerateFiles(fastDirectory, "*", SearchOption.AllDirectories)
                .Sum(path => new FileInfo(path).Length);
            var smallPhysicalBytes = Directory.EnumerateFiles(smallDirectory, "*", SearchOption.AllDirectories)
                .Sum(path => new FileInfo(path).Length);
            Require(fastFinal.RecordedBytes == fastPhysicalBytes
                && smallFinal.RecordedBytes == smallPhysicalBytes,
                "OSD recorded-byte statistics do not equal finalized on-disk session sizes.");
            var measuredFastLogicalBytes = CalculateLogicalJsonLines(fastDirectory);
            var measuredSmallLogicalBytes = CalculateLogicalJsonLines(smallDirectory);
            Require(fastFinal.LogicalBytes == measuredFastLogicalBytes
                && smallFinal.LogicalBytes == measuredSmallLogicalBytes
                && fastFinal.LogicalBytes > 0 && fastFinal.RecordedBytes > 0,
                $"Logical and actual byte counts were not distinct and accurate: "
                + $"fast logical={fastFinal.LogicalBytes}/{measuredFastLogicalBytes}, "
                + $"smallest logical={smallFinal.LogicalBytes}/{measuredSmallLogicalBytes}, "
                + $"disk={fastFinal.RecordedBytes}/{fastPhysicalBytes}.");

            Console.WriteLine(
                $"SSB_REAL_WORKER receivedFft={sequence - 1} acceptedFft={fastAtCutoff.AcceptedFftFrames} "
                + $"baseRuns={fastFinal.WrittenBaseAnalyses} temporalRuns={fastFinal.WrittenTemporalAnalyses} "
                + $"savedAnalyses={fastFinal.WrittenAnalyses} maxCandidates(base={maxBaseCandidates},temporal={maxTemporalCandidates})");
            Console.WriteLine(
                $"SSB_REAL_WORKER cutoffPendingBytes~={fastAtCutoff.PendingPayloadBytes + fastAtCutoff.InFlightPayloadBytes} "
                + $"acceptedAfterStop={fastFinal.AcceptedFftFrames - fastAtCutoff.AcceptedFftFrames}/"
                + $"{fastFinal.AcceptedAnalyses - fastAtCutoff.AcceptedAnalyses} finalizationMs={finalizationMilliseconds:F1}");
            Console.WriteLine(
                $"SSB_COMPRESSION fastest(logical={fastFinal.LogicalBytes},disk={fastPhysicalBytes},"
                + $"serializeMs={fastFinal.AnalysisSerializationMilliseconds:F1},writeMs={fastFinal.AnalysisWriteMilliseconds:F1}) "
                + $"smallest(logical={smallFinal.LogicalBytes},disk={smallPhysicalBytes},"
                + $"serializeMs={smallFinal.AnalysisSerializationMilliseconds:F1},writeMs={smallFinal.AnalysisWriteMilliseconds:F1})");

            worker.Configure(false, null, 50, transmitting: false, timeoutMilliseconds: 3000);

            void Submit(FtxSpectrumFrame frame)
            {
                var identity = identityTracker.Observe(frame);
                fastest.ObserveIdentified(frame, transmitting: false, identity);
                smallest.ObserveIdentified(frame, transmitting: false, identity);
                worker.SubmitIdentified(frame, identity);
            }
        }
        finally
        {
            worker.Configure(false, null, 50, transmitting: false, timeoutMilliseconds: 3000);
            await fastest.StopAsync("integration cleanup").ConfigureAwait(false);
            await smallest.StopAsync("integration cleanup").ConfigureAwait(false);
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static string[] ReadGZipLines(string path)
    {
        using var stream = File.OpenRead(path);
        using var gzip = new GZipStream(stream, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line)
            lines.Add(line);
        return lines.ToArray();
    }

    private static void VerifyWorkerStatistics(
        IEnumerable<string> lines, IEnumerable<SsbDetectionAnalysisSnapshot> snapshots)
    {
        var byId = snapshots.ToDictionary(item => item.AnalysisId);
        var observedBothWorkers = false;
        foreach (var line in lines)
        {
            using var document = JsonDocument.Parse(line);
            var record = document.RootElement;
            var id = long.Parse(record.GetProperty("analysisId").GetString()!["analysis-".Length..]);
            var statistics = byId[id].TemporalStatistics;
            Require(record.GetProperty("reanalyzedWindows").GetInt64() == statistics.ReanalyzedWindows
                && record.GetProperty("baseQueueLength").GetInt32() == statistics.BaseQueueLength
                && record.GetProperty("maximumBaseQueueLength").GetInt32() == statistics.MaximumBaseQueueLength
                && record.GetProperty("baseOverloadFrames").GetInt64() == statistics.BaseOverloadFrames
                && record.GetProperty("publicationOverloadResults").GetInt64() == statistics.PublicationOverloadResults
                && record.GetProperty("temporalQueueLength").GetInt32() == statistics.TemporalQueueLength
                && record.GetProperty("maximumTemporalQueueLength").GetInt32() == statistics.MaximumTemporalQueueLength
                && record.GetProperty("temporalOverloadFrames").GetInt64() == statistics.TemporalOverloadFrames
                && record.GetProperty("staleResults").GetInt64() == statistics.StaleResults
                && record.GetProperty("averageBaseAnalysisMilliseconds").GetDouble() == statistics.AverageBaseAnalysisMilliseconds
                && record.GetProperty("maximumBaseAnalysisMilliseconds").GetDouble() == statistics.MaximumBaseAnalysisMilliseconds
                && record.GetProperty("averageTemporalAnalysisMilliseconds").GetDouble() == statistics.AverageAnalysisMilliseconds
                && record.GetProperty("maximumTemporalAnalysisMilliseconds").GetDouble() == statistics.MaximumAnalysisMilliseconds
                && record.GetProperty("averageBaseFrameWaitMilliseconds").GetDouble() == statistics.AverageBaseFrameWaitMilliseconds
                && record.GetProperty("maximumBaseFrameWaitMilliseconds").GetDouble() == statistics.MaximumBaseFrameWaitMilliseconds
                && record.GetProperty("averageTemporalFrameWaitMilliseconds").GetDouble() == statistics.AverageTemporalFrameWaitMilliseconds
                && record.GetProperty("maximumTemporalFrameWaitMilliseconds").GetDouble() == statistics.MaximumTemporalFrameWaitMilliseconds,
                "The saved worker statistics differ from the published analysis snapshot.");
            observedBothWorkers |= statistics.MaximumBaseQueueLength > 0
                && statistics.MaximumTemporalQueueLength > 0
                && statistics.MaximumBaseFrameWaitMilliseconds > 0
                && statistics.MaximumTemporalFrameWaitMilliseconds > 0;
        }
        Require(observedBothWorkers, "The session did not record measured queue statistics from both workers.");
    }

    private static void VerifyFrameIdentityTracking()
    {
        var tracker = new SsbFrameIdentityTracker();
        FtxSpectrumFrame Frame(uint sequence, uint stream = 19) =>
            new(1, 1, sequence, stream, sequence, 14_200_000, 48_000, 512, new byte[512], true);
        var beforeWrap = tracker.Observe(Frame(uint.MaxValue - 1));
        var lastBeforeWrap = tracker.Observe(Frame(uint.MaxValue));
        var afterWrap = tracker.Observe(Frame(0));
        var afterGap = tracker.Observe(Frame(3));
        var changedStream = tracker.Observe(Frame(4, stream: 20));
        Require(lastBeforeWrap.ExtendedSequence == beforeWrap.ExtendedSequence + 1
            && afterWrap.ExtendedSequence == lastBeforeWrap.ExtendedSequence + 1
            && afterGap.MissingFramesBefore == 2
            && changedStream.StreamEpoch > afterGap.StreamEpoch
            && new[] { beforeWrap.FrameId, lastBeforeWrap.FrameId, afterWrap.FrameId,
                afterGap.FrameId, changedStream.FrameId }.Distinct(StringComparer.Ordinal).Count() == 5,
            "The shared SDR identity tracker mishandled wraparound, missing frames, or stream changes.");
    }

    private static bool ValidateFrameReferences(string sessionDirectory, string[] analysisLines)
    {
        var spectrumPath = Path.Combine(sessionDirectory, "spectrum", "frames.jsonl.gz");
        var snapshotsPath = Path.Combine(sessionDirectory, "snapshots", "diagnostics.jsonl.gz");
        var recordedFrames = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
        var diagnosticSnapshots = ReadGZipLines(snapshotsPath);
        var diagnosticSnapshotIds = diagnosticSnapshots.Select(line =>
        {
            using var document = JsonDocument.Parse(line);
            return document.RootElement.GetProperty("analysisId").GetString()!;
        }).ToHashSet(StringComparer.Ordinal);
        var includedPreSessionFrame = false;
        foreach (var line in ReadGZipLines(spectrumPath))
        {
            using var document = JsonDocument.Parse(line);
            var frame = document.RootElement;
            recordedFrames[frame.GetProperty("frameId").GetString()!] =
                frame.GetProperty("sourceOrdinal").GetInt64();
        }

        foreach (var line in analysisLines)
        {
            using var document = JsonDocument.Parse(line);
            var analysis = document.RootElement;
            var expectsSnapshot = analysis.GetProperty("baseDiagnosticsChanged").GetBoolean()
                || analysis.GetProperty("temporalDiagnosticsChanged").GetBoolean();
            var diagnosticSnapshotId = analysis.GetProperty("diagnosticSnapshotId");
            Require(expectsSnapshot == (diagnosticSnapshotId.ValueKind == JsonValueKind.String)
                && (!expectsSnapshot || diagnosticSnapshotIds.Contains(diagnosticSnapshotId.GetString()!)),
                "The lightweight analysis journal did not reference its changed full-diagnostic snapshot.");
            if (analysis.GetProperty("baseFrameId").ValueKind == JsonValueKind.String)
            {
                var baseFrameId = analysis.GetProperty("baseFrameId").GetString()!;
                Require(analysis.GetProperty("frameReferences").EnumerateArray()
                    .Any(reference => reference.GetProperty("frameId").GetString() == baseFrameId),
                    "A base analysis frame ID had no explicit acquisition reference status.");
            }
            foreach (var reference in analysis.GetProperty("frameReferences").EnumerateArray())
            {
                var frameId = reference.GetProperty("frameId").GetString()!;
                var ordinal = reference.GetProperty("sourceOrdinal").GetInt64();
                var availability = reference.GetProperty("availability").GetString();
                if (availability == "recorded-spectrum")
                    Require(recordedFrames.TryGetValue(frameId, out var savedOrdinal) && savedOrdinal == ordinal,
                        $"Analysis frame reference {frameId}/{ordinal} does not identify its saved FFT record.");
                if (availability == "included-in-initial-temporal-history")
                {
                    includedPreSessionFrame = true;
                    var snapshotId = analysis.GetProperty("diagnosticSnapshotId").GetString();
                    var historyContainsFrame = diagnosticSnapshots.Any(snapshotLine =>
                    {
                        using (var snapshot = JsonDocument.Parse(snapshotLine))
                        {
                            var root = snapshot.RootElement;
                            if (root.GetProperty("analysisId").GetString() != snapshotId
                                || root.GetProperty("temporalStatistics").ValueKind != JsonValueKind.Object)
                                return false;
                            return root.GetProperty("temporalStatistics").GetProperty("history")
                                .EnumerateArray().Any(history =>
                                    history.GetProperty("identity").GetProperty("frameId").GetString() == frameId
                                    && history.GetProperty("identity").GetProperty("ordinal").GetInt64() == ordinal);
                        }
                    });
                    Require(historyContainsFrame,
                        $"Pre-session frame reference {frameId}/{ordinal} was not stored in initial temporal history.");
                }
            }
        }
        return includedPreSessionFrame;
    }

    private static long CalculateLogicalJsonLines(string sessionDirectory)
    {
        var spectrumPath = Path.Combine(sessionDirectory, "spectrum", "frames.jsonl.gz");
        var analysisPath = Path.Combine(sessionDirectory, "analysis.jsonl.gz");
        var eventsPath = Path.Combine(sessionDirectory, "events.jsonl.gz");
        var annotationsPath = Path.Combine(sessionDirectory, "annotations.jsonl");
        var snapshotsPath = Path.Combine(sessionDirectory, "snapshots", "diagnostics.jsonl.gz");
        return ReadLines(spectrumPath, compressed: true).Concat(ReadLines(analysisPath, compressed: true))
            .Concat(ReadLines(eventsPath, compressed: true)).Concat(ReadLines(snapshotsPath, compressed: true))
            .Concat(ReadLines(annotationsPath, compressed: false))
            .Sum(line => (long)Encoding.UTF8.GetByteCount(line) + Environment.NewLine.Length);
    }

    private static string[] ReadLines(string path, bool compressed)
    {
        if (!File.Exists(path))
            return [];
        using var file = File.OpenRead(path);
        using Stream source = compressed ? new GZipStream(file, CompressionMode.Decompress) : file;
        using var reader = new StreamReader(source);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line)
            lines.Add(line);
        return lines.ToArray();
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
