using System;
using System.Runtime.InteropServices;

namespace FTX1Control.Models;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal static class OmniRigDispatchEventInvoker
{
    private const int DispatchMethod = 1;
    private const uint LocaleUserDefault = 0x0400;

    private static int VariantSize => IntPtr.Size == 8 ? 24 : 16;

    private static readonly Guid NullIid = Guid.Empty;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeDispParams
    {
        public IntPtr Arguments;
        public IntPtr NamedArguments;
        public int ArgumentCount;
        public int NamedArgumentCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeExcepInfo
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

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DispatchInvoke(
        IntPtr dispatch,
        int dispatchId,
        ref Guid interfaceId,
        uint locale,
        short flags,
        ref NativeDispParams parameters,
        IntPtr result,
        IntPtr exceptionInfo,
        IntPtr argumentError);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DeferredExceptionFill(ref NativeExcepInfo exceptionInfo);

    [DllImport("oleaut32.dll", PreserveSig = true)]
    private static extern int VariantClear(IntPtr variant);

    internal static void ValidateSink(object sink)
    {
        var sourceDispatch = GetSourceDispatch(sink);
        Marshal.Release(sourceDispatch);
    }

    internal static string Invoke(object sink, int dispatchId, out int hresult, params object?[] arguments)
    {
        var sourceDispatch = GetSourceDispatch(sink);
        try
        {
            return InvokeSource(sourceDispatch, dispatchId, arguments, out hresult);
        }
        finally
        {
            Marshal.Release(sourceDispatch);
        }
    }

    private static IntPtr GetSourceDispatch(object sink)
    {
        var unknown = Marshal.GetIUnknownForObject(sink);
        try
        {
            var sourceIid = typeof(IOmniRigXEvents).GUID;
            var result = Marshal.QueryInterface(unknown, in sourceIid, out var sourceDispatch);
            if (result < 0)
                throw new COMException($"QueryInterface for IOmniRigXEvents {sourceIid:B} failed.",
                    result);
            if (sourceDispatch == IntPtr.Zero)
                throw new COMException("QueryInterface for IOmniRigXEvents returned a null pointer.",
                    unchecked((int)0x80004003));

            return sourceDispatch;
        }
        finally
        {
            Marshal.Release(unknown);
        }
    }

    private static string InvokeSource(IntPtr sourceDispatch, int dispatchId, object?[] arguments,
        out int hresult)
    {
        var argumentPointer = IntPtr.Zero;
        var exceptionPointer = IntPtr.Zero;
        var argumentErrorPointer = IntPtr.Zero;
        var initializedVariants = 0;
        var parameters = new NativeDispParams { ArgumentCount = arguments.Length };
        try
        {
            if (arguments.Length > 0)
            {
                argumentPointer = Marshal.AllocCoTaskMem(checked(arguments.Length * VariantSize));
                for (var index = 0; index < arguments.Length; index++)
                {
                    var variant = IntPtr.Add(argumentPointer,
                        checked((arguments.Length - index - 1) * VariantSize));
                    Marshal.GetNativeVariantForObject(arguments[index], variant);
                    initializedVariants++;
                }
                parameters.Arguments = argumentPointer;
            }

            exceptionPointer = Marshal.AllocCoTaskMem(Marshal.SizeOf<NativeExcepInfo>());
            Marshal.StructureToPtr(new NativeExcepInfo(), exceptionPointer, false);
            argumentErrorPointer = Marshal.AllocCoTaskMem(sizeof(uint));
            Marshal.WriteInt32(argumentErrorPointer, -1);

            var vtable = Marshal.ReadIntPtr(sourceDispatch);
            var invokePointer = Marshal.ReadIntPtr(vtable, 6 * IntPtr.Size);
            var invoke = Marshal.GetDelegateForFunctionPointer<DispatchInvoke>(invokePointer);
            var nullIid = NullIid;
            var rawArguments = DescribeArguments(argumentPointer, arguments.Length);
            var result = invoke(sourceDispatch, dispatchId, ref nullIid, LocaleUserDefault,
                DispatchMethod, ref parameters, IntPtr.Zero, exceptionPointer, argumentErrorPointer);
            hresult = result;
            if (result < 0)
                throw CreateInvokeException(result, exceptionPointer, argumentErrorPointer,
                    dispatchId, rawArguments);
            return $"DISPID={dispatchId};Flags=DISPATCH_METHOD;IID_NULL;rgvarg=[{rawArguments}]";
        }
        finally
        {
            if (exceptionPointer != IntPtr.Zero)
            {
                var exceptionInfo = Marshal.PtrToStructure<NativeExcepInfo>(exceptionPointer);
                FreeBStr(exceptionInfo.Source);
                FreeBStr(exceptionInfo.Description);
                FreeBStr(exceptionInfo.HelpFile);
                Marshal.FreeCoTaskMem(exceptionPointer);
            }
            if (argumentErrorPointer != IntPtr.Zero)
                Marshal.FreeCoTaskMem(argumentErrorPointer);
            if (argumentPointer != IntPtr.Zero)
            {
                for (var index = 0; index < initializedVariants; index++)
                {
                    var variant = IntPtr.Add(argumentPointer, index * VariantSize);
                    var clearResult = VariantClear(variant);
                    if (clearResult < 0)
                        Marshal.ThrowExceptionForHR(clearResult);
                }
                Marshal.FreeCoTaskMem(argumentPointer);
            }
        }
    }

    private static COMException CreateInvokeException(
        int result,
        IntPtr exceptionPointer,
        IntPtr argumentErrorPointer,
        int dispatchId,
        string rawArguments)
    {
        var exceptionInfo = Marshal.PtrToStructure<NativeExcepInfo>(exceptionPointer);
        if (exceptionInfo.DeferredFillIn != IntPtr.Zero)
        {
            var fill = Marshal.GetDelegateForFunctionPointer<DeferredExceptionFill>(
                exceptionInfo.DeferredFillIn);
            var fillResult = fill(ref exceptionInfo);
            if (fillResult < 0)
                exceptionInfo.StatusCode = fillResult;
            Marshal.StructureToPtr(exceptionInfo, exceptionPointer, false);
        }

        var argumentError = unchecked((uint)Marshal.ReadInt32(argumentErrorPointer));
        var source = ReadBStr(exceptionInfo.Source);
        var description = ReadBStr(exceptionInfo.Description);
        var helpFile = ReadBStr(exceptionInfo.HelpFile);
        var details = $"IDispatch::Invoke failed; DISPID={dispatchId}; " +
            $"HRESULT=0x{result:X8}; EXCEPINFO.wCode={exceptionInfo.Code}; " +
            $"EXCEPINFO.scode=0x{exceptionInfo.StatusCode:X8}; " +
            $"EXCEPINFO.source={source}; EXCEPINFO.description={description}; " +
            $"EXCEPINFO.helpFile={helpFile}; EXCEPINFO.helpContext={exceptionInfo.HelpContext}; " +
            $"puArgErr={argumentError}; rgvarg=[{rawArguments}].";
        return new COMException(details, result);
    }

    private static string DescribeArguments(IntPtr arguments, int count)
    {
        if (count == 0) return string.Empty;
        var values = new string[count];
        for (var index = 0; index < count; index++)
        {
            var variant = IntPtr.Add(arguments, index * VariantSize);
            var type = unchecked((ushort)Marshal.ReadInt16(variant));
            values[index] = type == 3
                ? $"VT_I4:{Marshal.ReadInt32(variant, 8)}"
                : $"VT_{type}";
        }
        return string.Join(",", values);
    }

    private static string ReadBStr(IntPtr value) =>
        value == IntPtr.Zero ? string.Empty : Marshal.PtrToStringBSTR(value) ?? string.Empty;

    private static void FreeBStr(IntPtr value)
    {
        if (value != IntPtr.Zero)
            Marshal.FreeBSTR(value);
    }
}
