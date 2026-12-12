using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using FTX1Control.Services;

namespace OmniRigChecks;

internal static class ClassFactoryChecks
{
    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint flags);
    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    internal static void Run(Action<string> fail)
    {
        void Check(bool condition, string message)
        {
            if (!condition) fail(message);
        }

        var root = new TestPrototypeRoot(null);
        var factory = new OmniRigClassFactory(() => root);
        var iid = typeof(ITestPrototypeRoot).GUID;
        var hr = factory.CreateInstance(new IntPtr(1), ref iid, out var pointer);
        Check(hr == unchecked((int)0x80040110) && pointer == IntPtr.Zero, "Factory accepted aggregation.");
        iid = Guid.NewGuid();
        hr = factory.CreateInstance(IntPtr.Zero, ref iid, out pointer);
        Check(hr == unchecked((int)0x80004002) && pointer == IntPtr.Zero, "Factory accepted an unknown IID.");
        iid = typeof(ITestPrototypeRoot).GUID;
        hr = factory.CreateInstance(IntPtr.Zero, ref iid, out pointer);
        Check(hr == 0 && pointer != IntPtr.Zero, "Factory did not expose the requested IID.");
        if (pointer != IntPtr.Zero) Marshal.Release(pointer);
        var failingFactory = new OmniRigClassFactory(() => throw new InvalidOperationException("test failure"));
        hr = failingFactory.CreateInstance(IntPtr.Zero, ref iid, out pointer);
        Check(hr < 0 && pointer == IntPtr.Zero, "Factory did not return a failed HRESULT when object creation failed.");
        var independentFactory = new OmniRigClassFactory(() => new TestPrototypeRoot(null));
        iid = typeof(ITestPrototypeRoot).GUID;
        var firstHr = independentFactory.CreateInstance(IntPtr.Zero, ref iid, out var first);
        var secondHr = independentFactory.CreateInstance(IntPtr.Zero, ref iid, out var second);
        try
        {
            Check(firstHr == 0 && secondHr == 0 && first != IntPtr.Zero && second != IntPtr.Zero && first != second,
                "Factory did not create independent parent objects.");
        }
        finally
        {
            if (first != IntPtr.Zero) Marshal.Release(first);
            if (second != IntPtr.Zero) Marshal.Release(second);
        }

        Check(factory.LockServer(0) == unchecked((int)0x8000FFFF), "Factory accepted an unmatched unlock.");
        Parallel.For(0, 1000, _ => factory.LockServer(1));
        Check(factory.ServerLocks == 1000, "Factory lost concurrent locks.");
        Parallel.For(0, 1000, _ => factory.LockServer(0));
        Check(factory.ServerLocks == 0, "Factory lost concurrent unlocks.");

        Exception? error = null;
        var thread = new Thread(() =>
        {
            var init = CoInitializeEx(IntPtr.Zero, 0);
            if (init < 0) { error = Marshal.GetExceptionForHR(init); return; }
            try
            {
                var registration = new OmniRigClassObjectRegistration(Guid.NewGuid(), factory);
                Exception? wrongThread = null;
                var other = new Thread(() =>
                {
                    try { registration.Dispose(); }
                    catch (Exception exception) { wrongThread = exception; }
                });
                other.Start();
                other.Join();
                Check(wrongThread is InvalidOperationException, "Registration allowed revocation from another thread.");
                registration.Dispose();
                registration.Dispose();
            }
            catch (Exception exception) { error = exception; }
            finally { CoUninitialize(); }
        });
        thread.Start();
        thread.Join();
        Check(error is null, $"Registration lifetime failed: {error}");
    }
}
