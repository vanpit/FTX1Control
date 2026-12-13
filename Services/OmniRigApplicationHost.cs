using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using FTX1Control.Models;
using FTX1Control.ViewModels;

namespace FTX1Control.Services;

[SupportedOSPlatform("windows")]
internal sealed class OmniRigApplicationHost : IDisposable
{
    private readonly object _sync = new();
    private readonly OmniRigLocalServer _server;
    private bool _accepting = true;

    internal OmniRigApplicationHost(MainViewModel viewModel, Guid classId, string libraryPath)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryPath);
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
        lock (_sync)
        {
            if (!_accepting) return;
            _accepting = false;
        }
        _server.Dispose();
    }
}
