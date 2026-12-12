using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace FTX1Control.Models;

[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class OmniRigEventConnectionPoint(IConnectionPointContainer owner) : IConnectionPoint
{
    private readonly object _sync = new();
    private IOmniRigXEvents? _sink;
    private int _cookie;

    public void GetConnectionInterface(out Guid iid) => iid = typeof(IOmniRigXEvents).GUID;

    public void GetConnectionPointContainer(out IConnectionPointContainer container) => container = owner;

    public void Advise(object sink, out int cookie)
    {
        if (sink is not IOmniRigXEvents events)
            throw new COMException("The sink does not implement IOmniRigXEvents.", unchecked((int)0x80040202));

        lock (_sync)
        {
            if (_sink is not null)
                throw new COMException("This connection point already has a sink.", unchecked((int)0x80040201));
            _cookie = _cookie == int.MaxValue ? 1 : _cookie + 1;
            _sink = events;
            cookie = _cookie;
        }
    }

    public void Unadvise(int cookie)
    {
        lock (_sync)
        {
            if (_sink is null || cookie != _cookie)
                throw new COMException("The connection cookie is not active.", unchecked((int)0x80040200));
            _sink = null;
        }
    }

    public void EnumConnections(out IEnumConnections connections)
    {
        lock (_sync)
        {
            connections = new OmniRigConnectionEnumerator(_sink is null
                ? Array.Empty<CONNECTDATA>()
                : new[] { new CONNECTDATA { dwCookie = _cookie, pUnk = _sink } });
        }
    }

    internal void VisibleChange() => Notify(sink => sink.VisibleChange());
    internal void RigTypeChange(int rigNumber) => Notify(sink => sink.RigTypeChange(rigNumber));
    internal void StatusChange(int rigNumber) => Notify(sink => sink.StatusChange(rigNumber));
    internal void StatusChange(int rigNumber, int cookie) =>
        Notify(sink => sink.StatusChange(rigNumber), cookie);
    internal void ParamsChange(int rigNumber, int parameters) => Notify(sink => sink.ParamsChange(rigNumber, parameters));
    internal int ActiveCookie { get { lock (_sync) return _sink is null ? 0 : _cookie; } }
    internal void ParamsChange(int rigNumber, int parameters, int cookie) =>
        Notify(sink => sink.ParamsChange(rigNumber, parameters), cookie);
    internal void CustomReply(int rigNumber, object command, object reply) =>
        Notify(sink => sink.CustomReply(rigNumber, command, reply));

    private void Notify(Action<IOmniRigXEvents> callback, int? expectedCookie = null)
    {
        IOmniRigXEvents? sink;
        int cookie;
        lock (_sync)
        {
            sink = _sink;
            cookie = _cookie;
            if (expectedCookie.HasValue && expectedCookie != cookie) return;
        }
        if (sink is null) return;
        try { callback(sink); }
        catch (TargetException exception) when (OperatingSystem.IsWindows() && Marshal.IsComObject(sink))
        {
            Trace.TraceError($"OmniRig event callback failed: {exception}");
            if (IsDisconnectedComObject(sink))
                ForgetSink(sink, cookie);
        }
        catch (Exception exception) when (exception is COMException or InvalidComObjectException)
        {
            Trace.TraceError($"OmniRig event callback failed: {exception}");
            if (exception is InvalidComObjectException
                || exception is COMException com && IsDisconnected(com.ErrorCode))
                ForgetSink(sink, cookie);
        }
    }

    private void ForgetSink(IOmniRigXEvents sink, int cookie)
    {
        lock (_sync)
        {
            if (_cookie == cookie && ReferenceEquals(_sink, sink))
                _sink = null;
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool IsDisconnectedComObject(object sink)
    {
        try
        {
            var unknown = Marshal.GetIUnknownForObject(sink);
            try
            {
                var iid = new Guid("00020400-0000-0000-C000-000000000046");
                var result = Marshal.QueryInterface(unknown, in iid, out var dispatch);
                if (dispatch != IntPtr.Zero) Marshal.Release(dispatch);
                return IsDisconnected(result);
            }
            finally { Marshal.Release(unknown); }
        }
        catch (COMException exception)
        {
            Trace.TraceError($"OmniRig event sink probe failed: {exception}");
            return IsDisconnected(exception.ErrorCode);
        }
        catch (InvalidComObjectException exception)
        {
            Trace.TraceError($"OmniRig event sink is invalid: {exception}");
            return true;
        }
    }

    private static bool IsDisconnected(int errorCode) => errorCode is
        unchecked((int)0x80010108) or // RPC_E_DISCONNECTED
        unchecked((int)0x80010007) or // RPC_E_SERVER_DIED
        unchecked((int)0x80010012) or // RPC_E_SERVER_DIED_DNE
        unchecked((int)0x800401FD) or // CO_E_OBJNOTCONNECTED
        unchecked((int)0x800706BA);   // RPC_S_SERVER_UNAVAILABLE
}
