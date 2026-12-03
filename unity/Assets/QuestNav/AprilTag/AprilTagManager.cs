using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using MathNet.Numerics.LinearAlgebra.Double;
using Meta.XR;
using QuestNav.Camera;
using QuestNav.Config;
using QuestNav.Native.AprilTag;
using QuestNav.Native.PoseLib;
using QuestNav.QuestNav.Estimation;
using QuestNav.QuestNav.Geometry;
using QuestNav.Utils;
using Unity.Collections;
using UnityEngine;

namespace QuestNav.QuestNav.AprilTag
{
    public class AprilTagManager
    {
        /// <summary>
        /// Stable identifier used by AprilTagManager with the camera arbiter.
        /// </summary>
        private const string CameraArbiterRequesterId = "AprilTagManager";

        /// <summary>
        /// Main thread synchronization context for marshalling Unity API calls.
        /// </summary>
        private readonly SynchronizationContext mainThreadContext;

        private readonly AprilTagFieldLayout aprilTagFieldLayout;
        private readonly IVioAprilTagPoseEstimator vioAprilTagPoseEstimator;
        private readonly PassthroughCameraAccess cameraAccess;
        private readonly CameraResourceManager cameraArbiter;
        private readonly IConfigManager configManager;

        // Detector and family are re-allocated on each enable. They are nullable because
        // the disable path tears them down completely. Both AprilTagDetector.Dispose and
        // Tag36h11.Dispose are idempotent guards so a second dispose is safe but wasteful.
        private AprilTagDetector aprilTagDetector;
        private AprilTagFamily aprilTagFamily;

        private readonly PoseLibSolver poseLibSolver;
        private readonly MonoBehaviour coroutineHost;
        private Coroutine captureCoroutine;
        private float frameDelaySeconds;
        private readonly FrameSchedule frameSchedule = new FrameSchedule();
        private Transform3d camToHeadset;
        private bool isLensOffsetInitialized = false;
        private int cachedWidth = 0;
        private int cachedHeight = 0;

        /// <summary>
        /// Single source of truth for the detector lifecycle. The capture coroutine checks
        /// this on every iteration; setting it to false causes the next iteration to break
        /// cleanly without touching the (about-to-be-disposed) detector or family.
        /// </summary>
        private bool detectorActive;

        /// <summary>
        /// Set of tag IDs to drop from each frame's detections (blacklist). Empty = detect every tag.
        /// Rebuilt from <c>Config.AprilTagDetectorMode.IgnoredIds</c> on every config change.
        /// </summary>
        private HashSet<int> ignoredIdSet = new HashSet<int>();
        private double maxDistance;
        private int minimumNumberOfTags;

        /// <summary>
        /// Multiplier applied to <see cref="VioAprilTagPoseEstimatorConstants.MULTI_TAG_LINEAR_STD_DEV_BASE"/>
        /// when computing the dynamic AprilTag measurement std-dev. The user controls this
        /// from the AprilTag tab "Trust" slider (0.5x = high trust, 1.0x = default, 2.0x = low trust).
        /// Updated via <see cref="OnAprilTagNoiseScaleChanged"/>.
        /// </summary>
        private double noiseScale = 1.0;

        /// <summary>
        /// Most recently requested camera resolution. Used to skip arbiter re-reservations
        /// when only the framerate changed (the camera does not need to be bounced).
        /// </summary>
        private Vector2Int currentResolution;

