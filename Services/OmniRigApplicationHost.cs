using System;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using FTX1Control.Models;
using FTX1Control.ViewModels;

namespace FTX1Control.Services;

[SupportedOSPlatform("windows")]
internal sealed class OmniRigApplicationHost : IDisposable
{
    private readonly object _sync = new();
    private readonly OmniRigLocalServer _server;
    private readonly ManualResetEventSlim _stopped = new();
    private bool _accepting = true;
    private ExceptionDispatchInfo? _shutdownError;

    internal OmniRigApplicationHost(MainViewModel viewModel, Guid classId, string libraryPath)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryPath);
        libraryPath = Path.GetFullPath(libraryPath);
        if (!File.Exists(libraryPath))
            throw new FileNotFoundException("The independent OmniRig type library was not found.", libraryPath);
        OmniRigTypeInfoDispatch.VerifyActivationContextForTesting();
        _server = new OmniRigLocalServer(classId, () =>
        {
            lock (_sync)
            {
                if (!_accepting)
                    throw new COMException("The OmniRig host is shutting down.", unchecked((int)0x80010108));
                OmniRigTypeInfoDispatch.VerifyActivationContextForTesting();
                var server = viewModel.CreateOmniRigServer();
                server.EnableTypeInformationForTesting(libraryPath);
                return server;
            }
        });
    }

    public void Dispose()
    {
        Stop(null);
    }

    internal bool TryStop(Func<bool> canStop) => Stop(canStop);

    private bool Stop(Func<bool>? canStop)
    {
        bool stop;
        lock (_sync)
        {
            if (_accepting && canStop is not null && !canStop()) return false;
            stop = _accepting;
            _accepting = false;
        }
        if (stop)
        {
            try { _server.Dispose(); }
            catch (Exception exception) { _shutdownError = ExceptionDispatchInfo.Capture(exception); }
            finally { _stopped.Set(); }
        }
        else _stopped.Wait();
        _shutdownError?.Throw();
        return true;
    }
}
