using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace FTX1Control.Models;

internal sealed class ComSnapshotEnumerator<T>(T[] values, int initialIndex = 0)
{
    private readonly object _sync = new();
    private int _index = initialIndex;

    internal int Next(int count, T[] destination, IntPtr fetched)
    {
        if (count < 0 || (destination is not null && destination.Length < count))
            return unchecked((int)0x80070057);
        if ((count != 1 && fetched == IntPtr.Zero) || (count > 0 && destination is null))
            return unchecked((int)0x80004003);

        lock (_sync)
        {
            var available = Math.Min(count, values.Length - _index);
            if (available > 0)
                Array.Copy(values, _index, destination!, 0, available);
            _index += available;
            if (fetched != IntPtr.Zero) Marshal.WriteInt32(fetched, available);
            return available == count ? 0 : 1;
        }
    }

    internal int Skip(int count)
    {
        if (count < 0) return unchecked((int)0x80070057);
        lock (_sync)
        {
            var available = Math.Min(count, values.Length - _index);
            _index += available;
            return available == count ? 0 : 1;
        }
    }

    internal void Reset()
    {
        lock (_sync) _index = 0;
    }

    internal ComSnapshotEnumerator<T> Clone()
    {
        lock (_sync) return new ComSnapshotEnumerator<T>(values, _index);
    }
}

[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class OmniRigConnectionPointEnumerator : IEnumConnectionPoints
{
    private readonly ComSnapshotEnumerator<IConnectionPoint> _enumerator;
    internal OmniRigConnectionPointEnumerator(IConnectionPoint[] points) => _enumerator = new(points);
    private OmniRigConnectionPointEnumerator(ComSnapshotEnumerator<IConnectionPoint> enumerator) => _enumerator = enumerator;
    public int Next(int count, IConnectionPoint[] points, IntPtr fetched) => _enumerator.Next(count, points, fetched);
    public int Skip(int count) => _enumerator.Skip(count);
    public void Reset() => _enumerator.Reset();
    public void Clone(out IEnumConnectionPoints points) => points = new OmniRigConnectionPointEnumerator(_enumerator.Clone());
}

[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class OmniRigConnectionEnumerator : IEnumConnections
{
    private readonly ComSnapshotEnumerator<CONNECTDATA> _enumerator;
    internal OmniRigConnectionEnumerator(CONNECTDATA[] connections) => _enumerator = new(connections);
    private OmniRigConnectionEnumerator(ComSnapshotEnumerator<CONNECTDATA> enumerator) => _enumerator = enumerator;
    public int Next(int count, CONNECTDATA[] connections, IntPtr fetched) => _enumerator.Next(count, connections, fetched);
    public int Skip(int count) => _enumerator.Skip(count);
    public void Reset() => _enumerator.Reset();
    public void Clone(out IEnumConnections connections) => connections = new OmniRigConnectionEnumerator(_enumerator.Clone());
}
