using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Threading;
using FTX1Control.Models;
using FTX1Control.Services;

namespace OmniRigChecks;

internal static class Program
{
    private static int _failures;

    private static void Main(string[] args)
    {
        if (args.Length == 5 && args[0] == "--registration-crash-probe")
        {
            RegistryJournalChecks.RunCrashProbe(args[1], args[2], args[3], args[4]);
            return;
        }
        if (args.Length is 1 or 2 && args[0] == "--isolated-com-host")
        {
            Environment.ExitCode = IsolatedPrototypeHost.Run(args.Length == 2 ? args[1] : null);
            return;
        }
        if (args.Length != 0)
        {
            if (args.Length != 2 || args[0] is not ("--reference-tlb" or "--independent-tlb"))
                throw new ArgumentException("Expected --reference-tlb <path> or --independent-tlb <path>.");
            ReferenceContractChecks.Check(args[1], Fail);
        }
        Check("OmniRigX IID", typeof(IOmniRigX).GUID,
            Guid.Parse("501A2858-3331-467A-837A-989FDEDACC7D"));
        Check("IRigX IID", typeof(IRigX).GUID,
            Guid.Parse("D30A7E51-5862-45B7-BFFA-6415917DA0CF"));
        Check("IPortBits IID", typeof(IPortBits).GUID,
            Guid.Parse("3DEE2CC8-1EA3-46E7-B8B4-3E7321F2446A"));
        Check("Events IID", typeof(IOmniRigXEvents).GUID,
            Guid.Parse("2219175F-E561-47E7-AD17-73C4D8891AA1"));
        Check("CLSID", typeof(OmniRigComServer).GUID,
            Guid.Parse("0839E8C6-ED30-4950-8087-966F970F0CAE"));
        ClassFactoryChecks.Run(Fail);
        ClientProfileChecks.Run();
        ClientProcessChecks.Run();
        ClientRegistryChecks.Run();
        ClientManagementChecks.Run();
        RegistrationOwnershipChecks.Run();
        RegistryJournalChecks.Run();
        RegistrationDefinitionChecks.Run();
        Check("Interface version", new OmniRigComServer().InterfaceVersion, 0x0101);
        Check("Prototype default COM interface",
            typeof(OmniRigComServer).GetCustomAttribute<ComDefaultInterfaceAttribute>()?.Value, typeof(IOmniRigX));
        var firstServer = new OmniRigComServer();
        var secondServer = new OmniRigComServer();
        Check("Unconfigured prototype status", firstServer.Rig1.Status, OmniRigRigStatus.NotConfigured);
        Check("Unconfigured rig type", firstServer.Rig1.RigType, "NONE");
        Check("Unconfigured readable parameters", firstServer.Rig1.ReadableParams, 0);
        Check("Unconfigured writeable parameters", firstServer.Rig1.WriteableParams, 0);
        Check("Rig1 wrapper is stable", ReferenceEquals(firstServer.Rig1, firstServer.Rig1), true);
        Check("Rig2 wrapper is stable", ReferenceEquals(firstServer.Rig2, firstServer.Rig2), true);
        Check("Rig wrappers are distinct", ReferenceEquals(firstServer.Rig1, firstServer.Rig2), false);
        Check("Parents have distinct rig wrappers", ReferenceEquals(firstServer.Rig1, secondServer.Rig1), false);
        Check("PortBits wrapper is stable", ReferenceEquals(firstServer.Rig1.PortBits, firstServer.Rig1.PortBits), true);
        Check("Rigs have distinct PortBits wrappers", ReferenceEquals(firstServer.Rig1.PortBits, firstServer.Rig2.PortBits), false);
        CheckComIdentity(firstServer);

        CheckDispId("IOmniRigX", typeof(IOmniRigX), "InterfaceVersion", 1);
        CheckDispId("IOmniRigX", typeof(IOmniRigX), "SoftwareVersion", 2);
        CheckDispId("IOmniRigX", typeof(IOmniRigX), "Rig1", 3);
        CheckDispId("IOmniRigX", typeof(IOmniRigX), "Rig2", 4);
        CheckDispId("IOmniRigX", typeof(IOmniRigX), "DialogVisible", 5);
        CheckDispId("IRigX", typeof(IRigX), "RigType", 1);
        CheckDispId("IRigX", typeof(IRigX), "ReadableParams", 2);
        CheckDispId("IRigX", typeof(IRigX), "WriteableParams", 3);
        CheckDispId("IRigX", typeof(IRigX), "Status", 6);
        CheckDispId("IRigX", typeof(IRigX), "Freq", 8);
        CheckDispId("IRigX", typeof(IRigX), "FreqA", 9);
        CheckDispId("IRigX", typeof(IRigX), "FreqB", 10);
        CheckDispId("IRigX", typeof(IRigX), "Vfo", 13);
        CheckDispId("IRigX", typeof(IRigX), "Split", 14);
        CheckDispId("IRigX", typeof(IRigX), "Mode", 18);
        CheckDispId("IRigX", typeof(IRigX), "ClearRit", 19);
        CheckDispId("IRigX", typeof(IRigX), "SetSimplexMode", 20);
        CheckDispId("IRigX", typeof(IRigX), "SetSplitMode", 21);
        CheckDispId("IRigX", typeof(IRigX), "SendCustomCommand", 23);
        CheckDispId("IRigX", typeof(IRigX), "GetRxFrequency", 24);
        CheckDispId("IRigX", typeof(IRigX), "GetTxFrequency", 25);
        CheckDispId("IRigX", typeof(IRigX), "PortBits", 26);

        Check("Unknown mask", (int)OmniRigRigParam.Unknown, 0x00000001);
        Check("Freq mask", (int)OmniRigRigParam.Freq, 0x00000002);
        Check("TX mask", (int)OmniRigRigParam.Tx, 0x00400000);
        Check("FM mask", (int)OmniRigRigParam.Fm, 0x40000000);

        var snapshot = new OmniRigRadioSnapshot(
            OmniRigRigStatus.Online, true, 14_250_000, 14_100_000,
            true, OmniRigRigParam.VfoA, OmniRigRigParam.SsbUpper, false,
            "Online", "FTX-1", IsTransmitStateKnown: true);
        var bridge = new TestPrototypeRoot.TestRadioBridge(snapshot);
        var liveRig = new OmniRigComRig(1, new OmniRigCommandArbiter(), bridge,
            OmniRigRigProfile.FullTransceiver);
        Check("Bridge snapshot frequency", liveRig.FreqA, 14_250_000);
        bridge.SetFrequency(OmniRigCommandSource.Rig1, 0, 14_260_000);
        Check("Changed bridge snapshot frequency", liveRig.FreqA, 14_260_000);
        Check("Split TX frequency", liveRig.GetTxFrequency(), 14_100_000);
        var simplexBridge = new TestPrototypeRoot.TestRadioBridge(snapshot with
        {
            IsSplit = false,
            Vfo = OmniRigRigParam.VfoB
        });
        var simplexRig = new OmniRigComRig(1, new OmniRigCommandArbiter(), simplexBridge,
            OmniRigRigProfile.FullTransceiver);
        Check("Simplex TX frequency on VFO B", simplexRig.GetTxFrequency(), 14_100_000);
        CheckToneFrequency(snapshot);
        CheckRigVtable(bridge);
        CheckCommandFailures(snapshot);
        CheckProfileCapabilities(snapshot);
        CheckReceiverRouting(snapshot);
        CheckRigCommandSources(snapshot);
        CheckUnidentifiedClientArbitration(snapshot);
        CheckEventConnectionPoint();
        CheckStaleSessionEvents();
        if (args.Length == 2 && args[0] == "--independent-tlb")
            CheckDispatchLifetime(args[1]);

        var arbiter = new OmniRigCommandArbiter
        {
            ArbitrationEnabled = true
        };
        Check("Initial reservation", arbiter.TryReserve("low", OmniRigRigParam.Freq, 20), true);
        Check("Higher priority replaces", arbiter.TryReserve("high", OmniRigRigParam.Freq, 50), true);
        Check("Lower priority conflict rejected", arbiter.TryReserve("low", OmniRigRigParam.Freq, 20), false);
        CheckRegistrationSafety();

        if (_failures == 0)
        {
            Console.WriteLine("OmniRig contract checks passed.");
            Environment.ExitCode = 0;
        }

        else
        {
            Console.WriteLine($"OmniRig contract checks failed: {_failures}");
            Environment.ExitCode = 1;
        }
    }

