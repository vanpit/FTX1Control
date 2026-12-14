using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace FTX1Control.Services;

internal sealed class LatestValueCommandPump(Func<string, string, Task> send)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();
    private bool _running;

    internal void Enqueue(string property, string value)
    {
        lock (_gate)
        {
            if (_values.ContainsKey(property))
                _values[property] = value;
            else
            {
                _values.Add(property, value);
                _order.Enqueue(property);
            }
            if (_running)
                return;
            _running = true;
        }
        _ = DrainAsync();
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            string property;
            string value;
            lock (_gate)
            {
                if (_order.Count == 0)
                {
                    _running = false;
                    return;
                }
                property = _order.Dequeue();
                value = _values[property];
                _values.Remove(property);
            }
            await send(property, value).ConfigureAwait(false);
        }
    }
}
