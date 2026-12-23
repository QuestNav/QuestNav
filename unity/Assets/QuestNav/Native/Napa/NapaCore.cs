using System;
using System.Collections.Generic;
using QuestNav.Native.AprilTag;

namespace QuestNav.Native.Napa
{
    /// <summary>
    /// Managed owner of one native NAPA detector and its reusable result buffer.
    /// Not thread-safe: use one instance per camera stream.
    /// </summary>
    internal sealed unsafe class NapaCore : IDisposable
    {
        public const int MaxDetections = 64;

        // libapriltag corner i is NAPA corner AprilTagCornerOrder[i]: NAPA starts at the
        // official artwork's bottom-right (its codes are the artwork turned 180 degrees),
        // libapriltag at its bottom-left
        private static readonly int[] AprilTagCornerOrder = { 1, 0, 3, 2 };

        // NAPA puts pixel (0, 0)'s center at (0, 0); libapriltag puts it at (0.5, 0.5)
        private const double AprilTagPixelOffset = 0.5;

        private IntPtr handle;

        // NapaDetector's defaults in napa-vision 1.1.0, except max_hamming and split_touching.
        // libapriltag corrects 2 bits here, and a false positive costs more than a missed tag.
        // Splitting is meant for calibration boards, so it stays off
        private NapaParamsNative parameters = new NapaParamsNative
        {
            min_tag_px = 22,
            max_hamming = 2,
            min_contrast = 20,
            min_border_cells = 22,
            sharpening_x100 = 25,
            split_touching = 0,
        };
        private readonly NapaDetectionNative[] results = new NapaDetectionNative[MaxDetections];

        /// <summary>
        /// Whether to refit each tag's corners to all of its outer and inner edges. Experimental
        /// and off by default. It never changes which tags are found.
        /// </summary>
        public bool FitTagEdges { get; set; }

        public NapaCore()
        {
            // A layout mismatch would make the library read past or short of the struct
            int nativeSize = NapaNatives.napa_params_size();
            if (nativeSize != sizeof(NapaParamsNative))
                throw new InvalidOperationException(
                    $"napa_params is {nativeSize} bytes in the loaded library but "
                        + $"{sizeof(NapaParamsNative)} in QuestNav; see native/napa/README.md"
                );

            handle = NapaNatives.napa_create();
            if (handle == IntPtr.Zero)
                throw new InvalidOperationException("napa_create failed");
        }

        /// <summary>
        /// Detects tags in an 8-bit grayscale image with a top-left origin and replaces the
        /// contents of <paramref name="detections"/>, converted to libapriltag conventions.
        /// </summary>
        public void Detect(
            byte* gray,
            int width,
            int height,
            int stride,
            List<TagDetection> detections
        )
        {
            if (handle == IntPtr.Zero)
                throw new ObjectDisposedException(nameof(NapaCore));
            detections.Clear();

            fixed (NapaDetectionNative* output = results)
            fixed (NapaParamsNative* p = &parameters)
            {
                int count = NapaNatives.napa_detect_options(
                    handle,
                    gray,
                    width,
                    height,
                    stride,
                    p,
                    output,
                    MaxDetections,
                    0,
                    0,
                    FitTagEdges ? NapaNatives.NAPA_OPTION_FIT_TAG_EDGES : 0
                );
                // -1: invalid image or parameters; -2: allocation failed
                if (count < 0)
                    throw new InvalidOperationException($"napa_detect_options returned {count}");
                for (int i = 0; i < count; i++)
                {
                    detections.Add(ToTagDetection(output[i].id, output[i].corners));
                }
            }
        }

        /// <summary>
        /// Converts NAPA's corners (x0, y0, ... in OpenCV order, pixel centers at integers) to a
        /// detection in libapriltag's corner order and pixel convention.
        /// </summary>
        internal static TagDetection ToTagDetection(int id, double* napaCorners) =>
            new TagDetection(
                id,
                Corner(napaCorners, 0),
                Corner(napaCorners, 1),
                Corner(napaCorners, 2),
                Corner(napaCorners, 3)
            );

        /// <summary>libapriltag corner <paramref name="i"/> from NAPA's corners.</summary>
        private static Point2D Corner(double* napaCorners, int i)
        {
            int k = AprilTagCornerOrder[i];
            return new Point2D
            {
                x = napaCorners[2 * k] + AprilTagPixelOffset,
                y = napaCorners[2 * k + 1] + AprilTagPixelOffset,
            };
        }

        public void Dispose()
        {
            if (handle != IntPtr.Zero)
            {
                NapaNatives.napa_destroy(handle);
                handle = IntPtr.Zero;
            }
        }
    }
}
