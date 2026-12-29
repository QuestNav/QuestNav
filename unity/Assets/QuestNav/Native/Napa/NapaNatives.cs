using System;
using System.Runtime.InteropServices;

namespace QuestNav.Native.Napa
{
    /// <summary>
    /// Mirrors <c>napa_params</c> in the published napa-vision native ABI.
    /// The package version and binary checksums are listed in native/napa/README.md.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct NapaParamsNative
    {
        /// <summary>Smallest black-square side to guarantee, in pixels.</summary>
        public int min_tag_px;

        /// <summary>Corrected payload bits, at most 3 for tag36h11.</summary>
        public int max_hamming;

        /// <summary>Grey levels between tag black and the white quiet zone.</summary>
        public int min_contrast;

        /// <summary>Dark border cells required out of 28.</summary>
        public int min_border_cells;

        /// <summary>Cell sharpening strength x100; libapriltag's default is 25.</summary>
        public int sharpening_x100;

        /// <summary>
        /// Decode dark shapes touching others only at a corner (AprilGrid, checkerboards):
        /// 0 off, 1 always, 2 only on frames where a decoded tag touches them.
        /// </summary>
        public int split_touching;
    }

    /// <summary>
    /// Mirrors <c>napa_detection</c>. Corners are x0, y0, ... in OpenCV corner order with
    /// pixel-center coordinates (pixel (0, 0)'s center is (0, 0)).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct NapaDetectionNative
    {
        public int id;
        public int hamming;
        public float decision_margin;
        public fixed double corners[8];
    }

    /// <summary>
    /// P/Invoke bindings for the Napa sparse-sampling tag36h11 detector
    /// (<c>libnapa.so</c> on Quest, <c>napa.dll</c> in the Editor).
    /// </summary>
    internal static unsafe class NapaNatives
    {
        private const string Library = "napa";

        /// <summary>Refit each decoded tag's corners to all of its outer and inner edges.</summary>
        public const uint NAPA_OPTION_FIT_TAG_EDGES = 8;

        /// <summary>
        /// Size in bytes of the <c>napa_params</c> layout the loaded library reads. It must equal
        /// <c>sizeof(NapaParamsNative)</c>.
        /// </summary>
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern int napa_params_size();

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr napa_create();

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern void napa_destroy(IntPtr detector);

        /// <summary>
        /// Detects tags in an 8-bit grayscale image. Returns the number of detections written
        /// (at most <paramref name="maxOut"/>), or a negative value on invalid input or
        /// allocation failure. <paramref name="options"/> is 0 or NAPA_OPTION flags. A detector
        /// handle is not thread-safe.
        /// </summary>
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern int napa_detect_options(
            IntPtr detector,
            byte* image,
            int width,
            int height,
            int stride,
            NapaParamsNative* parameters,
            NapaDetectionNative* output,
            int maxOut,
            int recoverShadows,
            int shadowMinTagPx,
            uint options
        );
    }
}
