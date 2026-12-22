using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Newtonsoft.Json;
using QuestNav.Core;
using QuestNav.QuestNav.Geometry;
using QuestNav.Utils;
using Wpi.Proto;

namespace QuestNav.QuestNav.AprilTag
{
    public class AprilTagFieldLayout
    {
        [JsonProperty("tags")]
        public List<AprilTagFieldEntry> Tags { get; set; }

        [JsonProperty("field")]
        public Field2d Field { get; set; }

        /// <summary>
        /// The WPILib 2027 name for <c>tags</c>. Those files put the origin at the field center.
        /// </summary>
        [JsonProperty("field-tags")]
        private List<AprilTagFieldEntry> FieldTags
        {
            set => Tags = value;
        }

        /// <summary>
        /// The WPILib 2027 name for <c>field</c>
        /// </summary>
        [JsonProperty("field-dimensions")]
        private Field2d FieldDimensions
        {
            set
            {
                Field = value;
                if (Field != null)
                    Field.IsCenterOrigin = true;
            }
        }

        /// <summary>
        /// O(1) lookup of tag IDs known to the loaded layout. Rebuilt every successful
        /// load (<see cref="TryLoadFrom"/>). The detection pipeline calls
        /// <see cref="ContainsId"/> on every detected tag to drop false-positive IDs
        /// (e.g. tag36h11 noise that decodes to ID 554 when no such tag is on the field).
        /// Such IDs have no field corners, so <c>PoseLibSolver</c> would reject the whole frame.
        /// </summary>
        private HashSet<int> knownIds = new HashSet<int>();

        /// <summary>
        /// Represents the physical size of the AprilTags on the field
        /// </summary>
        public double TagSize { get; }

        /// <summary>
        /// Creates a new AprilTagFieldLayout using the standard FRC tag size
        /// (<see cref="QuestNavConstants.AprilTag.TAG_SIZE_METERS"/>). This is the
        /// constructor Newtonsoft uses when deserializing a layout file.
        /// <see cref="LoadJsonFromFileAsync">LoadJsonFromFileAsync</see> MUST be called prior to getting data
        /// </summary>
        public AprilTagFieldLayout()
            : this(QuestNavConstants.AprilTag.TAG_SIZE_METERS) { }

        /// <summary>
        /// Creates a new AprilTagFieldLayout with a non-standard tag size, e.g. a
        /// practice field printed with tags that are not 6.5 in.
        /// <param name="tagSize">The size of the tags in meters (black part)</param>
        /// <see cref="LoadJsonFromFileAsync">LoadJsonFromFileAsync</see> MUST be called prior to getting data
        /// </summary>
        public AprilTagFieldLayout(double tagSize)
        {
            if (tagSize <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(tagSize),
                    "Tag size must be positive (meters)."
                );
            }

            TagSize = tagSize;
        }