    private static void CheckToneFrequency(OmniRigRadioSnapshot snapshot)
    {
        OmniRigComRig Rig(OmniRigRadioSnapshot state, OmniRigRigProfile profile = OmniRigRigProfile.FullTransceiver) =>
            new(1, new OmniRigCommandArbiter(), new TestPrototypeRoot.TestRadioBridge(state), profile);

        Check("Upper-sideband tone", Rig(snapshot).FrequencyOfTone(1000), 14_251_000);
        Check("Lower-sideband tone", Rig(snapshot with { Mode = OmniRigRigParam.SsbLower }).FrequencyOfTone(1000), 14_249_000);
        Check("Receiver profile tone", Rig(snapshot with { MainMode = OmniRigRigParam.SsbLower },
            OmniRigRigProfile.MainReceiver).FrequencyOfTone(1000), 14_249_000);
        foreach (var mode in new[] { OmniRigRigParam.CwUpper, OmniRigRigParam.CwLower, OmniRigRigParam.Unknown })
        {
            try
            {
                Rig(snapshot with { Mode = mode }).FrequencyOfTone(1000);
                Fail($"Tone frequency was invented for {mode}.");
            }
            catch (COMException exception)
            {
                Check($"Unavailable {mode} tone HRESULT", exception.ErrorCode,
                    mode == OmniRigRigParam.Unknown ? unchecked((int)0x80004005) : unchecked((int)0x80004001));
            }
        }
        try
        {
            Rig(snapshot with { MainFrequencyHz = 0 }).FrequencyOfTone(1000);
            Fail("Tone frequency was invented without a confirmed receive frequency.");
        }
        catch (COMException exception)
        {
            Check("Unknown tone frequency HRESULT", exception.ErrorCode, unchecked((int)0x80004005));
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetInt32(IntPtr instance, out int value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetParameterFlag(IntPtr instance, int parameter, IntPtr value);

    private static void CheckCommandFailures(OmniRigRadioSnapshot snapshot)
    {
        void CheckFailure(string failedOperation, Action<IRigX> command, params string[] expectedCalls)
        {
            var bridge = new RejectingBridge(snapshot, failedOperation);
            var rig = new OmniRigComRig(1, new OmniRigCommandArbiter(), bridge,
                OmniRigRigProfile.FullTransceiver);
            try
            {
                command(rig);
                Fail($"Rejected {failedOperation} did not report an error.");
            }
            catch (COMException exception)
            {
                Check($"Rejected {failedOperation} HRESULT", exception.ErrorCode, unchecked((int)0x80004005));
            }
            Check($"Rejected {failedOperation} call sequence", string.Join(",", bridge.Calls),
                string.Join(",", expectedCalls));
        }

        CheckFailure("frequency0", rig => rig.FreqA = 14_250_000, "frequency0");
        CheckFailure("vfo", rig => rig.Vfo = OmniRigRigParam.VfoB, "vfo");
        CheckFailure("split", rig => rig.Split = OmniRigRigParam.SplitOn, "split");
        CheckFailure("mode", rig => rig.Mode = OmniRigRigParam.SsbUpper, "mode");
        CheckFailure("transmit", rig => rig.Tx = OmniRigRigParam.Tx, "transmit");
        CheckFailure("custom", rig => rig.SendCustomCommand(Array.Empty<byte>(), 0, Array.Empty<byte>()), "custom");
        CheckFailure("split", rig => rig.SetSimplexMode(14_250_000), "split");
        CheckFailure("frequency0", rig => rig.SetSplitMode(14_250_000, 14_260_000), "frequency0");
        CheckFailure("frequency1", rig => rig.SetSplitMode(14_250_000, 14_260_000), "frequency0", "frequency1");
        try
        {
            new OmniRigComServer().Rig1.FreqA = 14_250_000;
            Fail("A command without a configured bridge did not report an error.");
        }
        catch (COMException exception)
        {
            Check("Missing bridge HRESULT", exception.ErrorCode, unchecked((int)0x80004005));
        }
    }

    private static void CheckProfileCapabilities(OmniRigRadioSnapshot snapshot)
    {
        var bridge = new TestPrototypeRoot.TestRadioBridge(snapshot with { Vfo = OmniRigRigParam.VfoB });
        var full = new OmniRigComRig(1, new OmniRigCommandArbiter(), bridge,
            OmniRigRigProfile.FullTransceiver);
        Check("TX is readable", full.IsParamReadable(OmniRigRigParam.Tx), true);
        Check("Unconfirmed RIT is unknown", full.Rit, OmniRigRigParam.Unknown);
        Check("Unconfirmed XIT is unknown", full.Xit, OmniRigRigParam.Unknown);
        Check("Unsupported RIT is not advertised", full.IsParamReadable(OmniRigRigParam.RitOn), false);
        Check("Unsupported XIT is not advertised", full.IsParamReadable(OmniRigRigParam.XitOn), false);
        Check("CAT PTT write is advertised for the full profile", full.IsParamWriteable(OmniRigRigParam.Tx), true);
        Check("Unsupported VFO swap is not advertised", full.IsParamWriteable(OmniRigRigParam.VfoSwap), false);
        full.Freq = 14_150_000;
        Check("Freq uses selected VFO", bridge.GetSnapshot().SubFrequencyHz, 14_150_000);
        Check("Freq preserves other VFO", bridge.GetSnapshot().MainFrequencyHz, 14_250_000);

        var main = new OmniRigComRig(1, new OmniRigCommandArbiter(), bridge,
            OmniRigRigProfile.MainReceiver);
        Check("Main-only RX is not writeable", main.IsParamWriteable(OmniRigRigParam.Rx), false);
        Check("Main-only mode is readable", main.IsParamReadable(OmniRigRigParam.SsbUpper), true);
        Check("Main-only mode is not writeable", main.IsParamWriteable(OmniRigRigParam.SsbUpper), false);
        Check("Main-only FreqB is not writeable", main.IsParamWriteable(OmniRigRigParam.FreqB), false);
        main.FreqB = 14_300_000;
        Check("Main profile did not modify SUB", bridge.GetSnapshot().SubFrequencyHz, 14_150_000);
        main.Freq = 14_260_000;
        Check("Main profile Freq targets MAIN", bridge.GetSnapshot().MainFrequencyHz, 14_260_000);

        var sub = new OmniRigComRig(2, new OmniRigCommandArbiter(), bridge,
            OmniRigRigProfile.SubReceiver);
        Check("Sub-only mode is readable", sub.IsParamReadable(OmniRigRigParam.CwLower), true);
        Check("Sub-only mode is not writeable", sub.IsParamWriteable(OmniRigRigParam.CwLower), false);
        Check("Sub-only FreqA is not writeable", sub.IsParamWriteable(OmniRigRigParam.FreqA), false);
        sub.FreqA = 14_300_000;
        Check("Sub profile did not modify MAIN", bridge.GetSnapshot().MainFrequencyHz, 14_260_000);
        sub.Freq = 14_160_000;
        Check("Sub profile Freq targets SUB", bridge.GetSnapshot().SubFrequencyHz, 14_160_000);
        sub.SetSimplexMode(14_170_000);
        Check("Receiver simplex targets only its VFO", bridge.GetSnapshot().SubFrequencyHz, 14_170_000);
        sub.SetSplitMode(14_180_000, 14_190_000);
        Check("Receiver profile rejected split mode", bridge.GetSnapshot().SubFrequencyHz, 14_170_000);

        var disabled = new OmniRigComRig(2, new OmniRigCommandArbiter(), bridge, OmniRigRigProfile.Disabled);
        Check("Disabled profile status", disabled.Status, OmniRigRigStatus.Disabled);
        Check("Disabled profile status text", disabled.StatusStr, "Disabled");
        Check("Disabled profile rig type", disabled.RigType, "Disabled");
        Check("Disabled profile readable parameters", disabled.ReadableParams, 0);
        Check("Disabled profile writeable parameters", disabled.WriteableParams, 0);
        Check("Disabled profile frequency", disabled.FreqA, 0);
        Check("Disabled profile receive frequency", disabled.GetRxFrequency(), 0);
        Check("Disabled profile transmit frequency", disabled.GetTxFrequency(), 0);
        Check("Disabled profile mode", disabled.Mode, OmniRigRigParam.Unknown);
        Check("Disabled profile VFO", disabled.Vfo, OmniRigRigParam.Unknown);
        Check("Disabled profile SPLIT", disabled.Split, OmniRigRigParam.Unknown);
        Check("Disabled profile TX", disabled.Tx, OmniRigRigParam.Unknown);
        Check("Disabled profile RIT", disabled.Rit, OmniRigRigParam.Unknown);
        Check("Disabled profile XIT", disabled.Xit, OmniRigRigParam.Unknown);
        disabled.FreqA = 14_300_000;
        Check("Disabled profile did not modify the radio", bridge.GetSnapshot().MainFrequencyHz, 14_260_000);
    }

    private static void CheckReceiverRouting(OmniRigRadioSnapshot snapshot)
    {
        foreach (var vfo in new[] { OmniRigRigParam.VfoA, OmniRigRigParam.VfoB })
        foreach (var split in new[] { false, true })
        {
            var transition = new RoutingBridge(snapshot with { IsSplit = split, Vfo = vfo });
            var transitionRig = new OmniRigComRig(1, new OmniRigCommandArbiter(), transition,
                OmniRigRigProfile.FullTransceiver);
            transitionRig.SetSplitMode(7_100_000, 14_200_000);
            Check($"RX after split {vfo}/{split}", transitionRig.GetRxFrequency(), 7_100_000);
            Check($"TX after split {vfo}/{split}", transitionRig.GetTxFrequency(), 14_200_000);
        }

        var bridge = new RoutingBridge(snapshot with { IsSplit = false, Vfo = OmniRigRigParam.VfoA });
        var rig = new OmniRigComRig(1, new OmniRigCommandArbiter(), bridge,
            OmniRigRigProfile.FullTransceiver);
        rig.SetSplitMode(7_100_000, 14_200_000);
        Check("Split transition receive frequency", rig.GetRxFrequency(), 7_100_000);
        Check("Split transition transmit frequency", rig.GetTxFrequency(), 14_200_000);
        rig.Vfo = OmniRigRigParam.VfoA;
        Check("SPLIT VFO request targets opposite FT", bridge.LastTransmitVfo, 1);
        rig.Mode = OmniRigRigParam.SsbLower;
        Check("SPLIT mode targets receive side", bridge.LastModeVfo, 0);
        rig.SetSimplexMode(7_200_000);
        Check("Simplex transition receive frequency", rig.GetRxFrequency(), 7_200_000);
        Check("Simplex transition transmit frequency", rig.GetTxFrequency(), 7_200_000);

        var unknown = new RoutingBridge(snapshot with { Vfo = OmniRigRigParam.Unknown, IsSplitKnown = false });
        var unknownRig = new OmniRigComRig(1, new OmniRigCommandArbiter(), unknown,
            OmniRigRigProfile.FullTransceiver);
        Check("Unknown SPLIT is not OFF", unknownRig.Split, OmniRigRigParam.Unknown);
        Check("Unknown receive side has no frequency", unknownRig.GetRxFrequency(), 0);
        Check("Unknown transmit side has no frequency", unknownRig.GetTxFrequency(), 0);
        try
        {
            unknownRig.Freq = 7_300_000;
            Fail("An unknown receive side accepted a frequency write.");
        }
        catch (COMException exception)
        {
            Check("Unknown receive side HRESULT", exception.ErrorCode, unchecked((int)0x80004005));
        }
        try
        {
            unknownRig.Vfo = OmniRigRigParam.VfoA;
            Fail("An unknown SPLIT state accepted a VFO write.");
        }
        catch (COMException exception)
        {
            Check("Unknown SPLIT HRESULT", exception.ErrorCode, unchecked((int)0x80004005));
        }
        Check("Unknown routing did not send a command", unknown.CommandCount, 0);
    }

    private static void CheckRigCommandSources(OmniRigRadioSnapshot snapshot)
    {
        var bridge = new RoutingBridge(snapshot);
        var first = new OmniRigComRig(1, new OmniRigCommandArbiter(), bridge, OmniRigRigProfile.FullTransceiver);
        var second = new OmniRigComRig(2, new OmniRigCommandArbiter(), bridge, OmniRigRigProfile.FullTransceiver);
        first.FreqA = 14_250_000;
        second.SetSplitMode(7_100_000, 14_200_000);
        second.Vfo = OmniRigRigParam.VfoB;
        first.Mode = OmniRigRigParam.CwUpper;
        second.Tx = OmniRigRigParam.Rx;
        first.SendCustomCommand(Array.Empty<byte>(), 0, Array.Empty<byte>());
        first.SetSimplexMode(7_150_000);
        Check("Sources across rig and multi-step commands",
            string.Join(",", bridge.Sources), "Rig1,Rig2,Rig2,Rig2,Rig2,Rig1,Rig2,Rig1,Rig1,Rig1");
    }

    private static void CheckUnidentifiedClientArbitration(OmniRigRadioSnapshot snapshot)
    {
        var bridge = new TestPrototypeRoot.TestRadioBridge(snapshot);
        var arbiter = new OmniRigCommandArbiter { ArbitrationEnabled = true };
        var rig = new OmniRigComRig(1, arbiter, bridge, OmniRigRigProfile.FullTransceiver);
        try
        {
            rig.FreqA = 14_260_000;
            Fail("COM arbitration accepted an unverified client identity.");
        }
        catch (COMException exception)
        {
            Check("Unidentified client arbitration HRESULT", exception.ErrorCode, unchecked((int)0x80004001));
        }
        Check("Unidentified client did not write", bridge.GetSnapshot().MainFrequencyHz, 14_250_000);
        arbiter.ArbitrationEnabled = false;
        rig.FreqA = 14_260_000;
        Check("Compatibility mode still permits COM commands", bridge.GetSnapshot().MainFrequencyHz, 14_260_000);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int NativeTypeInfoCount(IntPtr instance, out uint count);

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static (WeakReference Rig, IntPtr Dispatch) CreateTypeInfoRig(string libraryPath)
    {
        var rig = new OmniRigComRig(1, new OmniRigCommandArbiter(), null, OmniRigRigProfile.FullTransceiver);
        typeof(OmniRigComRig).GetMethod("EnableTypeInformationForTesting", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(rig, new object[] { libraryPath });
        var unknown = Marshal.GetIUnknownForObject(rig);
        try
        {
            var iid = new Guid("00020400-0000-0000-C000-000000000046");
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unknown, in iid, out var dispatch));
            return (new WeakReference(rig), dispatch);
        }
        finally { Marshal.Release(unknown); }
    }

    private static void CheckDispatchLifetime(string libraryPath)
    {
        var rigWithoutLibrary = new OmniRigComRig(1, new OmniRigCommandArbiter(), null, OmniRigRigProfile.FullTransceiver);
        try
        {
            typeof(OmniRigComRig).GetMethod("EnableTypeInformationForTesting", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(rigWithoutLibrary, new object[] { libraryPath + ".missing" });
            Fail("A missing type library was accepted.");
        }
        catch (TargetInvocationException exception) when (exception.InnerException is System.IO.FileNotFoundException)
        {
        }
        var (rig, dispatch) = CreateTypeInfoRig(libraryPath);
        try
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Check("COM reference retains the type-info rig", rig.IsAlive, true);
            var vtable = Marshal.ReadIntPtr(dispatch);
            var count = Marshal.GetDelegateForFunctionPointer<NativeTypeInfoCount>(
                Marshal.ReadIntPtr(vtable, 3 * IntPtr.Size));
            Check("Type-info dispatch remains callable after collection", count(dispatch, out var result), 0);
            Check("Type-info dispatch reports one type", result, 1u);
        }
        finally { Marshal.Release(dispatch); }
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Check("Released type-info rig can be collected", rig.IsAlive, false);
    }

    private static void CheckEventConnectionPoint()
    {
        var server = new OmniRigComServer();
        var iid = typeof(IOmniRigXEvents).GUID;
        server.FindConnectionPoint(ref iid, out var point);
        server.EnumConnectionPoints(out var pointEnumeration);
        var points = new IConnectionPoint[1];
        Check("Enumerate event point", pointEnumeration.Next(1, points, IntPtr.Zero), 0);
        Check("Enumerated point identity", ReferenceEquals(points[0], point), true);
        pointEnumeration.Clone(out var pointClone);
        Check("Cloned point cursor", pointClone.Next(1, points, IntPtr.Zero), 1);
        pointClone.Reset();
        Check("Reset point cursor", pointClone.Next(1, points, IntPtr.Zero), 0);
        Check("Point enumeration exhaustion", pointEnumeration.Next(1, points, IntPtr.Zero), 1);
        pointEnumeration.Reset();
        Check("Point enumeration skip", pointEnumeration.Skip(1), 0);
        Check("Point enumeration skip exhaustion", pointEnumeration.Skip(1), 1);
        pointEnumeration.Reset();
        var fetched = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            Check("Point enumeration requires fetched count", pointEnumeration.Next(2, new IConnectionPoint[2], IntPtr.Zero),
                unchecked((int)0x80004003));
            Check("Partial point enumeration", pointEnumeration.Next(2, new IConnectionPoint[2], fetched), 1);
            Check("Partial point enumeration count", Marshal.ReadInt32(fetched), 1);
        }
        finally { Marshal.FreeHGlobal(fetched); }
        point.GetConnectionInterface(out var eventId);
        Check("Event connection point IID", eventId, iid);
        point.GetConnectionPointContainer(out var owner);
        Check("Event connection point owner", ReferenceEquals(owner, server), true);
        var sink = new ManagedEventSink();
        point.Advise(sink, out var cookie);
        point.EnumConnections(out var connections);
        var connectionData = new CONNECTDATA[1];
        Check("Enumerate event connection", connections.Next(1, connectionData, IntPtr.Zero), 0);
        Check("Enumerated event cookie", connectionData[0].dwCookie, cookie);
        Check("Enumerated event sink", ReferenceEquals(connectionData[0].pUnk, sink), true);
        Check("Event connection enumeration exhaustion", connections.Next(1, connectionData, IntPtr.Zero), 1);
        try
        {
            point.Advise(new ManagedEventSink(), out _);
            Fail("The reference-style single-sink connection point accepted a second sink.");
        }
        catch (COMException exception)
        {
            Check("Second event sink HRESULT", exception.ErrorCode, unchecked((int)0x80040201));
        }
        try
        {
            point.Unadvise(cookie + 1);
            Fail("An invalid connection cookie was accepted.");
        }
        catch (COMException exception)
        {
            Check("Invalid event cookie HRESULT", exception.ErrorCode, unchecked((int)0x80040200));
        }
        void Notify(string method, params object[] arguments) =>
            typeof(OmniRigComServer).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(server, arguments);
        Notify("NotifyVisibleChange");
        Notify("NotifyRigTypeChange", 1);
        Notify("NotifyStatusChange", 2);
        Notify("NotifyParamsChange", 1, 42);
        Notify("NotifyCustomReply", 2, new byte[] { 1, 2 }, new byte[] { 3, 4 });
        Check("Event callback sequence", string.Join(",", sink.Events), "visible,rig1,status2,params1:42,custom2");
        Check("Event custom byte arrays", sink.CustomBytesValid, true);
        point.Unadvise(cookie);
        connections.Reset();
        Check("Connection enumeration retains snapshot", connections.Next(1, connectionData, IntPtr.Zero), 0);
        point.EnumConnections(out var emptyConnections);
        Check("Unadvised connection enumeration", emptyConnections.Next(1, connectionData, IntPtr.Zero), 1);
        Notify("NotifyVisibleChange");
        Check("Unadvise stops callbacks", sink.Events.Count, 5);
        var replacement = new ManagedEventSink();
        point.Advise(replacement, out var replacementCookie);
        Check("Replacement event cookie differs", replacementCookie != cookie, true);
        Notify("NotifyVisibleChange");
        Check("Replacement sink receives callbacks", replacement.Events.Count, 1);
        point.Unadvise(replacementCookie);

        var failedSink = new ManagedEventSink
        {
            OnVisible = () => throw new COMException("Transient failure", unchecked((int)0x80004005))
        };
        point.Advise(failedSink, out var failedCookie);
        Notify("NotifyVisibleChange");
        point.EnumConnections(out var failedConnections);
        Check("A non-disconnection error retains the sink", failedConnections.Next(1, connectionData, IntPtr.Zero), 0);
        failedSink.OnVisible = () => throw new COMException("Client disconnected", unchecked((int)0x80010108));
        Notify("NotifyVisibleChange");
        point.EnumConnections(out var disconnectedConnections);
        Check("A disconnected sink is released", disconnectedConnections.Next(1, connectionData, IntPtr.Zero), 1);
        try
        {
            point.Unadvise(failedCookie);
            Fail("A disconnected sink retained an active cookie.");
        }
        catch (COMException exception)
        {
            Check("Disconnected event cookie HRESULT", exception.ErrorCode, unchecked((int)0x80040200));
        }
        var reentrant = new ManagedEventSink();
        var reentrantCookie = 0;
        var newCookie = 0;
        reentrant.OnVisible = () =>
        {
            point.Unadvise(reentrantCookie);
            reentrant.OnVisible = null;
            point.Advise(reentrant, out newCookie);
            throw new COMException("Previous call disconnected", unchecked((int)0x80010108));
        };
        point.Advise(reentrant, out reentrantCookie);
        Notify("NotifyVisibleChange");
        Notify("NotifyVisibleChange");
        Check("Stale callback failure preserves re-advised sink", reentrant.Events.Count, 1);
        point.Unadvise(newCookie);

        var otherServer = new OmniRigComServer();
        otherServer.FindConnectionPoint(ref iid, out var otherPoint);
        var otherSink = new ManagedEventSink();
        otherPoint.Advise(otherSink, out var otherCookie);
        Notify("NotifyVisibleChange");
        Check("Separate parent does not receive targeted callback", otherSink.Events.Count, 0);
        otherPoint.Unadvise(otherCookie);
    }

    private static void CheckStaleSessionEvents()
    {
        using var diagnostics = new CatDiagnosticsService();
        using var cat = new CatSerialConnection(diagnostics);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var state = new RadioTuningState();
        var events = new OmniRigStateEvents(state, cat);
        var oldConnection = new object();
        state.BeginRadioConfirmations(oldConnection, null, null, null, null, null, null);
        var oldBefore = state.Snapshot;
        state.ConfirmTuningForConnection(oldConnection, 0, 14_000_000, null);
        var oldAfter = state.Snapshot;
        state.EndRadioConfirmations(oldConnection);
        var connection = new object();
        state.BeginRadioConfirmations(connection, null, null, null, null, null, null);
        var server = new OmniRigComServer();
        events.Subscribe(server, OmniRigRigProfile.FullTransceiver, OmniRigRigProfile.FullTransceiver);
        var sink = new BlockingEventSink(entered, release);
        var eventId = typeof(IOmniRigXEvents).GUID;
        server.FindConnectionPoint(ref eventId, out var point);
        point.Advise(sink, out var cookie);
        try
        {
            var before = state.Snapshot;
            state.ConfirmTuningForConnection(connection, 0, 14_100_000, null);
            events.Publish(connection, before, state.Snapshot);
            if (!entered.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("The event subscriber did not start.");
            before = state.Snapshot;
            state.ConfirmTuningForConnection(connection, 1, 7_100_000, null);
            events.Publish(connection, before, state.Snapshot);
            events.Publish(oldConnection, oldBefore, oldAfter);
            release.Set();
            Check("Stale session does not discard current pending events",
                SpinWait.SpinUntil(() => (Volatile.Read(ref sink.Masks) & (int)OmniRigRigParam.FreqB) != 0,
                    TimeSpan.FromSeconds(5)), true);
        }
        finally
        {
            release.Set();
            point.Unadvise(cookie);
            state.EndRadioConfirmations(connection);
        }
    }

    private sealed class BlockingEventSink(ManualResetEventSlim entered, ManualResetEventSlim release) : IOmniRigXEvents
    {
        private int _calls;
        internal int Masks;
        public void VisibleChange() { }
        public void RigTypeChange(int rigNumber) { }
        public void StatusChange(int rigNumber) { }
        public void CustomReply(int rigNumber, object command, object reply) { }
        public void ParamsChange(int rigNumber, int parameters)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("The event subscriber was not released.");
            }
            if (rigNumber == 1) Interlocked.Or(ref Masks, parameters);
        }
    }

    private sealed class ManagedEventSink : IOmniRigXEvents
    {
        internal List<string> Events { get; } = new();
        internal bool CustomBytesValid { get; private set; }
        internal Action? OnVisible { get; set; }
        public void VisibleChange()
        {
            OnVisible?.Invoke();
            Events.Add("visible");
        }
        public void RigTypeChange(int rigNumber) => Events.Add($"rig{rigNumber}");
        public void StatusChange(int rigNumber) => Events.Add($"status{rigNumber}");
        public void ParamsChange(int rigNumber, int parameters) => Events.Add($"params{rigNumber}:{parameters}");
        public void CustomReply(int rigNumber, object command, object reply)
        {
            Events.Add($"custom{rigNumber}");
            CustomBytesValid = command is byte[] sent && sent.SequenceEqual(new byte[] { 1, 2 })
                && reply is byte[] received && received.SequenceEqual(new byte[] { 3, 4 });
        }
    }

    private sealed class RoutingBridge(OmniRigRadioSnapshot initial) : IOmniRigRadioBridge
    {
        private OmniRigRadioSnapshot _snapshot = initial;
        internal int CommandCount { get; private set; }
        internal int LastTransmitVfo { get; private set; } = -1;
        internal int LastModeVfo { get; private set; } = -1;
        internal List<OmniRigCommandSource> Sources { get; } = new();
        public OmniRigRadioSnapshot GetSnapshot() => _snapshot;
        public bool SetFrequency(OmniRigCommandSource source, int vfo, int frequencyHz, OmniRigRadioSnapshot? expected = null, bool requireSameRouting = false)
        {
            Sources.Add(source);
            CommandCount++;
            _snapshot = vfo == 0 ? _snapshot with { MainFrequencyHz = frequencyHz }
                : _snapshot with { SubFrequencyHz = frequencyHz };
            return true;
        }
        public bool SetSplit(OmniRigCommandSource source, bool enabled, OmniRigRadioSnapshot? expected = null)
        {
            Sources.Add(source);
            CommandCount++;
            var receiveVfo = _snapshot.Vfo == OmniRigRigParam.VfoB ? 1 : 0;
            var transmitVfo = _snapshot.IsSplit ? 1 - receiveVfo : receiveVfo;
            receiveVfo = enabled ? 1 - transmitVfo : transmitVfo;
            _snapshot = _snapshot with { IsSplit = enabled,
                Vfo = receiveVfo == 0 ? OmniRigRigParam.VfoA : OmniRigRigParam.VfoB };
            return true;
        }
        public bool SetTransmitVfo(OmniRigCommandSource source, int vfo, OmniRigRadioSnapshot? expected = null)
        {
            Sources.Add(source);
            CommandCount++;
            LastTransmitVfo = vfo;
            var receiveVfo = _snapshot.IsSplit ? 1 - vfo : vfo;
            _snapshot = _snapshot with { Vfo = receiveVfo == 0 ? OmniRigRigParam.VfoA : OmniRigRigParam.VfoB };
            return true;
        }
        public bool SetMode(OmniRigCommandSource source, int vfo, OmniRigRigParam mode, OmniRigRadioSnapshot? expected = null)
        { Sources.Add(source); CommandCount++; LastModeVfo = vfo; return true; }
        public bool SetTransmit(OmniRigCommandSource source, bool enabled)
        { Sources.Add(source); CommandCount++; return true; }
        public bool SetSimplexMode(OmniRigCommandSource source, OmniRigRadioSnapshot expected, int vfo, int frequencyHz) =>
            SetSplit(source, false) && SetFrequency(source, vfo, frequencyHz);
        public bool SetSplitMode(OmniRigCommandSource source, OmniRigRadioSnapshot expected,
            int rxVfo, int rxFrequencyHz, int txVfo, int txFrequencyHz) =>
            SetFrequency(source, rxVfo, rxFrequencyHz) && SetFrequency(source, txVfo, txFrequencyHz)
            && SetSplit(source, true);
        public bool SendCustomCommand(OmniRigCommandSource source, object command, int replyLength, object replyEnd, out object reply)
        {
            Sources.Add(source);
            CommandCount++;
            reply = Array.Empty<byte>();
            return true;
        }
    }

    private sealed class RejectingBridge(OmniRigRadioSnapshot snapshot, string rejected) : IOmniRigRadioBridge
    {
        internal List<string> Calls { get; } = new();
        public OmniRigRadioSnapshot GetSnapshot() => snapshot;
        public bool SetFrequency(OmniRigCommandSource source, int vfo, int frequencyHz, OmniRigRadioSnapshot? expected = null, bool requireSameRouting = false) => Record($"frequency{vfo}");
        public bool SetSplit(OmniRigCommandSource source, bool enabled, OmniRigRadioSnapshot? expected = null) => Record("split");
        public bool SetTransmitVfo(OmniRigCommandSource source, int vfo, OmniRigRadioSnapshot? expected = null) => Record("vfo");
        public bool SetMode(OmniRigCommandSource source, int vfo, OmniRigRigParam mode, OmniRigRadioSnapshot? expected = null) => Record("mode");
        public bool SetTransmit(OmniRigCommandSource source, bool enabled) => Record("transmit");
        public bool SetSimplexMode(OmniRigCommandSource source, OmniRigRadioSnapshot expected, int vfo, int frequencyHz) =>
            SetSplit(source, false) && SetFrequency(source, vfo, frequencyHz);
        public bool SetSplitMode(OmniRigCommandSource source, OmniRigRadioSnapshot expected,
            int rxVfo, int rxFrequencyHz, int txVfo, int txFrequencyHz) =>
            SetFrequency(source, rxVfo, rxFrequencyHz) && SetFrequency(source, txVfo, txFrequencyHz)
            && SetSplit(source, true);
        public bool SendCustomCommand(OmniRigCommandSource source, object command, int replyLength, object replyEnd, out object reply)
        {
            reply = Array.Empty<byte>();
            return Record("custom");
        }

        private bool Record(string operation)
        {
            Calls.Add(operation);
            return operation != rejected;
        }
    }

    private static void CheckRigVtable(IOmniRigRadioBridge bridge)
    {
        var rig = new OmniRigComRig(1, new OmniRigCommandArbiter(), bridge,
            OmniRigRigProfile.FullTransceiver);
        var pointer = Marshal.GetComInterfaceForObject(rig, typeof(IRigX));
        var flag = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            var vtable = Marshal.ReadIntPtr(pointer);
            var getFrequency = Marshal.GetDelegateForFunctionPointer<GetInt32>(
                Marshal.ReadIntPtr(vtable, (7 + 7) * IntPtr.Size));
            int frequency;
            Check("IRigX Freq vtable HRESULT", getFrequency(pointer, out frequency), 0);
            Check("IRigX Freq vtable value", frequency, 14_260_000);

            var isReadable = Marshal.GetDelegateForFunctionPointer<GetParameterFlag>(
                Marshal.ReadIntPtr(vtable, (7 + 3) * IntPtr.Size));
            Marshal.WriteInt32(flag, unchecked((int)0x12340000));
            Check("IRigX IsParamReadable vtable HRESULT",
                isReadable(pointer, (int)OmniRigRigParam.Freq, flag), 0);
            Check("IRigX IsParamReadable VARIANT_BOOL width and value",
                Marshal.ReadInt32(flag), unchecked((int)0x1234ffff));
            Marshal.WriteInt32(flag, unchecked((int)0x56780000));
            Check("IRigX IsParamReadable false vtable HRESULT",
                isReadable(pointer, (int)OmniRigRigParam.Rit0, flag), 0);
            Check("IRigX IsParamReadable false VARIANT_BOOL width and value",
                Marshal.ReadInt32(flag), unchecked((int)0x56780000));
        }
        finally
        {
            Marshal.FreeHGlobal(flag);
            Marshal.Release(pointer);
        }
    }

