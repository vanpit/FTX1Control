using System;
using FTX1Control.Models;

namespace FTX1Control.Services;

internal static class OmniRigModeMap
{
    internal static OmniRigRigParam FromCat(char? code) => code is char value
        ? char.ToUpperInvariant(value) switch
        {
            '1' => OmniRigRigParam.SsbLower,
            '2' => OmniRigRigParam.SsbUpper,
            '3' => OmniRigRigParam.CwUpper,
            '4' or 'B' => OmniRigRigParam.Fm,
            '5' or 'D' => OmniRigRigParam.Am,
            '6' or '8' => OmniRigRigParam.DigitalLower,
            '7' => OmniRigRigParam.CwLower,
            '9' or 'C' => OmniRigRigParam.DigitalUpper,
            _ => OmniRigRigParam.Unknown
        }
        : OmniRigRigParam.Unknown;

    internal static char ToCat(OmniRigRigParam mode) => mode switch
    {
        OmniRigRigParam.SsbLower => '1',
        OmniRigRigParam.SsbUpper => '2',
        OmniRigRigParam.CwUpper => '3',
        OmniRigRigParam.Fm => '4',
        OmniRigRigParam.Am => '5',
        OmniRigRigParam.CwLower => '7',
        OmniRigRigParam.DigitalLower => '8',
        OmniRigRigParam.DigitalUpper => 'C',
        _ => '\0'
    };
}
