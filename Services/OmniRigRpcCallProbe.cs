using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;

namespace FTX1Control.Services;

// Recording and blocked-call instrumentation are enabled only by the isolated probe.
internal static class OmniRigRpcCallProbe
{
    [StructLayout(LayoutKind.Sequential)]
    private struct CallAttributes
    {
        internal uint Version;
        internal uint Flags;
        internal uint ServerPrincipalNameBufferLength;
        internal IntPtr ServerPrincipalName;
        internal uint ClientPrincipalNameBufferLength;
        internal IntPtr ClientPrincipalName;
        internal uint AuthenticationLevel;
        internal uint AuthenticationService;
        internal int NullSession;
        internal int KernelModeCaller;
        internal uint ProtocolSequence;
        internal int IsClientLocal;
        internal IntPtr ClientPid;
        internal uint CallStatus;
        internal int CallType;
        internal IntPtr CallLocalAddress;
        internal ushort OpNum;
        internal Guid InterfaceUuid;
    }

    internal readonly record struct Observation(
        string Operation, Guid? Session, int Status, long? Pid, int? Locality,
        uint? ProtocolSequence, ushort? OpNum, Guid? InterfaceUuid,
        OmniRigClientProcessIdentity? Identity = null, uint? CallStatus = null);

    private static readonly ConcurrentQueue<Observation> Observations = new();
    internal static bool Enabled { get; set; }
    internal static OmniRigClientProcessTracker? Tracker { get; set; }
    private static readonly ManualResetEventSlim BlockEntered = new(false);
    private static readonly ManualResetEventSlim BlockContinue = new(false);
    private static int _blockNextRead;

    internal static void ArmBlockedRead()
    {
        BlockEntered.Reset();
        BlockContinue.Reset();
        Volatile.Write(ref _blockNextRead, 1);
    }

    internal static bool WaitForBlockedRead() => BlockEntered.Wait(TimeSpan.FromSeconds(30));
    internal static void ContinueBlockedRead() => BlockContinue.Set();

    [DllImport("Rpcrt4.dll", ExactSpelling = true)]
    private static extern int RpcServerInqCallAttributesW(IntPtr binding, ref CallAttributes attributes);

    [SupportedOSPlatform("windows")]
    internal static Observation? Capture(string operation, Guid? session = null)
    {
        if (!Enabled) return null;
        var result = Query(operation, session);
        if (operation == "FreqA.get" && Interlocked.Exchange(ref _blockNextRead, 0) == 1)
        {
            Record(result with { Operation = "BeforeClientExit" });
            BlockEntered.Set();
            if (!BlockContinue.Wait(TimeSpan.FromSeconds(30)))
                throw new TimeoutException("The isolated RPC caller-exit probe timed out.");
            Record(Query("AfterClientExit", session));
        }
        if (operation == "CreateInstance" || Tracker is null) return result;
        var identity = Tracker.IdentifyCurrentCall();
        if (identity is not null && session.HasValue)
            Tracker.Observe(identity, session.Value,
                operation is "Rig1" or "FreqA.get" or "FreqA.put" ? 1 : null);
        return result with { Identity = identity };
    }

    [SupportedOSPlatform("windows")]
    internal static Observation Query(string operation, Guid? session = null)
    {
        var attributes = new CallAttributes { Version = 2, Flags = 0x10 | 0x20 };
        var status = RpcServerInqCallAttributesW(IntPtr.Zero, ref attributes);
        return status == 0
            ? new Observation(operation, session, status, attributes.ClientPid.ToInt64(),
                attributes.IsClientLocal, attributes.ProtocolSequence, attributes.OpNum, attributes.InterfaceUuid,
                CallStatus: attributes.CallStatus)
            : new Observation(operation, session, status, null, null, null, null, null);
    }

    internal static void Record(Observation? observation, Guid? session = null)
    {
        if (observation is { } value)
            Observations.Enqueue(session.HasValue ? value with { Session = session } : value);
    }

    internal static Observation[] Snapshot() => Observations.ToArray();
}