    private static void CheckComIdentity(OmniRigComServer server)
    {
        var parent = Marshal.GetComInterfaceForObject(server, typeof(IOmniRigX));
        var rig1 = Marshal.GetIUnknownForObject(server.Rig1);
        var rig1Again = Marshal.GetIUnknownForObject(server.Rig1);
        var rig2 = Marshal.GetIUnknownForObject(server.Rig2);
        var port = Marshal.GetIUnknownForObject(server.Rig1.PortBits);
        var portAgain = Marshal.GetIUnknownForObject(server.Rig1.PortBits);
        var otherPort = Marshal.GetIUnknownForObject(server.Rig2.PortBits);
        try
        {
            Check("Rig1 IUnknown identity", rig1 == rig1Again, true);
            Check("Distinct rig IUnknown identities", rig1 == rig2, false);
            Check("PortBits IUnknown identity", port == portAgain, true);
            Check("Distinct PortBits IUnknown identities", port == otherPort, false);
        }
        finally
        {
            Marshal.Release(parent);
            Marshal.Release(otherPort);
            Marshal.Release(portAgain);
            Marshal.Release(port);
            Marshal.Release(rig2);
            Marshal.Release(rig1Again);
            Marshal.Release(rig1);
        }
    }

    private static void CheckRegistrationSafety()
    {
        var registration = new OmniRigRegistration();
        var missingExecutable = Path.Combine(Path.GetTempPath(), "FTX1Control-missing-" + Guid.NewGuid().ToString("N") + ".exe");
        try
        {
            registration.Install(missingExecutable);
            Fail("COM installation accepted a missing executable.");
        }
        catch (FileNotFoundException exception) when (exception.FileName == missingExecutable) { }
    }

    private static void CheckDispId(string typeName, Type type, string memberName, int expected)
    {
        var member = type.GetMember(memberName).FirstOrDefault();
        if (member is null)
        {
            Fail($"{typeName}.{memberName} missing");
            return;
        }
        var attribute = member.GetCustomAttribute<DispIdAttribute>();
        Check($"{typeName}.{memberName} DISPID", attribute?.Value, expected);
    }

    private static void Check<T>(string name, T actual, T expected)
    {
        if (!Equals(actual, expected))
        {
            Fail($"{name}: expected {expected}, actual {actual}");
        }
    }

    private static void Fail(string message)
    {
        _failures++;
        Console.Error.WriteLine(message);
    }
}
