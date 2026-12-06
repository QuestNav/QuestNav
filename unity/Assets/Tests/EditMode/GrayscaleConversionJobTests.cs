using NUnit.Framework;
using QuestNav.Camera;
using Unity.Collections;
using Unity.Jobs;

namespace QuestNav.Tests
{
    public class GrayscaleConversionJobTests
    {
        private const int Width = 3;
        private const int Height = 4;
        private const int Stride = 5;
        private const byte Padding = 0xEE;

        private static byte Gray(int r, int g, int b) => (byte)((r * 77 + g * 150 + b * 29) >> 8);

        // Distinct colors per pixel, so a wrong row or column shows up
        private static (byte r, byte g, byte b) Color(int x, int y) =>
            ((byte)(40 * x + 10 * y), (byte)(255 - 30 * y), (byte)(17 * x * y));

        /// <summary>
        /// Converts a small RGBA image with one row per job index, so each index writes a whole
        /// row of a padded destination. The Editor's safety checks reject writes outside an
        /// index's own element unless the job allows them.
        /// </summary>
        private static byte[] Convert(bool flipVertically)
        {
            var source = new NativeArray<byte>(Width * Height * 4, Allocator.TempJob);
            var destination = new NativeArray<byte>(Stride * Height, Allocator.TempJob);
            try
            {
                for (int y = 0; y < Height; y++)
                {
                    for (int x = 0; x < Width; x++)
                    {
                        var (r, g, b) = Color(x, y);
                        int i = (y * Width + x) * 4;
                        source[i] = r;
                        source[i + 1] = g;
                        source[i + 2] = b;
                        source[i + 3] = 255;
                    }
                }
                for (int i = 0; i < destination.Length; i++)
                    destination[i] = Padding;

                new GrayscaleConversionJob
                {
                    Source = source,
                    Destination = destination,
                    Width = Width,
                    Height = Height,
                    Stride = Stride,
                    FlipVertically = flipVertically,
                }
                    .Schedule(Height, 1)
                    .Complete();
                return destination.ToArray();
            }
            finally
            {
                source.Dispose();
                destination.Dispose();
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ConvertsEveryRowAndLeavesThePadding(bool flipVertically)
        {
            byte[] output = Convert(flipVertically);
            for (int y = 0; y < Height; y++)
            {
                int sourceRow = flipVertically ? Height - 1 - y : y;
                for (int x = 0; x < Width; x++)
                {
                    var (r, g, b) = Color(x, sourceRow);
                    Assert.AreEqual(Gray(r, g, b), output[y * Stride + x], $"pixel ({x}, {y})");
                }
                for (int x = Width; x < Stride; x++)
                    Assert.AreEqual(Padding, output[y * Stride + x], $"padding ({x}, {y})");
            }
        }
    }
}
