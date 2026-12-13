using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FTX1Control.Services;

namespace OmniRigChecks;

internal static class ClientRegistryChecks
{
    internal static void Run()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var released = new ManualResetEventSlim();
        Guid releasedId = Guid.Empty;
        using var registry = new OmniRigClientRegistry(OmniRigClientProfiles.Default, id =>
        {
            releasedId = id;
            released.Set();
        });
        var clientCountNotifications = 0;
        registry.ActiveClientsChanged += () => Interlocked.Increment(ref clientCountNotifications);
        using var current = Process.GetCurrentProcess();
        var identity = registry.Tracker.Identify(current.Id, DateTime.UtcNow)
            ?? throw new InvalidOperationException("The current process could not be identified.");
        var firstSession = Guid.NewGuid();
        var secondSession = Guid.NewGuid();
        var first = registry.Capture(identity, firstSession, 1);
        var second = registry.Capture(identity, secondSession, 2);
        if (first.Client.Id != second.Client.Id || first.Client.Id == firstSession
            || first.Allows(OmniRigClientPermission.Ptt) || first.Allows(OmniRigClientPermission.Frequency))
            throw new InvalidOperationException("Process grouping or conservative permissions failed.");
        if (registry.GetActiveApplicationCount() != 1 || clientCountNotifications != 1)
            throw new InvalidOperationException("Rig1 and Rig2 were not counted once per application process.");
        var unknown = registry.Capture(null, firstSession, 1);
        if (unknown.Identity is not null || unknown.Client.Id == first.Client.Id || unknown.Allows(OmniRigClientPermission.Ptt))
            throw new InvalidOperationException("An unknown client inherited a process identity or permission.");
        var reusedPid = registry.Capture(identity with { CreationTimeUtc = identity.CreationTimeUtc.AddTicks(1) }, Guid.NewGuid(), 1);
        if (reusedPid.Identity is not null || reusedPid.Allows(OmniRigClientPermission.Frequency))
            throw new InvalidOperationException("A mismatched process creation time inherited an existing identity.");
        var profile = new OmniRigClientProfile("Test", 80, true, false, false, false);
        registry.UpdateProfiles(new(OmniRigClientProfile.Default,
            new[] { new OmniRigExecutableProfile(identity.ExecutablePath, profile) }));
        var updated = registry.Capture(identity, firstSession, 1);
        if (updated.Client.Id == first.Client.Id || updated.Client.Priority != 80
            || first.Client.Priority == updated.Client.Priority || !updated.Allows(OmniRigClientPermission.Frequency)
            || updated.Allows(OmniRigClientPermission.Mode) || !first.Client.Lifetime.IsCancellationRequested)
            throw new InvalidOperationException("The per-call profile snapshot did not update independently.");
        var updatedUnknown = registry.Capture(null, firstSession, 1);
        if (updatedUnknown.Client.Id == unknown.Client.Id || !unknown.Client.Lifetime.IsCancellationRequested)
            throw new InvalidOperationException("Old unknown-client cleanup could affect a new profile generation.");
        released.Reset();

        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec")!, "/d /c \"echo READY & set /p probe=\"")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true
        };
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Process test could not start.");
        var sharedSession = Guid.Empty;
        try
        {
            if (child.StandardOutput.ReadLine()?.Trim() != "READY")
                throw new InvalidOperationException("The child process did not become ready.");
            var childIdentity = registry.Tracker.Identify(child.Id, DateTime.UtcNow)
                ?? throw new InvalidOperationException("The child process could not be identified.");
            var childCall = registry.Capture(childIdentity, firstSession, 1);
            var childOnlySession = Guid.NewGuid();
            sharedSession = Guid.NewGuid();
            registry.Capture(childIdentity, childOnlySession, 1);
            registry.Capture(identity, sharedSession, 1);
            registry.Capture(childIdentity, sharedSession, 1);
            if (registry.IsAbandonedSession(childOnlySession) || registry.IsAbandonedSession(Guid.NewGuid()))
                throw new InvalidOperationException("A live or unobserved session was treated as abandoned.");
            if (childCall.Client.Id == first.Client.Id)
                throw new InvalidOperationException("Different processes shared a caller identity.");
            child.StandardInput.WriteLine("done");
            if (!child.WaitForExit(30000) || !released.Wait(TimeSpan.FromSeconds(30))
                || releasedId != childCall.Client.Id || !childCall.Client.Lifetime.IsCancellationRequested)
                throw new InvalidOperationException("The exited caller's lifetime and reservations were not released.");
            if (!SpinWait.SpinUntil(() => registry.GetActiveApplicationCount() == 1
                && Volatile.Read(ref clientCountNotifications) >= 3, TimeSpan.FromSeconds(30)))
                throw new InvalidOperationException("The active application count was not updated when a client process exited.");
            if (!SpinWait.SpinUntil(() => registry.IsAbandonedSession(childOnlySession), TimeSpan.FromSeconds(30))
                || registry.IsAbandonedSession(firstSession) || registry.IsAbandonedSession(sharedSession))
                throw new InvalidOperationException("Exit did not distinguish abandoned from shared or unknown sessions.");
        }
        finally { if (!child.HasExited) child.Kill(); }
        registry.ForgetSession(firstSession);
        registry.ForgetSession(secondSession);
        registry.ForgetSession(sharedSession);
        if (registry.GetActiveApplicationCount() != 0
            || Volatile.Read(ref clientCountNotifications) < 4)
            throw new InvalidOperationException("The client count was not updated after the last COM session ended.");
        CheckProfileUpdateCleanupRace(identity);
        Console.WriteLine("OmniRig per-process caller registry checks passed.");
    }

    private static void CheckProfileUpdateCleanupRace(OmniRigClientProcessIdentity identity)
    {
        using var releaseStarted = new ManualResetEventSlim();
        using var continueRelease = new ManualResetEventSlim();
        var released = new ConcurrentBag<Guid>();
        using var registry = new OmniRigClientRegistry(OmniRigClientProfiles.Default, id =>
        {
            releaseStarted.Set();
            if (!continueRelease.Wait(TimeSpan.FromSeconds(30)))
                throw new TimeoutException("Profile cleanup was not released.");
            released.Add(id);
        });
        var tracked = registry.Tracker.Identify(identity.ProcessId, DateTime.UtcNow)
            ?? throw new InvalidOperationException("The current process could not be tracked.");
        var session = Guid.NewGuid();
        var oldKnown = registry.Capture(tracked, session, 1);
        var oldUnknown = registry.Capture(null, session, 1);
        var update = Task.Run(() => registry.UpdateProfiles(OmniRigClientProfiles.Default));
        try
        {
            if (!releaseStarted.Wait(TimeSpan.FromSeconds(30)))
                throw new TimeoutException("Profile cleanup did not start.");
            var newKnown = registry.Capture(tracked, session, 1);
            var newUnknown = registry.Capture(null, session, 1);
            continueRelease.Set();
            update.GetAwaiter().GetResult();
            if (!released.Contains(oldKnown.Client.Id) || !released.Contains(oldUnknown.Client.Id)
                || released.Contains(newKnown.Client.Id) || released.Contains(newUnknown.Client.Id))
                throw new InvalidOperationException("Old profile cleanup released a new caller generation.");
        }
        finally
        {
            continueRelease.Set();
            update.GetAwaiter().GetResult();
        }
    }
}
