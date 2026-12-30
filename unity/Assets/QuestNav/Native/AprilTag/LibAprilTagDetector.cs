using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;

namespace QuestNav.Native.AprilTag
{
    /// <summary>The University of Michigan libapriltag backend.</summary>
    public sealed class LibAprilTagDetector : ITagDetector
    {
        private readonly AprilTagDetector detector;

        public LibAprilTagDetector()
        {
            detector = new AprilTagDetector();
            try
            {
                // The detector disposes the family with itself
                detector.AddFamily(new Tag36h11());
            }
            catch
            {
                detector.Dispose();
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
            detections.Clear();

            // Null if the native image couldn't be allocated
            var image = ImageU8.FromPassthroughCamera(colors, width, height);
            if (image == null)
                return false;

            // The native results are freed here, so copy each detection out first
            using var results = detector.Detect(image);
            foreach (var detection in results)
            {
                detections.Add(
                    new TagDetection(
                        detection.Id,
                        detection.CornerBottomRight0,
                        detection.CornerBottomLeft1,
                        detection.CornerUpperLeft2,
                        detection.CornerUpperRight3
                    )
                );
            }
            return true;
        }

        public void Dispose() => detector.Dispose();
    }
}
