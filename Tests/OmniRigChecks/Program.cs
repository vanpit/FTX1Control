using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using FTX1Control.Models;
using FTX1Control.Services;

namespace OmniRigChecks;

internal static class Program
{
    private static int _failures;

    private static void Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--isolated-com-host")
        {
            Environment.ExitCode = IsolatedPrototypeHost.Run();
            return;
        }
        if (args.Length != 0)
        {
            if (args.Length != 2 || args[0] != "--reference-tlb")
                throw new ArgumentException("Expected --reference-tlb <path>.");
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
        Check("Interface version", new OmniRigComServer().InterfaceVersion, 0x0101);
        Check("Prototype class not COM-visible",
            typeof(OmniRigComServer).GetCustomAttribute<ComVisibleAttribute>()?.Value, false);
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
            "Online", "FTX-1");
        var bridge = new TestPrototypeRoot.TestRadioBridge(snapshot);
        var liveRig = new OmniRigComRig(1, new OmniRigCommandArbiter(), bridge,
            OmniRigRigProfile.FullTransceiver);
        Check("Bridge snapshot frequency", liveRig.FreqA, 14_250_000);
        bridge.SetFrequency(0, 14_260_000);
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
        CheckRigVtable(bridge);
        CheckCommandFailures(snapshot);
        CheckProfileCapabilities(snapshot);
        CheckUnidentifiedClientArbitration(snapshot);

        var arbiter = new OmniRigCommandArbiter
        {
            ArbitrationEnabled = true,
            Mode = OmniRigServerMode.Enhanced
        };
        Check("Initial reservation", arbiter.TryReserve("low", OmniRigRigParam.Freq, 20), true);
        Check("Higher priority replaces", arbiter.TryReserve("high", OmniRigRigParam.Freq, 50), true);
        Check("Lower priority conflict rejected", arbiter.TryReserve("low", OmniRigRigParam.Freq, 20), false);
        CheckRegistrationDisabled();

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
        Check("Unsupported TX write is not advertised", full.IsParamWriteable(OmniRigRigParam.Tx), false);
        Check("Unsupported VFO swap is not advertised", full.IsParamWriteable(OmniRigRigParam.VfoSwap), false);
        full.Freq = 14_150_000;
        Check("Freq uses selected VFO", bridge.GetSnapshot().SubFrequencyHz, 14_150_000);
        Check("Freq preserves other VFO", bridge.GetSnapshot().MainFrequencyHz, 14_250_000);

        var main = new OmniRigComRig(1, new OmniRigCommandArbiter(), bridge,
            OmniRigRigProfile.MainReceiver);
        Check("Main-only RX is not writeable", main.IsParamWriteable(OmniRigRigParam.Rx), false);
        Check("Main-only FreqB is not writeable", main.IsParamWriteable(OmniRigRigParam.FreqB), false);
        main.FreqB = 14_300_000;
        Check("Main profile did not modify SUB", bridge.GetSnapshot().SubFrequencyHz, 14_150_000);
        main.Freq = 14_260_000;
        Check("Main profile Freq targets MAIN", bridge.GetSnapshot().MainFrequencyHz, 14_260_000);

        var sub = new OmniRigComRig(2, new OmniRigCommandArbiter(), bridge,
            OmniRigRigProfile.SubReceiver);
        Check("Sub-only FreqA is not writeable", sub.IsParamWriteable(OmniRigRigParam.FreqA), false);
        sub.FreqA = 14_300_000;
        Check("Sub profile did not modify MAIN", bridge.GetSnapshot().MainFrequencyHz, 14_260_000);
        sub.Freq = 14_160_000;
        Check("Sub profile Freq targets SUB", bridge.GetSnapshot().SubFrequencyHz, 14_160_000);
        sub.SetSimplexMode(14_170_000);
        Check("Receiver simplex targets only its VFO", bridge.GetSnapshot().SubFrequencyHz, 14_170_000);
        sub.SetSplitMode(14_180_000, 14_190_000);
        Check("Receiver profile rejected split mode", bridge.GetSnapshot().SubFrequencyHz, 14_170_000);
    }

    private static void CheckUnidentifiedClientArbitration(OmniRigRadioSnapshot snapshot)
    {
        var bridge = new TestPrototypeRoot.TestRadioBridge(snapshot);
        var arbiter = new OmniRigCommandArbiter { ArbitrationEnabled = true, Mode = OmniRigServerMode.Enhanced };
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
        arbiter.Mode = OmniRigServerMode.Compatibility;
        rig.FreqA = 14_260_000;
        Check("Compatibility mode still permits COM commands", bridge.GetSnapshot().MainFrequencyHz, 14_260_000);
    }

    private sealed class RejectingBridge(OmniRigRadioSnapshot snapshot, string rejected) : IOmniRigRadioBridge
    {
        internal List<string> Calls { get; } = new();
        public OmniRigRadioSnapshot GetSnapshot() => snapshot;
        public bool SetFrequency(int vfo, int frequencyHz) => Record($"frequency{vfo}");
        public bool SetSplit(bool enabled) => Record("split");
        public bool SetTransmitVfo(int vfo) => Record("vfo");
        public bool SetMode(int vfo, OmniRigRigParam mode) => Record("mode");
        public bool SetTransmit(bool enabled) => Record("transmit");
        public bool SendCustomCommand(object command, int replyLength, object replyEnd, out object reply)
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

    private static void CheckRegistrationDisabled()
    {
        var registration = new OmniRigRegistration();
        try
        {
            registration.Install(Environment.ProcessPath ?? string.Empty);
            Fail("COM installation must be disabled until registration and rollback are safe.");
        }
        catch (NotSupportedException) { }

        try
        {
            registration.RestoreLatest();
            Fail("Automatic recovery must be disabled until snapshots can be restored safely.");
        }
        catch (NotSupportedException) { }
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
