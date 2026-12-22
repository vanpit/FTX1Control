using System;

namespace FTX1Control.Services;

internal static class ComplexFft
{
    internal static void Transform(float[] a)
    {
        var points = a.Length / 2;
        var j = 0;
        for (var i = 1; i < points; i++)
        {
            var bit = points / 2;
            while ((j & bit) != 0)
            {
                j ^= bit;
                bit >>= 1;
            }
            j ^= bit;
            if (i < j)
            {
                (a[2 * i], a[2 * j]) = (a[2 * j], a[2 * i]);
                (a[2 * i + 1], a[2 * j + 1]) = (a[2 * j + 1], a[2 * i + 1]);
            }
        }

        for (var length = 2; length <= points; length <<= 1)
        {
            var angle = -2 * Math.PI / length;
            var wLengthReal = (float)Math.Cos(angle);
            var wLengthImag = (float)Math.Sin(angle);
            for (var i = 0; i < points; i += length)
            {
                var wReal = 1f;
                var wImag = 0f;
                for (var k = 0; k < length / 2; k++)
                {
                    var evenIndex = 2 * (i + k);
                    var oddIndex = 2 * (i + k + length / 2);
                    var oddReal = a[oddIndex] * wReal - a[oddIndex + 1] * wImag;
                    var oddImag = a[oddIndex] * wImag + a[oddIndex + 1] * wReal;
                    var evenReal = a[evenIndex];
                    var evenImag = a[evenIndex + 1];
                    a[evenIndex] = evenReal + oddReal;
                    a[evenIndex + 1] = evenImag + oddImag;
                    a[oddIndex] = evenReal - oddReal;
                    a[oddIndex + 1] = evenImag - oddImag;
                    var nextReal = wLengthReal * wReal - wLengthImag * wImag;
                    wImag = wLengthReal * wImag + wLengthImag * wReal;
                    wReal = nextReal;
                }
            }
        }
    }
}
