using System;
using System.Diagnostics;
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
    internal void ParamsChange(int rigNumber, int parameters) => Notify(sink => sink.ParamsChange(rigNumber, parameters));
    internal void CustomReply(int rigNumber, object command, object reply) =>
        Notify(sink => sink.CustomReply(rigNumber, command, reply));

    private void Notify(Action<IOmniRigXEvents> callback)
    {
        IOmniRigXEvents? sink;
        lock (_sync) sink = _sink;
        if (sink is null) return;
        try { callback(sink); }
        catch (Exception exception) when (exception is COMException or InvalidComObjectException)
        {
            Trace.TraceError($"OmniRig event callback failed: {exception}");
        }
    }
}
