using System;
using FTX1Control.Models;

internal sealed class CatEventSink(Action<int, int> onParameters) : IOmniRigXEvents
{
    public void VisibleChange() => throw new InvalidOperationException("Unexpected visibility event.");
    public void RigTypeChange(int rigNumber) => throw new InvalidOperationException("Unexpected rig type event.");
    public void StatusChange(int rigNumber) => throw new InvalidOperationException("Unexpected status event.");
    public void ParamsChange(int rigNumber, int parameters) => onParameters(rigNumber, parameters);
    public void CustomReply(int rigNumber, object command, object reply) =>
        throw new InvalidOperationException("Unexpected custom reply event.");
}
