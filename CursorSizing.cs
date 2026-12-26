using System;
using System.Collections.Generic;

namespace BounceCursor
{
    /// <summary>Pure size calculations (no Win32 calls) used to pick and size cursor images.</summary>
    internal static class CursorSizing
    {
        public const int DefaultBaseSize = 32;
        private const int MaxBaseSize = 256;

        /// <summary>
        /// Pixel size of the cursor at a given DPI. At the default pointer size Windows uses the
        /// stepped SM_CXCURSOR metric (32/48/64/96/128); an enlarged pointer
        /// (Settings > Accessibility > Mouse pointer) scales linearly with the DPI.
        /// </summary>
        public static int GetTargetSize(int baseSize, int dpi, int metricForDpi)
        {
            if (baseSize <= DefaultBaseSize) return metricForDpi > 0 ? metricForDpi : DefaultBaseSize;
            return (int)Math.Round(Math.Min(baseSize, MaxBaseSize) * dpi / 96.0, MidpointRounding.AwayFromZero);
        }

        /// <summary>
        /// Picks the smallest frame that is at least as large as the target (so we only ever
        /// downscale when possible), otherwise the largest frame. Returns 0 if there are none.
        /// </summary>
        public static int PickFrameSize(IReadOnlyList<int> frameSizes, int target)
        {
            int atLeast = 0, largest = 0;
            foreach (int size in frameSizes)
            {
                if (size > largest) largest = size;
                if (size >= target && (atLeast == 0 || size < atLeast)) atLeast = size;
            }
            return atLeast != 0 ? atLeast : largest;
        }

        /// <summary>Reads the square frame sizes in a .cur file. Empty for .ani or invalid data.</summary>
        public static List<int> ReadCurFrameSizes(byte[] data)
        {
            var sizes = new List<int>();
            // ICONDIR: reserved = 0, type = 2 (cursor), count; followed by 16-byte entries.
            if (data.Length < 6 || BitConverter.ToUInt16(data, 0) != 0 || BitConverter.ToUInt16(data, 2) != 2) return sizes;

            int count = BitConverter.ToUInt16(data, 4);
            for (int i = 0; i < count && 6 + (i + 1) * 16 <= data.Length; i++)
            {
                int width = data[6 + i * 16], height = data[7 + i * 16];
                if (width == height) sizes.Add(width == 0 ? 256 : width); // 0 means 256
            }
            return sizes;
        }
    }
}
