using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;

namespace QuestNav.Native.AprilTag
{
    /// <summary>The University of Michigan libapriltag backend.</summary>
    public sealed class LibAprilTagDetector : ITagDetector
    {
        private AprilTagDetector detector;

        public LibAprilTagDetector()
        {
            // The detector takes ownership of the family and disposes it with itself
            var family = new Tag36h11();
            try
            {
                detector = new AprilTagDetector();
                detector.AddFamily(family);
            }
            catch
            {
                try
                {
                    detector?.Dispose();
                }
                finally
                {
                    // Idempotent, so safe if the detector already disposed it
                    family.Dispose();
                }
                throw;
            }
        }

        public string Name => "libapriltag";

        public bool Detect(
            NativeArray<Color32> colors,
            int width,
            int height,
            List<TagDetection> detections
        )
        {
            if (detector == null)
                throw new ObjectDisposedException(nameof(LibAprilTagDetector));
            detections.Clear();
            if (
                !colors.IsCreated
                || width <= 0
                || height <= 0
                || colors.Length < (long)width * height
            )
                return false;

            // Null if the native image couldn't be allocated
            var image = ImageU8.FromPassthroughCamera(colors, width, height);
            if (image == null)
                return false;

            // The native results are freed here, so copy each detection out first
            using var results = detector.Detect(image);
            foreach (var detection in results)
            {
                detections.Add(TagDetection.From(detection));
            }
            return true;
        }

        public void Dispose()
        {
            detector?.Dispose();
            detector = null;
        }
    }
}