        /// <summary>
        /// Loads a field-layout JSON file. On failure (missing file, IO error,
        /// deserialization failure, empty <c>tags</c> array), the existing
        /// <see cref="Tags"/> / <see cref="Field"/> values are left untouched.
        ///
        /// Lookup order: the user-uploaded "custom" directory
        /// (<see cref="FileManager.GetCustomFieldLayoutDir"/>) is checked first. If the
        /// file is not there, falls through to the bundled
        /// <c>StreamingAssets/apriltag/fieldlayouts/</c> directory (extracted from the
        /// APK on Android). Bundled-name shadowing is rejected at upload time, so this
        /// order does not let a custom file silently override a bundled one.
        /// </summary>
        /// <param name="fileName">The file name to load, e.g. "2026-rebuilt-welded.json".
        /// Anything other than a plain .json file name is rejected.</param>
        public async Task LoadJsonFromFileAsync(string fileName)
        {
            // A persisted name can predate request validation, so check it here too.
            if (!FileManager.TryResolveCustomFieldLayoutPath(fileName, out string customPath))
            {
                QueuedLogger.LogError(
                    $"Field layout name '{fileName}' is not a plain .json file name; not loading it."
                );
                return;
            }

            // 1) Custom-uploaded JSONs live in persistentDataPath; check there first.
            if (File.Exists(customPath))
            {
                TryLoadFrom(customPath);
                return;
            }

            // 2) Fall through to bundled. On Android this requires extracting the
            // JSON out of the APK first; on Editor / Standalone the StreamingAssets
            // path is directly readable.
            string bundledDir = FileManager.GetStaticFilesPath("apriltag/fieldlayouts");
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                await FileManager.ExtractAndroidFileAsync(
                    fileName,
                    "apriltag/fieldlayouts",
                    bundledDir
                );
            }
            catch (Exception ex)
            {
                QueuedLogger.LogError(
                    $"Failed to extract bundled field layout '{fileName}' from APK: {ex.Message}"
                );
                return;
            }
#else
            await Task.CompletedTask;
#endif
            string bundledPath = Path.Combine(bundledDir, fileName);
            TryLoadFrom(bundledPath);
        }

        /// <summary>
        /// Synchronous loader used by both the custom and bundled code paths above.
        /// Captures the parse failure modes so the caller (which is async) can return
        /// a simple bool.
        /// </summary>
        public bool TryLoadFrom(string filePath)
        {
            try
            {
                using var file = File.OpenText(filePath);
                var jsonSerializer = new JsonSerializer();
                var root = (AprilTagFieldLayout)
                    jsonSerializer.Deserialize(file, typeof(AprilTagFieldLayout));

                if (root == null || root.Tags == null || root.Tags.Count == 0)
                {
                    QueuedLogger.LogError(
                        $"Field layout file '{filePath}' deserialized to an empty / invalid layout."
                    );
                    return false;
                }

                Tags = root.Tags;
                Field = root.Field;

                var rebuilt = new HashSet<int>();
                foreach (var tag in Tags)
                {
                    rebuilt.Add(tag.ID);
                }
                knownIds = rebuilt;

                QueuedLogger.Log(
                    $"Loaded new AprilTagFieldLayout '{filePath}' with {Tags.Count} tags"
                );
                return true;
            }
            catch (Exception ex)
            {
                QueuedLogger.LogError(
                    $"Failed to load field layout '{filePath}': {ex.GetType().Name}: {ex.Message}"
                );
                return false;
            }
        }

        /// <summary>
        /// Gets the field-relative pose of a tag by ID, or null if the ID is not in the
        /// loaded layout. Used by the AprilTag detection pipeline to compute the true
        /// camera-to-tag distance for max-distance gating and dynamic std dev scaling.
        /// </summary>
        /// <param name="id">The ID of the tag's pose to get.</param>
        /// <returns>The tag's field-relative pose, or null if not found.</returns>
        public Pose3d GetTagPose(int id)
        {
            if (Tags == null)
                return null;
            foreach (var tag in Tags)
            {
                if (tag.ID == id)
                    return tag.Pose;
            }
            return null;
        }

        /// <summary>
        /// Fast O(1) check for whether an AprilTag ID is present in the loaded layout.
        /// Returns false before <see cref="LoadJsonFromFileAsync"/> succeeds. The detection
        /// pipeline uses this to drop false-positive detections (random noise patterns
        /// that decode to a valid tag36h11 codeword) before passing them to PoseLib.
        /// </summary>
        public bool ContainsId(int id)
        {
            return knownIds != null && knownIds.Contains(id);
        }

        /// <summary>
        /// Gets all four corners of the AprilTag in field relative space given the ID and loaded layout
        /// </summary>
        /// <param name="id">The ID of the tag's pose to get</param>
        /// <returns>An array containing four Translation3Ds of the corners</returns>
        public Translation3d[] GetTagCorners(int id)
        {
            foreach (var tag in Tags)
            {
                if (tag.ID != id)
                    continue;

                var tagPose = tag.Pose;
                double halfSize = TagSize / 2.0;

                // Corners ordered to match the passthrough camera's clockwise detection order.
                // The Meta Quest passthrough camera produces a mirrored image, so the
                // AprilTag detector returns corners in CW order (BR, BL, UL, UR) rather
                // than the standard CCW convention.
                var cornerTransforms = new Transform3d[]
                {
                    new Transform3d(new Translation3d(0, -halfSize, -halfSize), new Rotation3d()), // p[0]: Bottom-right
                    new Transform3d(new Translation3d(0, halfSize, -halfSize), new Rotation3d()), // p[1]: Bottom-left
                    new Transform3d(new Translation3d(0, halfSize, halfSize), new Rotation3d()), // p[2]: Upper-left
                    new Transform3d(new Translation3d(0, -halfSize, halfSize), new Rotation3d()), // p[3]: Upper-right
                };

                var fieldTransforms = new[]
                {
                    tagPose.Plus(cornerTransforms[0]).Translation,
                    tagPose.Plus(cornerTransforms[1]).Translation,
                    tagPose.Plus(cornerTransforms[2]).Translation,
                    tagPose.Plus(cornerTransforms[3]).Translation,
                };

                return fieldTransforms;
            }
            // ID does not exist in our list.
            QueuedLogger.LogWarning(
                $"Attempted to get corners of non-existent ID in the current field layout! ID: {id}"
            );
            return new Translation3d[] { };
        }
    }
}
