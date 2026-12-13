using System;
using System.Runtime.InteropServices;
using FTX1Control.Models;

internal sealed class CatEventSink(Action<int, int> onParameters, Action<int>? onStatus = null) : IOmniRigXEvents
{
    public void VisibleChange() => throw new InvalidOperationException("Unexpected visibility event.");
    public void RigTypeChange(int rigNumber) => throw new InvalidOperationException("Unexpected rig type event.");
    public void StatusChange(int rigNumber)
    {
        if (onStatus is null) throw new InvalidOperationException("Unexpected status event.");
        onStatus(rigNumber);
    }

    public void ParamsChange(int rigNumber, int parameters) => onParameters(rigNumber, parameters);
    public void CustomReply(int rigNumber, object command, object reply) =>
        throw new InvalidOperationException("Unexpected custom reply event.");
}

internal sealed class FailingEventSink : IOmniRigXEvents
{
    public void VisibleChange() { }
    public void RigTypeChange(int rigNumber) { }
    public void StatusChange(int rigNumber) { }
    public void ParamsChange(int rigNumber, int parameters) =>
        throw new COMException("Simulated client callback failure.", unchecked((int)0x80004005));
    public void CustomReply(int rigNumber, object command, object reply) { }
}

[ComVisible(true)]
[Guid("2219175F-E561-47E7-AD17-73C4D8891AA1")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IRawOmniRigDispatch
{
    [PreserveSig] int GetTypeInfoCount(out uint count);
    [PreserveSig] int GetTypeInfo(uint index, uint locale, out IntPtr typeInfo);
    [PreserveSig] int GetIDsOfNames(ref Guid interfaceId, IntPtr names, uint count, uint locale, IntPtr ids);
    [PreserveSig] int Invoke(int dispatchId, ref Guid interfaceId, uint locale, ushort flags,
        IntPtr parameters, IntPtr result, IntPtr exceptionInfo, IntPtr argumentError);
}

[StructLayout(LayoutKind.Sequential)]
internal struct RawDispatchExceptionInfo
{
    public ushort Code;
    public ushort Reserved;
    public IntPtr Source;
    public IntPtr Description;
    public IntPtr HelpFile;
    public int HelpContext;
    public IntPtr ReservedPointer;
    public IntPtr DeferredFillIn;
    public int StatusCode;
}

[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class DispatchFailureSink : IRawOmniRigDispatch
{
    public int InvokeCount { get; private set; }

    public int GetTypeInfoCount(out uint count) { count = 0; return 0; }
    public int GetTypeInfo(uint index, uint locale, out IntPtr typeInfo) { typeInfo = IntPtr.Zero; return 0; }
    public int GetIDsOfNames(ref Guid interfaceId, IntPtr names, uint count, uint locale, IntPtr ids) => 0;

    public int Invoke(int dispatchId, ref Guid interfaceId, uint locale, ushort flags,
        IntPtr parameters, IntPtr result, IntPtr exceptionInfo, IntPtr argumentError)
    {
        InvokeCount++;
        if (dispatchId != 4 || interfaceId != Guid.Empty || flags != 1)
            return unchecked((int)0x80020003);
        Marshal.StructureToPtr(new RawDispatchExceptionInfo
        {
            Code = 7,
            Source = Marshal.StringToBSTR("Simulated COM sink"),
            Description = Marshal.StringToBSTR("Simulated dispatch exception"),
            StatusCode = unchecked((int)0x8004BEEF)
        }, exceptionInfo, false);
        Marshal.WriteInt32(argumentError, 1);
        return unchecked((int)0x80020009);
    }
}
