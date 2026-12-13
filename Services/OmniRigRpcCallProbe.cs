using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace FTX1Control.Services;

// Enabled only by the isolated application-process probe, never by normal hosting.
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
        uint? ProtocolSequence, ushort? OpNum, Guid? InterfaceUuid);

    private static readonly ConcurrentQueue<Observation> Observations = new();
    internal static bool Enabled { get; set; }

    [DllImport("Rpcrt4.dll", ExactSpelling = true)]
    private static extern int RpcServerInqCallAttributesW(IntPtr binding, ref CallAttributes attributes);

    [SupportedOSPlatform("windows")]
    internal static Observation? Capture(string operation, Guid? session = null)
    {
        if (!Enabled) return null;
        var attributes = new CallAttributes { Version = 2, Flags = 0x10 | 0x20 };
        var status = RpcServerInqCallAttributesW(IntPtr.Zero, ref attributes);
        return status == 0
            ? new Observation(operation, session, status, attributes.ClientPid.ToInt64(),
                attributes.IsClientLocal, attributes.ProtocolSequence, attributes.OpNum, attributes.InterfaceUuid)
            : new Observation(operation, session, status, null, null, null, null, null);
    }

    internal static void Record(Observation? observation, Guid? session = null)
    {
        if (observation is { } value)
            Observations.Enqueue(session.HasValue ? value with { Session = session } : value);
    }

    internal static Observation[] Snapshot() => Observations.ToArray();
}
