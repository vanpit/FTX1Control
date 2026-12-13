using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

internal sealed class ImportSink : ITypeLibImporterNotifySink
{
    public void ReportEvent(ImporterEventKind kind, int code, string message)
    {
        Console.WriteLine("{0}: 0x{1:X8} {2}", kind, code, message);
    }

    public System.Reflection.Assembly ResolveRef(object typeLib)
    {
        throw new NotSupportedException("The generated interop requires an unresolved external type library.");
    }
}

internal static class Program
{
    [DllImport("oleaut32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void LoadTypeLibEx(string path, int registrationKind, out ITypeLib library);

    private static int Main(string[] args)
    {
        try
        {
            if (args.Length != 2) throw new ArgumentException("Expected type library and output assembly paths.");
            ITypeLib library;
            LoadTypeLibEx(args[0], 2, out library);
            try
            {
                var converter = new TypeLibConverter();
                var assembly = converter.ConvertTypeLibToAssembly(library, args[1],
                    TypeLibImporterFlags.None, new ImportSink(), null, null, null, null);
                assembly.Save(System.IO.Path.GetFileName(args[1]));
            }
            finally { Marshal.ReleaseComObject(library); }
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }
}
