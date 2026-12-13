using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using FTX1Control.Services;

namespace FTX1Control.Models;

[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class OmniRigEventConnectionPoint(
    IConnectionPointContainer owner,
    Action<string, string?, string?>? recordDiagnostic = null) : IConnectionPoint
{
    private readonly object _sync = new();
    private object? _sink;
    private int _cookie;

    public void GetConnectionInterface(out Guid iid)
    {
        (owner as OmniRigComServer)?.ObserveCaller();
        iid = typeof(IOmniRigXEvents).GUID;
    }

    public void GetConnectionPointContainer(out IConnectionPointContainer container)
    {
        (owner as OmniRigComServer)?.ObserveCaller();
        container = owner;
    }

    public void Advise(object sink, out int cookie)
    {
        (owner as OmniRigComServer)?.ObserveCaller();
        if (OperatingSystem.IsWindows())
            OmniRigRpcCallProbe.Record(OmniRigRpcCallProbe.Capture("Advise",
                (owner as OmniRigComServer)?.Session.Id));
        var isComObject = OperatingSystem.IsWindows() && Marshal.IsComObject(sink);
        if (OperatingSystem.IsWindows() && Marshal.IsComObject(sink))
        {
            try
            {
                OmniRigDispatchEventInvoker.ValidateSink(sink);
            }
            catch (Exception exception)
            {
                recordDiagnostic?.Invoke("omnirig.com.advise.failed", null,
                    $"HRESULT=0x{exception.HResult:X8}; Invocation=IDispatch::Invoke; " +
                    $"sink={Describe(sink)}; {exception.Message}");
                throw;
            }
        }
        else if (sink is not IOmniRigXEvents)
        {
            recordDiagnostic?.Invoke("omnirig.com.advise.failed", null,
                $"HRESULT=0x80040202; sink type={sink?.GetType().FullName ?? "<null>"}");
            throw new COMException("The sink does not implement IOmniRigXEvents.", unchecked((int)0x80040202));
        }

        var invocation = isComObject ? "IDispatch::Invoke" : "Managed";
        lock (_sync)
        {
            if (_sink is not null)
            {
                recordDiagnostic?.Invoke("omnirig.com.advise.failed", null,
                    "HRESULT=0x80040201; one sink is already advised for this parent.");
                throw new COMException("This connection point already has a sink.", unchecked((int)0x80040201));
            }
            _cookie = _cookie == int.MaxValue ? 1 : _cookie + 1;
            _sink = sink;
            cookie = _cookie;
        }
        recordDiagnostic?.Invoke("omnirig.com.advise", $"cookie={cookie}",
            $"HRESULT=0x00000000; Invocation={invocation}; sink={Describe(sink)}");
    }

    public void Unadvise(int cookie)
    {
        (owner as OmniRigComServer)?.ObserveCaller();
        lock (_sync)
        {
            if (_sink is null || cookie != _cookie)
            {
                recordDiagnostic?.Invoke("omnirig.com.unadvise.failed", $"cookie={cookie}",
                    "HRESULT=0x80040200; cookie is not active.");
                throw new COMException("The connection cookie is not active.", unchecked((int)0x80040200));
            }
            _sink = null;
        }
        recordDiagnostic?.Invoke("omnirig.com.unadvise", $"cookie={cookie}", "HRESULT=0x00000000");
    }

    public void EnumConnections(out IEnumConnections connections)
    {
        (owner as OmniRigComServer)?.ObserveCaller();
        lock (_sync)
        {
            connections = new OmniRigConnectionEnumerator(_sink is null
                ? Array.Empty<CONNECTDATA>()
                : new[] { new CONNECTDATA { dwCookie = _cookie, pUnk = _sink } });
        }
    }

    internal void VisibleChange() => Notify("VisibleChange", null, 1, null, sink => sink.VisibleChange());
    internal void RigTypeChange(int rigNumber) => Notify("RigTypeChange", $"Rig={rigNumber}",
        2, new object?[] { rigNumber }, sink => sink.RigTypeChange(rigNumber));
    internal void StatusChange(int rigNumber) => Notify("StatusChange", $"Rig={rigNumber}",
        3, new object?[] { rigNumber }, sink => sink.StatusChange(rigNumber));
    internal void StatusChange(int rigNumber, int cookie) =>
        Notify("StatusChange", $"Rig={rigNumber}", 3, new object?[] { rigNumber },
            sink => sink.StatusChange(rigNumber), cookie);
    internal void ParamsChange(int rigNumber, int parameters) =>
        Notify("ParamsChange", $"Rig={rigNumber};Mask={parameters}", 4,
            new object?[] { rigNumber, parameters }, sink => sink.ParamsChange(rigNumber, parameters));
    internal int ActiveCookie { get { lock (_sync) return _sink is null ? 0 : _cookie; } }
    internal void ParamsChange(int rigNumber, int parameters, int cookie) =>
        Notify("ParamsChange", $"Rig={rigNumber};Mask={parameters}", 4,
            new object?[] { rigNumber, parameters }, sink => sink.ParamsChange(rigNumber, parameters), cookie);
    internal void CustomReply(int rigNumber, object command, object reply) =>
        Notify("CustomReply", $"Rig={rigNumber}", 5, new object?[] { rigNumber, command, reply },
            sink => sink.CustomReply(rigNumber, command, reply));

    private void Notify(string eventName, string? diagnosticArguments, int dispatchId, object?[]? arguments,
        Action<IOmniRigXEvents> managedCallback,
        int? expectedCookie = null)
    {
        object? sink;
        int cookie;
        lock (_sync)
        {
            sink = _sink;
            cookie = _cookie;
            if (expectedCookie.HasValue && expectedCookie != cookie)
            {
                recordDiagnostic?.Invoke("omnirig.event.skipped", diagnosticArguments,
                    $"Event={eventName}; expected cookie={expectedCookie}; active cookie={cookie}.");
                return;
            }
        }
        var call = diagnosticArguments is null ? eventName : $"{eventName};{diagnosticArguments}";
        if (sink is null)
        {
            recordDiagnostic?.Invoke("omnirig.event.delivery", call, "HRESULT=0x80040201; no advised sink.");
            return;
        }
        var isComObject = OperatingSystem.IsWindows() && Marshal.IsComObject(sink);
        var invocation = isComObject ? "IDispatch::Invoke" : "Managed";
        var invocationDetails = string.Empty;
        var callbackHresult = 0;
        try
        {
            if (OperatingSystem.IsWindows() && Marshal.IsComObject(sink))
                invocationDetails = OmniRigDispatchEventInvoker.Invoke(sink, dispatchId, out callbackHresult,
                    arguments ?? Array.Empty<object?>());
            else if (sink is IOmniRigXEvents managedEvents)
                managedCallback(managedEvents);
            else
                throw new InvalidCastException("The advised event sink no longer supports its event interface.");
            recordDiagnostic?.Invoke("omnirig.event.delivery", call,
                $"HRESULT=0x{callbackHresult:X8}; Invocation={invocation}; {invocationDetails}; " +
                $"cookie={cookie}; sink={Describe(sink)}");
        }
        catch (Exception exception)
        {
            var hresult = exception.HResult;
            Trace.TraceError($"OmniRig {eventName} callback failed (0x{hresult:X8}): {exception}");
            recordDiagnostic?.Invoke("omnirig.event.delivery", call,
                $"HRESULT=0x{hresult:X8}; Invocation={invocation}; cookie={cookie}; sink={Describe(sink)}; {exception.Message}");
            if (exception is InvalidComObjectException
                || exception is COMException com && IsDisconnected(com.ErrorCode)
                || exception is TargetException && OperatingSystem.IsWindows() && Marshal.IsComObject(sink)
                    && IsDisconnectedComObject(sink))
                ForgetSink(sink, cookie);
        }
    }

    private static string Describe(object sink) =>
        $"{sink.GetType().FullName}; ComObject={OperatingSystem.IsWindows() && Marshal.IsComObject(sink)}";

    private void ForgetSink(object sink, int cookie)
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