        public AprilTagManager(
            IConfigManager configManager,
            IVioAprilTagPoseEstimator vioAprilTagPoseEstimator,
            PassthroughCameraAccess cameraAccess,
            CameraResourceManager cameraArbiter,
            AprilTagFieldLayout aprilTagFieldLayout,
            MonoBehaviour coroutineHost
        )
        {
            // Capture main thread context for marshalling Unity API calls
            mainThreadContext = SynchronizationContext.Current;

            this.cameraAccess = cameraAccess;
            this.cameraArbiter = cameraArbiter;
            this.vioAprilTagPoseEstimator = vioAprilTagPoseEstimator;
            this.configManager = configManager;
            this.aprilTagFieldLayout = aprilTagFieldLayout;
            this.coroutineHost = coroutineHost;
            poseLibSolver = new PoseLibSolver(aprilTagFieldLayout);

            configManager.OnEnableAprilTagDetectorChanged += OnEnableAprilTagDetectorChanged;
            configManager.OnAprilTagDetectorModeChanged += OnAprilTagDetectorModeChanged;
            configManager.OnAprilTagConfidencePresetChanged += OnAprilTagConfidencePresetChanged;
            configManager.OnAprilTagNoiseScaleChanged += OnAprilTagNoiseScaleChanged;

            // The camera restarts on a resolution change, so recompute the image-space
            // intrinsics and lens offset from the new session before the next solve.
            cameraArbiter.OnResolutionChanged += OnCameraArbiterResolutionChanged;

            QueuedLogger.Log("Initialized AprilTagManager");
        }

        /// <summary>
        /// Called when the user changes the Phase-2 confidence preset from the web UI.
        /// Forwards to the estimator, which mutates its private CORRECTION_MIN_TAGS and
        /// CORRECTION_MIN_INLIER_RATIO instance fields. The next AprilTag observation
        /// uses the new thresholds.
        /// </summary>
        private void OnAprilTagConfidencePresetChanged(int presetInt)
        {
            // Convert via cast (validated 0..3 by ConfigManager). Default to Balanced
            // for any future enum addition we don't recognize.
            ConfidencePreset preset = ConfidencePreset.Balanced;
            if (Enum.IsDefined(typeof(ConfidencePreset), presetInt))
            {
                preset = (ConfidencePreset)presetInt;
            }
            vioAprilTagPoseEstimator.SetConfidencePreset(preset);
        }

        /// <summary>
        /// Called when the user changes the AprilTag Trust slider. Cached locally and
        /// applied multiplicatively to MULTI_TAG_LINEAR_STD_DEV_BASE in
        /// <see cref="AprilTagFrameCaptureCoroutine"/>; takes effect on the next
        /// observation.
        /// </summary>
        private void OnAprilTagNoiseScaleChanged(double scale)
        {
            // ConfigManager has already clamped to [0.5, 2.0]; keep the field in sync.
            noiseScale = scale;
        }

        /// <summary>
        /// Called when the camera arbiter applies a new effective resolution. Marks the cached
        /// intrinsics stale so the next capture iteration recomputes them via
        /// <see cref="UpdateCameraIntrinsics"/> before solving.
        /// </summary>
        private void OnCameraArbiterResolutionChanged(Vector2Int? newResolution)
        {
            isLensOffsetInitialized = false;
        }

        /// <summary>
        /// Converts Meta's sensor intrinsics to the pixel space of a
        /// <paramref name="targetWidth"/> x <paramref name="targetHeight"/> frame for PoseLib and
        /// caches the lens offset. Returns false if the camera has not reported intrinsics yet.
        /// </summary>
        private bool UpdateCameraIntrinsics(int targetWidth, int targetHeight)
        {
            var intrinsics = cameraAccess.Intrinsics;
            if (!poseLibSolver.SetIntrinsics(intrinsics, new Vector2Int(targetWidth, targetHeight)))
            {
                QueuedLogger.LogWarning(
                    $"Camera intrinsics not available for {targetWidth}x{targetHeight}; skipping solve"
                );
                return false;
            }
            QueuedLogger.Log(
                $"PoseLib intrinsics set for {targetWidth}x{targetHeight} "
                    + $"(sensor {intrinsics.SensorResolution.x}x{intrinsics.SensorResolution.y})"
            );

            // LensOffset is the camera pose relative to the headset in Unity axes. Convert it to
            // FRC body axes so it composes with the camera pose produced by CvToFrc.
            Pose lensOffset = intrinsics.LensOffset;
            Pose3d headsetToCam = Conversions.UnityToFrc3d(
                lensOffset.position,
                lensOffset.rotation
            );
            camToHeadset = new Transform3d(headsetToCam, Pose3d.Zero);

            cachedWidth = targetWidth;
            cachedHeight = targetHeight;
            isLensOffsetInitialized = true;
            return true;
        }

