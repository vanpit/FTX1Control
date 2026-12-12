using System;

namespace FTX1Control.Services;

public sealed class OmniRigRegistration
{
    public const string ProgId = "OmniRig.OmniRigX";
    public const string OmniRigClsId = "{0839E8C6-ED30-4950-8087-966F970F0CAE}";
    public const string OmniRigLibId = "{4FE359C5-A58F-459D-BE95-CA559FB4F270}";

    public void Install(string executablePath) =>
        throw new NotSupportedException("OmniRig COM registration is disabled: the server and recovery mechanism are incomplete.");

    public void RestoreLatest() =>
        throw new NotSupportedException("Automatic OmniRig registration recovery is disabled: the existing snapshots cannot reliably restore the registry.");
}
