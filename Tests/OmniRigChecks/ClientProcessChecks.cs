using System;
using System.Diagnostics;
using System.Threading;
using FTX1Control.Services;

namespace OmniRigChecks;

internal static class ClientProcessChecks
{
    internal static void Run()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var exited = new ManualResetEventSlim();
        OmniRigClientProcessIdentity? observedExit = null;
        using var tracker = new OmniRigClientProcessTracker(identity =>
        {
            observedExit = identity;
            exited.Set();
        });
        using var current = Process.GetCurrentProcess();
        if (tracker.IdentifyCurrentCall() is not null)
            throw new InvalidOperationException("A caller was identified outside a COM RPC call.");
        var first = tracker.Identify(current.Id, DateTime.UtcNow)
            ?? throw new InvalidOperationException("The current process could not be identified.");
        var second = tracker.Identify(current.Id, DateTime.UtcNow);
        if (!ReferenceEquals(first, second) || first.ProcessId != current.Id
            || first.CreationTimeUtc != current.StartTime.ToUniversalTime()
            || !string.Equals(first.ExecutablePath, current.MainModule!.FileName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Process identity cache returned incorrect metadata.");
        var call = new OmniRigRpcCallProbe.Observation("test", null, 0, current.Id, 1, 3, 0, Guid.Empty, CallStatus: 0);
        if (!OmniRigClientProcessTracker.MatchesCall(call, call with { CallStatus = 1 }, first)
            || OmniRigClientProcessTracker.MatchesCall(call, call with { CallStatus = 2 }, first)
            || OmniRigClientProcessTracker.MatchesCall(call, call with { CallStatus = 3 }, first)
            || OmniRigClientProcessTracker.MatchesCall(call, call with { Pid = current.Id + 1 }, first)
            || OmniRigClientProcessTracker.MatchesCall(call, call with { ProtocolSequence = 0 }, first)
            || OmniRigClientProcessTracker.MatchesCall(call, call with { Status = 1725 }, first))
            throw new InvalidOperationException("Ambiguous, cancelled, or unsupported RPC calls must not identify a client.");
        if (tracker.Identify(current.Id, first.CreationTimeUtc.AddTicks(-1)) is not null)
            throw new InvalidOperationException("A process created after the observed call was accepted.");
        if (tracker.Identify(int.MaxValue, DateTime.UtcNow) is not null)
            throw new InvalidOperationException("A nonexistent process was identified.");
        var rig1Session = Guid.NewGuid();
        var rig2Session = Guid.NewGuid();
        tracker.Observe(first, rig1Session, 1);
        tracker.Observe(first, rig2Session, 2);
        var active = tracker.Snapshot();
        if (active.Length != 1 || active[0].Sessions.Length != 2 || !active[0].Rig1 || !active[0].Rig2)
            throw new InvalidOperationException("Session and rig usage did not aggregate by process.");
        tracker.ForgetSession(rig1Session);
        active = tracker.Snapshot();
        if (active.Length != 1 || active[0].Sessions.Length != 1 || active[0].Rig1 || !active[0].Rig2)
            throw new InvalidOperationException("Removing a session did not update its process rig usage.");
        tracker.ForgetSession(rig2Session);
        if (tracker.Snapshot().Length != 0)
            throw new InvalidOperationException("An inactive process remained in the active client snapshot.");

        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec")!, "/d /c \"echo READY & set /p probe=\"")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        };
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Process test could not start.");
        try
        {
            if (child.StandardOutput.ReadLine()?.Trim() != "READY")
                throw new InvalidOperationException("The child process did not become ready.");
            if (!SpinWait.SpinUntil(() => DateTime.UtcNow > child.StartTime.ToUniversalTime(), TimeSpan.FromSeconds(5)))
                throw new InvalidOperationException("The child process creation time did not become observable.");
            var identity = tracker.Identify(child.Id, DateTime.UtcNow)
                ?? throw new InvalidOperationException("The child process could not be identified.");
            child.StandardInput.WriteLine("done");
            if (!child.WaitForExit(30000) || !exited.Wait(TimeSpan.FromSeconds(30)) || observedExit != identity)
                throw new InvalidOperationException("Process termination was not detected with the correct identity.");
        }
        finally
        {
            if (!child.HasExited) child.Kill();
        }
        Console.WriteLine("OmniRig client process cache and exit checks passed.");
    }
}