        private void OnEnableAprilTagDetectorChanged(bool enable)
        {
            if (enable)
            {
                if (detectorActive)
                {
                    QueuedLogger.LogWarning(
                        "AprilTag detector enable requested but already active; ignoring."
                    );
                    return;
                }

                // Refuse to reserve the camera at an invalid resolution. ConfigManager
                // is supposed to fire OnAprilTagDetectorModeChanged before
                // OnEnableAprilTagDetectorChanged at startup so currentResolution is
                // already valid; this guard catches the case where someone toggles
                // Enable directly via the API without a prior Mode write. A camera
                // reservation at (0, 0) puts the underlying Android camera into a bad
                // state and crashes libapriltag on the first frame.
                if (currentResolution.x <= 0 || currentResolution.y <= 0)
                {
                    QueuedLogger.LogError(
                        "AprilTag detector enable requested but no valid resolution has been "
                            + $"configured (currentResolution={currentResolution.x}x{currentResolution.y}). "
                            + "Skipping enable; set the detection resolution first."
                    );
                    return;
                }

                try
                {
                    // Allocate a fresh family each time. The detector takes ownership and
                    // disposes it as part of AprilTagDetector.Dispose(); we intentionally
                    // do NOT also call aprilTagFamily.Dispose() in the disable path to
                    // avoid double-dispose.
                    aprilTagFamily = new Tag36h11();
                    aprilTagDetector = new AprilTagDetector();
                    aprilTagDetector.AddFamily(aprilTagFamily);
                }
                catch (Exception ex)
                {
                    QueuedLogger.LogError(
                        $"Failed to allocate AprilTag detector/family: {ex.Message}"
                    );
                    aprilTagDetector?.Dispose();
                    aprilTagDetector = null;
                    aprilTagFamily = null;
                    return;
                }

                // Reserve the camera at high priority. The arbiter will downgrade the
                // passthrough stream's reservation if it conflicts. Reserve is async
                // (posts to main thread); the coroutine waits for cameraAccess.enabled
                // before calling GetColors so the early frames before the arbiter has
                // applied the reservation are skipped instead of crashing.
                cameraArbiter.Reserve(
                    CameraArbiterRequesterId,
                    currentResolution,
                    CameraRequestPriority.High
                );

                detectorActive = true;
                captureCoroutine = coroutineHost.StartCoroutine(AprilTagFrameCaptureCoroutine());
                QueuedLogger.Log("AprilTagDetector Enabled");
            }
            else
            {
                if (!detectorActive)
                {
                    QueuedLogger.LogWarning(
                        "AprilTag detector disable requested but already inactive; ignoring."
                    );
                    return;
                }

                // Flip the active flag FIRST so the coroutine breaks cleanly on its
                // next iteration without touching the detector or family.
                detectorActive = false;

                if (captureCoroutine != null)
                {
                    coroutineHost.StopCoroutine(captureCoroutine);
                    captureCoroutine = null;
                }

                try
                {
                    cameraArbiter.Release(CameraArbiterRequesterId);
                }
                catch (Exception ex)
                {
                    QueuedLogger.LogError(
                        $"AprilTag detector disable: cameraArbiter.Release failed: {ex.Message}"
                    );
                }

                try
                {
                    // AprilTagDetector.Dispose disposes its registered family for us.
                    aprilTagDetector?.Dispose();
                }
                catch (Exception ex)
                {
                    QueuedLogger.LogError(
                        $"AprilTag detector disable: detector dispose failed: {ex.Message}"
                    );
                }
                aprilTagDetector = null;
                aprilTagFamily = null;
                QueuedLogger.Log("AprilTagDetector Disabled");
            }
        }

