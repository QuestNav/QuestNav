using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;

namespace QuestNav.Native.AprilTag
{
    /// <summary>
    /// A tag36h11 detector for passthrough camera frames. Each backend converts the frame into
    /// whatever image its native library reads. Instances hold native state: use one per camera
    /// stream, from one thread at a time, and dispose them.
    /// </summary>
    public interface ITagDetector : IDisposable
    {
        /// <summary>Short backend name for logs.</summary>
        string Name { get; }

        /// <summary>
        /// Detects tags in the first <paramref name="width"/> x <paramref name="height"/> pixels
        /// of a bottom-up passthrough readback and replaces the contents of
        /// <paramref name="detections"/>. The caller checks that <paramref name="colors"/> holds
        /// that many pixels. Returns false when the frame could not be converted; throws when the
        /// native detector fails.
        /// </summary>
        bool Detect(
            NativeArray<Color32> colors,
            int width,
            int height,
            List<TagDetection> detections
        );
    }
}
