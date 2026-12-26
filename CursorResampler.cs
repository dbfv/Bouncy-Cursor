using System;
using System.Numerics;

namespace BounceCursor
{
    /// <summary>
    /// Shrinks an image that Windows will stretch back up bilinearly. A plain downscale would come
    /// back blurry, so the small image is refined until its stretched version matches the original.
    /// Images are square, 4 bytes per pixel, premultiplied BGRA.
    /// </summary>
    internal static class CursorResampler
    {
        public static byte[] ShrinkForStretch(byte[] image, int size, int newSize)
        {
            var ideal = new Vector4[size * size]; // B, G, R, A
            for (int i = 0; i < ideal.Length; i++)
                ideal[i] = new Vector4(image[i * 4], image[i * 4 + 1], image[i * 4 + 2], image[i * 4 + 3]);

            Kernel down = Kernel.Cubic(size, newSize), up = Kernel.Bilinear(newSize, size);
            Vector4[] result = down.Apply(ideal);
            Clamp(result);

            // Blur is most visible on small cursors, and those are also the cheap ones to refine.
            int passes = size <= 96 ? 10 : size <= 192 ? 3 : 0;
            for (int pass = 0; pass < passes; pass++)
            {
                Vector4[] error = up.Apply(result);
                for (int i = 0; i < error.Length; i++) error[i] = ideal[i] - error[i];

                Vector4[] correction = down.Apply(error);
                for (int i = 0; i < result.Length; i++) result[i] += correction[i];
                Clamp(result);
            }

            var bytes = new byte[result.Length * 4];
            for (int i = 0; i < result.Length; i++)
                for (int c = 0; c < 4; c++) bytes[i * 4 + c] = (byte)(result[i][c] + 0.5f);
            return bytes;
        }

        /// <summary>Keeps values valid: alpha in 0..255 and premultiplied colors no larger than alpha.</summary>
        private static void Clamp(Vector4[] pixels)
        {
            for (int i = 0; i < pixels.Length; i++)
                pixels[i] = Vector4.Clamp(pixels[i], Vector4.Zero, new Vector4(Math.Clamp(pixels[i].W, 0f, 255f)));
        }

        /// <summary>Resampling weights for one axis; applied to both.</summary>
        private sealed class Kernel
        {
            private readonly int _from, _to;
            private readonly int[][] _index;
            private readonly float[][] _weight;

            private Kernel(int from, int to, double radius, Func<double, double> filter)
            {
                _from = from;
                _to = to;
                _index = new int[to][];
                _weight = new float[to][];

                double stretch = Math.Max(1.0, (double)from / to); // widen the filter when shrinking
                for (int i = 0; i < to; i++)
                {
                    double center = (i + 0.5) * from / to - 0.5;
                    int first = (int)Math.Ceiling(center - radius * stretch), last = (int)Math.Floor(center + radius * stretch);
                    _index[i] = new int[last - first + 1];
                    _weight[i] = new float[last - first + 1];

                    double sum = 0;
                    for (int j = first; j <= last; j++) sum += filter(Math.Abs(j - center) / stretch);
                    for (int j = first; j <= last; j++)
                    {
                        _index[i][j - first] = Math.Clamp(j, 0, from - 1);
                        _weight[i][j - first] = (float)(filter(Math.Abs(j - center) / stretch) / sum);
                    }
                }
            }

            public static Kernel Bilinear(int from, int to) => new(from, to, 1, x => Math.Max(0, 1 - x));

            public static Kernel Cubic(int from, int to) => new(from, to, 2, x =>
                x < 1 ? (1.5 * x - 2.5) * x * x + 1 :
                x < 2 ? ((-0.5 * x + 2.5) * x - 4) * x + 2 : 0);

            public Vector4[] Apply(Vector4[] src)
            {
                var rows = new Vector4[_to * _from]; // width resampled, height still "from"
                for (int x = 0; x < _to; x++)
                {
                    int[] index = _index[x];
                    float[] weight = _weight[x];
                    for (int y = 0; y < _from; y++)
                    {
                        Vector4 sum = Vector4.Zero;
                        for (int k = 0; k < index.Length; k++) sum += src[y * _from + index[k]] * weight[k];
                        rows[y * _to + x] = sum;
                    }
                }

                var result = new Vector4[_to * _to];
                for (int y = 0; y < _to; y++)
                {
                    Span<Vector4> target = result.AsSpan(y * _to, _to);
                    for (int k = 0; k < _index[y].Length; k++)
                    {
                        ReadOnlySpan<Vector4> row = rows.AsSpan(_index[y][k] * _to, _to);
                        float weight = _weight[y][k];
                        for (int x = 0; x < row.Length; x++) target[x] += row[x] * weight;
                    }
                }
                return result;
            }
        }
    }
}