        private void OnAprilTagDetectorModeChanged(Config.Config.AprilTagDetectorMode configuration)
        {
            // Only TRADITIONAL is implemented. Older builds could persist other modes, so
            // fall back instead of throwing out of a config event.
            if (configuration.Mode != Config.Config.AprilTagDetectorMode.DetectionMode.TRADITIONAL)
            {
                QueuedLogger.LogWarning(
                    $"AprilTag detector mode {configuration.Mode} is not implemented; using TRADITIONAL."
                );
            }

            // Cache the requested resolution so OnEnableAprilTagDetectorChanged(true)
            // can re-reserve at the right size, and so we can detect FPS-only changes
            // below to skip an unnecessary camera bounce.
            var requested = new Vector2Int(configuration.Width, configuration.Height);
            bool resolutionChanged = requested != currentResolution;
            currentResolution = requested;

            // Only ask the arbiter to re-apply when we are currently the active high-priority
            // requester AND the resolution actually changed. A pure FPS change does not need
            // to bounce the camera (the framerate is enforced by frameSchedule).
            if (resolutionChanged && detectorActive)
            {
                cameraArbiter.Reserve(
                    CameraArbiterRequesterId,
                    requested,
                    CameraRequestPriority.High
                );
            }

            frameDelaySeconds = 1.0f / configuration.Framerate;
            frameSchedule.PeriodSeconds = 1.0 / configuration.Framerate;
            // Rebuild the ignore set on each config change. The capture coroutine reads
            // ignoredIdSet on every frame; replacing the reference atomically is safe
            // because both reads and writes happen on the Unity main thread (the coroutine
            // and this event handler are both main-thread).
            ignoredIdSet =
                configuration.IgnoredIds == null
                    ? new HashSet<int>()
                    : new HashSet<int>(configuration.IgnoredIds);
            maxDistance = configuration.MaxDistance;
            // A single-tag solve is ambiguous, so it is never solved or fused
            minimumNumberOfTags = Math.Max(
                configuration.MinimumNumberOfTags,
                VioAprilTagPoseEstimatorConstants.MIN_TAGS_FOR_POSITION_UPDATE
            );

            // Forward the user's minimum-tags floor to the estimator so its Phase 1
            // alignment gate honors the same value.
            vioAprilTagPoseEstimator.SetMinimumTags(minimumNumberOfTags);
        }

