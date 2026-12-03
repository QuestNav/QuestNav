using System;
using System.Collections.Generic;
using QuestNav.Camera;
using QuestNav.Native.AprilTag;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using UnityEngine;

namespace QuestNav.Native.Napa
{
    /// <summary>
    /// NAPA backend for the passthrough camera. Converts the bottom-up readback to a
    /// top-left-origin grayscale image with the same flip and weights as libapriltag's
    /// <see cref="ImageU8"/>, then runs <see cref="NapaCore"/> on it.
    /// </summary>
    public sealed unsafe class NapaTagDetector : ITagDetector
    {
        private NapaCore core;
        private NativeArray<byte> gray;

        public NapaTagDetector()
        {
            core = new NapaCore();
        }

        public string Name => "NAPA";

        public bool Detect(
            NativeArray<Color32> colors,
            int width,
            int height,
            List<TagDetection> detections
        )
        {
            if (core == null)
                throw new ObjectDisposedException(nameof(NapaTagDetector));
            detections.Clear();
            if (
                !colors.IsCreated
                || width <= 0
                || height <= 0
                || colors.Length < (long)width * height
            )
                return false;

            int pixels = width * height;

            if (!gray.IsCreated || gray.Length != pixels)
            {
                if (gray.IsCreated)
                    gray.Dispose();
                gray = new NativeArray<byte>(
                    pixels,
                    Allocator.Persistent,
                    NativeArrayOptions.UninitializedMemory
                );
            }

            new GrayscaleConversionJob
            {
                Source = colors.Reinterpret<byte>(4),
                Destination = gray,
                Width = width,
                Height = height,
                Stride = width,
                FlipVertically = true,
            }
                .Schedule(height, 32)
                .Complete();

            core.Detect(
                (byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(gray),
                width,
                height,
                width,
                detections
            );
            return true;
        }

        public void Dispose()
        {
            core?.Dispose();
            core = null;
            if (gray.IsCreated)
                gray.Dispose();
        }
    }
}
