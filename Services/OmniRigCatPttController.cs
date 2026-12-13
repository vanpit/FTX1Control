using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FTX1Control.Models;

namespace FTX1Control.Services;

internal sealed class OmniRigCatPttController : IDisposable
{
    private readonly RadioCommandService _commands;
    private readonly CatSerialConnection _cat;
    private readonly Func<OmniRigRadioSnapshot> _getSnapshot;
    private readonly Func<int> _getWatchdogSeconds;
    private readonly SemaphoreSlim _operation = new(1, 1);
    private readonly object _sync = new();
    private readonly Timer _watchdog;
    private Guid? _owner;
    private Guid? _sessionOwner;
    private Guid? _clientOwner;
    private bool _disposed;

    internal OmniRigCatPttController(RadioCommandService commands, CatSerialConnection cat,
        Func<OmniRigRadioSnapshot> getSnapshot, Func<int> getWatchdogSeconds)
    {
        _commands = commands;
        _cat = cat;
        _getSnapshot = getSnapshot;
        _getWatchdogSeconds = getWatchdogSeconds;
        _watchdog = new Timer(OnWatchdog, null, Timeout.Infinite, Timeout.Infinite);
    }

    internal bool IsActive => _commands.HasCatPttLease;

    internal bool SetTransmit(Guid owner, string source, bool enabled,
        CancellationToken callerLifetime = default, Guid? sessionOwner = null, bool clientManaged = false)
    {
        if (!enabled)
            return Release(source, owner: null, requireOwner: false);

        _operation.Wait();
        try
        {
            return Enable(owner, source, callerLifetime, sessionOwner ?? owner, clientManaged);
        }
        finally { _operation.Release(); }
    }

    private bool Enable(Guid owner, string source, CancellationToken callerLifetime, Guid sessionOwner, bool clientManaged)
    {
        if (callerLifetime.IsCancellationRequested)
        {
            Reject(source, "The requesting client process has exited.");
            return false;
        }
        if (_commands.HasCatPttOwner(owner)) return true;
        var seconds = _getWatchdogSeconds();
        if (seconds is < 10 or > 900)
            throw new InvalidOperationException("The CAT PTT watchdog must be between 10 and 900 seconds.");
        var snapshot = _getSnapshot();
        if (!snapshot.IsConnected || snapshot.Status != OmniRigRigStatus.Online
            || !snapshot.IsTransmitStateKnown || snapshot.IsTransmitting)
        {
            Reject(source, "CAT PTT request requires confirmed receive state.");
            return false;
        }

        if (!_commands.TryAcquireCatPtt(owner, source, out var reason))
        {
            Reject(source, reason);
            return false;
        }

        try
        {
            RunCatPtt(true, source, callerLifetime);
            lock (_sync)
            {
                _owner = owner;
                _sessionOwner = sessionOwner;
                _clientOwner = clientManaged ? owner : null;
            }
            _watchdog.Change(TimeSpan.FromSeconds(seconds), Timeout.InfiniteTimeSpan);
            _cat.Diagnostics.Record("omnirig.ptt.requested", source: source,
                reason: $"CAT PTT TX1 sent; radio confirmation is pending. Watchdog={seconds}s.");
            return true;
        }
        catch
        {
            _commands.ReleaseCatPtt(owner);
            lock (_sync) { _owner = null; _sessionOwner = null; _clientOwner = null; }
            throw;
        }
    }

    internal bool ReleaseOwnedBy(Guid owner) => Release("COM session rundown", owner, requireOwner: true);

    internal bool ReleaseClientOwnedBy(Guid owner) =>
        Release("COM client process rundown", owner: null, requireOwner: false, clientOwner: owner);

    internal bool ReleaseForShutdown() => Release("server shutdown", owner: null, requireOwner: false);

    internal bool ReleaseForDisconnect() => Release("radio disconnect", owner: null, requireOwner: false);