        private IEnumerator AprilTagFrameCaptureCoroutine()
        {
            while (true)
            {
                // Bail out cleanly if the detector was disabled between iterations. Checked
                // BEFORE any cameraAccess / detector access so a torn-down detector cannot
                // be touched on a coroutine that is mid-iteration when disable runs.
                if (!detectorActive || aprilTagDetector == null)
                {
                    yield break;
                }

                // The camera arbiter applies cameraAccess.enabled = true on a Post()-queued
                // main-thread callback, but StartCoroutine runs the first MoveNext()
                // synchronously. If the very first iteration runs before the arbiter has
                // dispatched, the camera is still off; skip the iteration instead of feeding
                // an uninitialized GetColors() result into the native detector.
                if (!cameraAccess.enabled)
                {
                    yield return new WaitForSeconds(frameDelaySeconds);
                    continue;
                }

                // Skip iterations where the SDK has not yet delivered a new frame this
                // Unity Update. Calling GetColors() anyway would re-trigger an
                // AsyncGPUReadback against the same texture and pile work onto the
                // render thread, which causes the Meta SDK's
                // "MRUK Shared: PCA: previous command buffer is still executing"
                // warning. Detection rate is therefore implicitly capped at the
                // camera's actual delivery rate (~60 Hz on Quest 3), which is what
                // we want.
                if (!cameraAccess.IsUpdatedThisFrame)
                {
                    yield return null;
                    continue;
                }

                // Detect only on frames the schedule picks by exposure time, so the rate
                // doesn't depend on how long detection takes
                double exposureSeconds =
                    cameraAccess.Timestamp.Ticks / (double)TimeSpan.TicksPerSecond;
                if (!frameSchedule.IsDue(exposureSeconds))
                {
                    yield return null;
                    continue;
                }
                frameSchedule.Take(exposureSeconds);

                // Use hardware exposure time to build a capture timestamp in the
                // Time.timeAsDouble domain. Timestamp is UTC, so it must pair with UtcNow;
                // clamped because the wall clock can step and an out-of-range value stalls
                // the estimator's buffer.
                double timeSinceExposure = Math.Clamp(
                    (DateTime.UtcNow - cameraAccess.Timestamp).TotalSeconds,
                    0.0,
                    VioAprilTagPoseEstimatorConstants.BUFFER_DURATION_SECONDS
                );
                double captureTimestamp = Time.timeAsDouble - timeSinceExposure;

                NativeArray<Color32> colors;

                try
                {
                    colors = cameraAccess.GetColors();
                }
                catch (NullReferenceException ex)
                {
                    QueuedLogger.LogError(
                        $"Error capturing frame - verify 'Headset Cameras' app permission is enabled. {ex.Message}"
                    );
                    yield break;
                }

                // Validate that we got a frame at all.
                if (!colors.IsCreated || colors.Length == 0)
                {
                    yield return new WaitForSeconds(frameDelaySeconds);
                    continue;
                }

                // The image is CurrentResolution.x by CurrentResolution.y pixels.
                //
                // Note: colors.Length is intentionally NOT used to derive the image
                // size. The Meta SDK over-allocates the readback buffer by 4x (see
                // PassthroughCameraAccess.GetColors at SDK v6d21b459: it allocates
                // CurrentResolution.x * CurrentResolution.y * 4 Color32 elements
                // instead of CurrentResolution.x * CurrentResolution.y). Only the
                // first CurrentResolution.x * CurrentResolution.y elements contain
                // valid image data; the rest is uninitialized GPU memory. Treating
                // the whole buffer as a larger image (e.g. 2560x2560 for a 1280x1280
                // request) causes the AprilTag detector to produce false-positive
                // decodings from the garbage region, which then poison PoseLib with
                // a phantom second tag and tank the RANSAC inlier ratio.
                Vector2Int currentRes = cameraAccess.CurrentResolution;
                int actualW = currentRes.x;
                int actualH = currentRes.y;
                if (actualW <= 0 || actualH <= 0)
                {
                    yield return new WaitForSeconds(frameDelaySeconds);
                    continue;
                }
                if (colors.Length < actualW * actualH)
                {
                    QueuedLogger.LogWarning(
                        $"PassthroughCamera frame buffer too small: colors.Length={colors.Length} "
                            + $"< {actualW}x{actualH}={actualW * actualH}. Skipping frame."
                    );
                    yield return new WaitForSeconds(frameDelaySeconds);
                    continue;
                }

                var converted = ImageU8.FromPassthroughCamera(colors, actualW, actualH);

                // ImageU8 returns null when the colors NativeArray is uninitialized or
                // empty (e.g. the camera was just enabled and hasn't produced a frame yet).
                // Skip this iteration cleanly instead of throwing inside Detect.
                if (converted == null)
                {
                    yield return new WaitForSeconds(frameDelaySeconds);
                    continue;
                }

                AprilTagDetectionResults results = null;
                bool detectFailed = false;
                try
                {
                    results = aprilTagDetector.Detect(converted);
                }
                catch (Exception ex)
                {
                    QueuedLogger.LogError($"AprilTagDetector.Detect threw: {ex.Message}");
                    detectFailed = true;
                }
                if (detectFailed || results == null)
                {
                    yield return new WaitForSeconds(frameDelaySeconds);
                    continue;
                }

                // No yields inside this block: StopCoroutine (AprilTag disabled) never resumes
                // the coroutine, so the results would never be disposed
                using (results)
                {
                    // Apply two filters before counting / solving:
                    //   1) User's ignored-IDs blacklist (empty set keeps every detection).
                    //   2) Drop detections whose ID is not in the loaded field layout.
                    //      tag36h11 readily produces false positives at high resolution
                    //      (e.g. lab logs show ID 554 decoding from random texture). Such an
                    //      ID has no field corners, so PoseLib would reject the whole frame.
                    // Building the kept list in-line avoids allocating an AprilTagDetectionResults clone.
                    var kept = new List<AprilTagDetection>(results.NumberOfDetections);
                    int ignoredCount = 0;
                    int unknownIdCount = 0;
                    foreach (var detection in results)
                    {
                        if (ignoredIdSet.Contains(detection.Id))
                        {
                            ignoredCount++;
                            continue;
                        }
                        if (!aprilTagFieldLayout.ContainsId(detection.Id))
                        {
                            unknownIdCount++;
                            continue;
                        }
                        kept.Add(detection);
                    }

                    if (kept.Count >= minimumNumberOfTags)
                    {
                        QueuedLogger.Log(
                            $"{kept.Count} usable tag(s) detected "
                                + $"(ignore-set hides {ignoredCount}, "
                                + $"unknown-IDs dropped {unknownIdCount})"
                        );

                        bool intrinsicsReady =
                            (
                                isLensOffsetInitialized
                                && actualW == cachedWidth
                                && actualH == cachedHeight
                            ) || UpdateCameraIntrinsics(actualW, actualH);

                        var poseLibResult = intrinsicsReady
                            ? poseLibSolver.PoseLibSolve(kept)
                            : null;

                        if (poseLibResult != null)
                        {
                            // Convert PoseLib's field-to-camera pose into the camera's pose on the field
                            Pose3d cameraPose = Conversions.CvToFrc(poseLibResult.CameraPose);

                            // Step back from the lens to the headset center, in the camera's own frame
                            Pose3d headsetPose = cameraPose.TransformBy(camToHeadset);

                            // Only tags that fit the solve count toward the two-tag floor
                            int tagCount = poseLibResult.SupportingTags;
                            double inlierRatio =
                                (poseLibResult.TotalPoints > 0)
                                    ? poseLibResult.AcceptedPoints / poseLibResult.TotalPoints
                                    : 0.0;

                            // Mean headset-to-tag distance (not distance from the field origin)
                            double avgTagDistance = 0.0;
                            int distanceSamples = 0;
                            foreach (var det in kept)
                            {
                                var tagPose = aprilTagFieldLayout.GetTagPose(det.Id);
                                avgTagDistance += tagPose.Translation.GetDistance(
                                    headsetPose.Translation
                                );
                                distanceSamples++;
                            }
                            if (distanceSamples > 0)
                            {
                                avgTagDistance /= distanceSamples;
                            }

                            if (avgTagDistance > maxDistance)
                            {
                                QueuedLogger.Log(
                                    $"AprilTag observation rejected: avgTagDistance={avgTagDistance:F2}m "
                                        + $"> maxDistance={maxDistance:F2}m"
                                );
                            }
                            else
                            {
                                // Dynamic std devs: uncertainty scales with distance^2 and decreases with tag count.
                                // The user-tunable noiseScale multiplier (0.5x = high trust, 2.0x = low trust)
                                // applies on top of the base; smaller std-dev = the KF trusts the AprilTag
                                // measurement more relative to VIO.
                                double stdDevFactor =
                                    (avgTagDistance * avgTagDistance) / Math.Max(1, tagCount);
                                double linearStdDev =
                                    VioAprilTagPoseEstimatorConstants.MULTI_TAG_LINEAR_STD_DEV_BASE
                                    * noiseScale
                                    * stdDevFactor;
                                var dynamicStdDevs = DenseMatrix.OfArray(
                                    new[,]
                                    {
                                        { linearStdDev },
                                        { linearStdDev },
                                        { linearStdDev * 2.0 },
                                    }
                                );

                                vioAprilTagPoseEstimator.AddAprilTagObservation(
                                    headsetPose.Translation,
                                    headsetPose.Rotation,
                                    captureTimestamp,
                                    dynamicStdDevs,
                                    tagCount,
                                    inlierRatio
                                );

                                QueuedLogger.Log(
                                    $"PoseLib estimate: Pos({headsetPose.X:F3}, {headsetPose.Y:F3}, {headsetPose.Z:F3}) "
                                        + $"tags={tagCount}/{kept.Count} inliers={poseLibResult.AcceptedPoints}/{poseLibResult.TotalPoints} "
                                        + $"ratio={inlierRatio:F2} dist={avgTagDistance:F2}m stdDev={linearStdDev:F4}"
                                );
                            }
                        }
                    }
                }

                yield return null;
            }
        }

        /// <summary>
        /// Invokes an action on the main thread using the captured SynchronizationContext.
        /// Falls back to direct invocation if no context was captured.
        /// </summary>
        private void InvokeOnMainThread(Action action)
        {
            if (mainThreadContext == null)
            {
                action();
            }
            else
            {
                mainThreadContext.Post(_ => action(), null);
            }
        }
    }
}
