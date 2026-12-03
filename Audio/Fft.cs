using System;

namespace VoiceChanger.Audio;

/// <summary>
/// Minimal radix-2 complex FFT on separate real/imaginary arrays.
/// Forward transform (inverse=false) is unnormalised; inverse (inverse=true) is
/// scaled by 1/n. This is the convention assumed by the DSP in this project.
/// </summary>
internal static class Fft
{
    public static void Run(double[] re, double[] im, int n, bool inverse)
    {
        if (re.Length < n || im.Length < n)
            throw new ArgumentException("buffers too small");

        // --- bit reversal -------------------------------------------------
        int bit = n >> 1;
        int j = 0;
        for (int i = 1; i < n; i++)
        {
            int b = bit;
            while ((j & b) != 0) { j ^= b; b >>= 1; }
            j |= b;
            if (i < j)
            {
                Swap(re, i, j);
                Swap(im, i, j);
            }
        }

        // --- butterflies --------------------------------------------------
        int mmax = 1;
        while (n > mmax)
        {
            int istep = mmax << 1;
            double theta = (inverse ? 1.0 : -1.0) * (2.0 * Math.PI / istep);
            double wpr = Math.Cos(theta);
            double wpi = Math.Sin(theta);
            double wr = 1.0, wi = 0.0;

            for (int m = 0; m < mmax; m++)
            {
                for (int i = m; i < n; i += istep)
                {
                    int i2 = i + mmax;
                    double tr = wr * re[i2] - wi * im[i2];
                    double ti = wr * im[i2] + wi * re[i2];
                    re[i2] = re[i] - tr;
                    im[i2] = im[i] - ti;
                    re[i] += tr;
                    im[i] += ti;
                }
                double nwr = wr * wpr - wi * wpi;
                wi = wr * wpi + wi * wpr;
                wr = nwr;
            }
            mmax = istep;
        }

        if (inverse)
        {
            double inv = 1.0 / n;
            for (int i = 0; i < n; i++)
            {
                re[i] *= inv;
                im[i] *= inv;
            }
        }
    }

    private static void Swap(double[] a, int i, int j)
    {
        double t = a[i];
        a[i] = a[j];
        a[j] = t;
    }
}
