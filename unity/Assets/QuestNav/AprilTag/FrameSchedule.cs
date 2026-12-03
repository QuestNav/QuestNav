using System;

namespace QuestNav.QuestNav.AprilTag
{
    /// <summary>
    /// Chooses which camera frames to detect on from their exposure times, so the time spent
    /// detecting doesn't lower the rate as long as it fits within a period.
    /// </summary>
    /// <remarks>
    /// The camera delivers frames on a fixed grid, so 30 Hz takes every second 60 Hz frame.
    /// The schedule advances by whole periods, so a rate that doesn't divide the camera's rate,
    /// such as 24 Hz, still averages out. It re-anchors on the current frame after a stall or
    /// a timestamp jump.
    /// </remarks>
    public sealed class FrameSchedule
    {
        /// <summary>
        /// How far ahead of its slot a frame may arrive and still be taken, to absorb timestamp
        /// jitter. Well under one frame at 60 Hz.
        /// </summary>
        private const double ToleranceSeconds = 0.004;

        private double nextExposureSeconds = double.NegativeInfinity;
        private double lastTakenExposureSeconds = double.NegativeInfinity;
        private double periodSeconds;

        /// <summary>
        /// Target time between detected frames, in seconds. A change re-anchors the next slot
        /// one new period after the last frame taken; setting the same value keeps the phase.
        /// </summary>
        public double PeriodSeconds
        {
            get => periodSeconds;
            set
            {
                if (value == periodSeconds)
                    return;
                periodSeconds = value;
                nextExposureSeconds = lastTakenExposureSeconds + value;
            }
        }

        /// <summary>
        /// Whether the frame exposed at <paramref name="exposureSeconds"/> should be detected.
        /// </summary>
        public bool IsDue(double exposureSeconds)
        {
            double early = nextExposureSeconds - exposureSeconds;
            // Due unless it arrived early for its slot; more than a period early means the
            // timestamps jumped back, and Take re-anchors on it
            return early <= ToleranceSeconds || early > PeriodSeconds;
        }

        /// <summary>Advances the schedule past a frame that <see cref="IsDue"/> accepted.</summary>
        public void Take(double exposureSeconds)
        {
            double early = nextExposureSeconds - exposureSeconds;
            bool onSchedule = Math.Abs(early) <= PeriodSeconds;
            nextExposureSeconds =
                (onSchedule ? nextExposureSeconds : exposureSeconds) + PeriodSeconds;
            lastTakenExposureSeconds = exposureSeconds;
        }
    }
}
