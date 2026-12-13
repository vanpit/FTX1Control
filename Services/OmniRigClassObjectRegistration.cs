using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;

[assembly: InternalsVisibleTo("OmniRigChecks")]

namespace FTX1Control.Services;

[ComVisible(true)]
[Guid("00000001-0000-0000-C000-000000000046")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IOmniRigClassFactory
{
    [PreserveSig] int CreateInstance(IntPtr outer, ref Guid iid, out IntPtr instance);
    [PreserveSig] int LockServer(int locked);
}

[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
[SupportedOSPlatform("windows")]
public sealed class OmniRigClassFactory : IOmniRigClassFactory
{
    private readonly Func<object> _createInstance;
    private int _serverLocks;

    public OmniRigClassFactory(Func<object> createInstance) =>
        _createInstance = createInstance ?? throw new ArgumentNullException(nameof(createInstance));

    // Locks are tracked only; they do not yet control application shutdown.
    internal int ServerLocks => Volatile.Read(ref _serverLocks);

    public int CreateInstance(IntPtr outer, ref Guid iid, out IntPtr instance)
    {
        var observation = OmniRigRpcCallProbe.Capture("CreateInstance");
        instance = IntPtr.Zero;
        if (outer != IntPtr.Zero)
        {
            OmniRigRpcCallProbe.Record(observation);
            return unchecked((int)0x80040110); // CLASS_E_NOAGGREGATION
        }

        Guid? sessionId = null;
        try
        {
            var value = _createInstance() ?? throw new InvalidOperationException("The COM factory returned no object.");
            sessionId = (value as FTX1Control.Models.OmniRigComServer)?.Session.Id;
            var unknown = Marshal.GetIUnknownForObject(value);
            try { return Marshal.QueryInterface(unknown, in iid, out instance); }
            finally { Marshal.Release(unknown); }
        }
        catch (Exception exception)
        {
            instance = IntPtr.Zero;
            return Marshal.GetHRForException(exception);
        }
        finally { OmniRigRpcCallProbe.Record(observation, sessionId); }
    }

    public int LockServer(int locked)
    {
        while (true)
        {
            var count = Volatile.Read(ref _serverLocks);
            if (locked == 0 ? count == 0 : count == int.MaxValue)
                return unchecked((int)0x8000FFFF); // E_UNEXPECTED
            var next = locked == 0 ? count - 1 : count + 1;
            if (Interlocked.CompareExchange(ref _serverLocks, next, count) == count)
                return 0;
        }
    }
}

[SupportedOSPlatform("windows")]
internal sealed class OmniRigClassObjectRegistration : IDisposable
{
    [DllImport("ole32.dll")]
    private static extern int CoRegisterClassObject(ref Guid clsid, IntPtr factory, uint context, uint flags, out uint cookie);
    [DllImport("ole32.dll")]
    private static extern int CoRevokeClassObject(uint cookie);

    private readonly OmniRigClassFactory _factory;
    private readonly int _threadId;
    private uint _cookie;
    private bool _registered;

    // The caller must initialize COM and revoke on the same thread before uninitializing it.
    internal OmniRigClassObjectRegistration(Guid clsid, OmniRigClassFactory factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _threadId = Environment.CurrentManagedThreadId;
        var pointer = Marshal.GetIUnknownForObject(factory);
        try
        {
            Marshal.ThrowExceptionForHR(CoRegisterClassObject(ref clsid, pointer, 4, 1, out _cookie));
            _registered = true;
        }
        finally
        {
            Marshal.Release(pointer);
            GC.KeepAlive(factory);
        }
    }

    public void Dispose()
    {
        if (!_registered) return;
        if (Environment.CurrentManagedThreadId != _threadId)
            throw new InvalidOperationException("The class object must be revoked on its registration thread.");
        Marshal.ThrowExceptionForHR(CoRevokeClassObject(_cookie));
        _registered = false;
        GC.KeepAlive(_factory);
    }
}