    private bool Release(string source, Guid? owner, bool requireOwner, Guid? sessionOwner = null,
        Guid? clientOwner = null)
    {
        _operation.Wait();
        try
        {
            Guid? current;
            Guid? currentSession;
            Guid? currentClient;
            lock (_sync) { current = _owner; currentSession = _sessionOwner; currentClient = _clientOwner; }
            if (current is null || requireOwner && current != owner
                || sessionOwner is not null && currentSession != sessionOwner
                || clientOwner is not null && currentClient != clientOwner)
            {
                if (current is not null) return true;
                var snapshot = _getSnapshot();
                if (snapshot.IsTransmitStateKnown && !snapshot.IsTransmitting) return true;
                Reject(source, "RX was requested, but CAT does not own the confirmed transmit state.");
                return false;
            }

            try
            {
                if (_commands.Connection is not null)
                    RunCatPtt(false, source);
                else
                    _cat.Diagnostics.Record("omnirig.ptt.release_unavailable", source: source,
                        reason: "CAT session is unavailable; automatic PTT resume is disabled.");
                CompleteRelease(current);
                return true;
            }
            catch (Exception exception) when (exception is IOException or TimeoutException
                or InvalidOperationException or UnauthorizedAccessException or OperationCanceledException)
            {
                _cat.Diagnostics.Record("omnirig.ptt.release_failed", source: source,
                    reason: exception.Message, critical: true);
                if (_commands.Connection is null || _disposed)
                    CompleteRelease(current);
                else
                    _watchdog.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
                return false;
            }
        }
        finally { _operation.Release(); }
    }

    private void RunCatPtt(bool enabled, string source, CancellationToken callerLifetime = default)
    {
        var connection = _commands.Connection
            ?? throw new InvalidOperationException("The radio CAT session is unavailable.");
        var operation = enabled ? "TX1" : "TX0";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var sent = _commands.RunAsync(
            () => Task.FromResult((!enabled || !callerLifetime.IsCancellationRequested) && WritePtt(enabled)),
            deadline.Token,
            () => ReferenceEquals(connection, _commands.Connection) && !connection.IsCancellationRequested
                && (!enabled || !callerLifetime.IsCancellationRequested),
            $"OmniRig.PTT.{source}.{operation}", priority: !enabled).GetAwaiter().GetResult();
        if (!sent) throw new InvalidOperationException($"CAT {operation} was not sent.");
    }

    private bool WritePtt(bool enabled)
    {
        _cat.SetCatPtt(enabled);
        return true;
    }

    private void CompleteRelease(Guid? owner)
    {
        lock (_sync)
        {
            if (owner is not null && _owner != owner) return;
            _owner = null;
            _sessionOwner = null;
            _clientOwner = null;
            _watchdog.Change(Timeout.Infinite, Timeout.Infinite);
        }
        _commands.ReleaseCatPtt(owner);
        _cat.Diagnostics.Record("omnirig.ptt.released", source: owner?.ToString("N"),
            reason: "CAT TX0 sent or CAT session ended; no automatic TX resume is scheduled.");
    }

    private void OnWatchdog(object? state)
    {
        Guid? owner;
        lock (_sync) owner = _owner;
        if (owner is null) return;
        _ = Task.Run(() =>
        {
            if (Release("CAT TX watchdog", owner, requireOwner: true))
                _cat.Diagnostics.Record("omnirig.ptt.watchdog", source: owner.Value.ToString("N"),
                    reason: "Maximum continuous CAT PTT duration elapsed.", critical: true);
        });
    }

    private void Reject(string source, string reason)
    {
        Trace.TraceWarning($"OmniRig CAT PTT rejected: {reason}");
        _cat.Diagnostics.Record("omnirig.ptt.rejected", source: source, reason: reason);
    }

    internal void OnClientSessionReleased(Guid owner)
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { Release("COM session rundown", owner: null, requireOwner: false, sessionOwner: owner); }
            catch (ObjectDisposedException) { }
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        ReleaseForShutdown();
        _disposed = true;
        _watchdog.Dispose();
        _operation.Dispose();
    }
}
