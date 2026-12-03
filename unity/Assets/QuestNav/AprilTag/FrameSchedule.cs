using System;

namespace QuestNav.QuestNav.AprilTag
{
    /// <summary>
    /// Chooses which camera frames to detect on from their exposure times, so the time spent
    /// detecting doesn't lower the rate as long as it fits within a period.
    /// </summary>
    /// <remarks>
    /// The camera delivers frames on a fixed grid, so 30 Hz takes every second 60 Hz frame.
    /// Slots are counted from an anchor frame in whole ticks, so a rate that doesn't divide the
    /// camera's rate, such as 24 Hz, still averages out and long runs don't drift. It re-anchors
    /// on the current frame after a stall or a timestamp jump.
    /// </remarks>
    public sealed class FrameSchedule
    {
        /// <summary>
        /// How far ahead of its slot a frame may arrive and still be taken, to absorb timestamp
        /// jitter. Well under one frame at 60 Hz.
        /// </summary>
        private static readonly long ToleranceTicks = TimeSpan.FromMilliseconds(4).Ticks;

        private int rateHz;
        private bool anchored;
        private long anchorTicks;
        private long slotsSinceAnchor;
        private long lastTakenTicks;

        /// <summary>
        /// Target detections per second. A change re-anchors the next slot one new period after
        /// the last frame taken; setting the same value keeps the phase.
        /// </summary>
        public int RateHz
        {
            get => rateHz;
            set
            {
                if (value <= 0)
                    throw new ArgumentOutOfRangeException(nameof(value), value, "Must be positive");
                if (value == rateHz)
                    return;
                rateHz = value;
                if (anchored)
                    Anchor(lastTakenTicks);
            }
        }

        private long PeriodTicks => TimeSpan.TicksPerSecond / rateHz;

        // Computed from the anchor each time, so rounding never accumulates
        private long NextTicks => anchorTicks + slotsSinceAnchor * TimeSpan.TicksPerSecond / rateHz;

        /// <summary>
        /// Whether the frame exposed at <paramref name="exposureTicks"/> should be detected.
        /// </summary>
        public bool IsDue(long exposureTicks)
        {
            if (!anchored)
                return true;
            long early = NextTicks - exposureTicks;
            // Due unless it arrived early for its slot; more than a period early means the
            // timestamps jumped back, and Take re-anchors on it
            return early <= ToleranceTicks || early > PeriodTicks;
        }

        /// <summary>Advances the schedule past a frame that <see cref="IsDue"/> accepted.</summary>
        public void Take(long exposureTicks)
        {
            if (anchored && Math.Abs(NextTicks - exposureTicks) <= PeriodTicks)
                slotsSinceAnchor++;
            else
                Anchor(exposureTicks);
            lastTakenTicks = exposureTicks;
        }

        private void Anchor(long ticks)
        {
            anchored = true;
            anchorTicks = ticks;
            slotsSinceAnchor = 1;
        }
    }
}
