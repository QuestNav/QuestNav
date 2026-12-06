using System;
using NUnit.Framework;
using QuestNav.QuestNav.AprilTag;

namespace QuestNav.Tests
{
    public class FrameScheduleTests
    {
        private const long Second = TimeSpan.TicksPerSecond;

        /// <summary>A realistic UTC exposure time, in ticks since year 1.</summary>
        private const long Start = 63_900_000_000 * Second;

        private static long Ticks(double seconds) => (long)Math.Round(seconds * Second);

        /// <summary>
        /// Feeds a camera running at <paramref name="cameraHz"/> for <paramref name="seconds"/>,
        /// starting at a realistic UTC exposure time, and returns how many frames were detected.
        /// </summary>
        private static int DetectedFrames(
            double cameraHz,
            int targetHz,
            double seconds,
            double jitterSeconds = 0
        )
        {
            var schedule = new FrameSchedule { RateHz = targetHz };
            var random = new Random(1);
            int frames = (int)(seconds * cameraHz);
            int taken = 0;
            for (int i = 0; i < frames; i++)
            {
                double jitter = (random.NextDouble() * 2 - 1) * jitterSeconds;
                long exposure = Start + Ticks(i / cameraHz + jitter);
                if (!schedule.IsDue(exposure))
                    continue;
                schedule.Take(exposure);
                taken++;
            }
            return taken;
        }

        [TestCase(60, 30, 30)]
        [TestCase(60, 15, 15)]
        [TestCase(60, 60, 60)]
        [TestCase(60, 24, 24)]
        [TestCase(30, 30, 30)]
        [TestCase(60, 120, 60)]
        public void DetectsAtTheConfiguredRate(double cameraHz, int targetHz, int expected)
        {
            Assert.AreEqual(60 * expected, DetectedFrames(cameraHz, targetHz, 60));
        }

        [TestCase(60, 30)]
        [TestCase(60, 60)]
        [TestCase(60, 24)]
        public void ToleratesTimestampJitter(double cameraHz, int targetHz)
        {
            Assert.AreEqual(
                60 * targetHz,
                DetectedFrames(cameraHz, targetHz, 60, jitterSeconds: 0.002)
            );
        }

        [TestCase(60, 30)]
        [TestCase(60, 24)]
        public void DoesNotDriftOverAnHour(double cameraHz, int targetHz)
        {
            Assert.AreEqual(3600 * targetHz, DetectedFrames(cameraHz, targetHz, 3600));
        }

        [Test]
        public void FirstFrameIsAlwaysDue()
        {
            var schedule = new FrameSchedule { RateHz = 30 };
            Assert.IsTrue(schedule.IsDue(Start));
        }

        [Test]
        public void ReanchorsAfterAStallOrAJump()
        {
            const long period = Second / 30;
            var schedule = new FrameSchedule { RateHz = 30 };
            long t = Start;
            schedule.Take(t);
            Assert.IsFalse(schedule.IsDue(t + period / 2));

            // A stall: the next frame is late, and the one a period after it is due again
            long late = t + Second;
            Assert.IsTrue(schedule.IsDue(late));
            schedule.Take(late);
            Assert.IsFalse(schedule.IsDue(late + period / 2));
            Assert.IsTrue(schedule.IsDue(late + period));

            // The wall clock stepping back is not mistaken for an early frame
            long stepped = late - 5 * Second;
            Assert.IsTrue(schedule.IsDue(stepped));
            schedule.Take(stepped);
            Assert.IsTrue(schedule.IsDue(stepped + period));
        }

        [Test]
        public void FasterRateAppliesAtTheNextFrame()
        {
            var schedule = new FrameSchedule { RateHz = 15 };
            long t = Start;
            schedule.Take(t);
            Assert.IsFalse(schedule.IsDue(t + Second / 60));

            schedule.RateHz = 60;
            Assert.IsTrue(
                schedule.IsDue(t + Second / 60),
                "a faster rate does not wait out the old period"
            );
        }

        [Test]
        public void RateChangeCountsFromALateFrame()
        {
            var schedule = new FrameSchedule { RateHz = 30 };
            long t = Start;
            schedule.Take(t);
            // A late frame still fills the slot at t + period
            long late = t + 3 * Second / 60;
            Assert.IsTrue(schedule.IsDue(late));
            schedule.Take(late);

            schedule.RateHz = 15;
            Assert.IsFalse(schedule.IsDue(t + 6 * Second / 60), "only 50 ms after the late frame");
            Assert.IsTrue(schedule.IsDue(late + Second / 15));
        }

        [Test]
        public void RepeatedTimestampIsNotTakenAgain()
        {
            var schedule = new FrameSchedule { RateHz = 30 };
            long t = Start;
            for (int slot = 0; slot < 3; slot++)
            {
                Assert.IsTrue(schedule.IsDue(t + slot * Second / 30));
                schedule.Take(t + slot * Second / 30);
            }
            // The slots are a tick over a period apart here, after rounding
            Assert.IsFalse(schedule.IsDue(t + 2 * Second / 30));
        }

        [Test]
        public void SameRateKeepsThePhase()
        {
            const long period = Second / 30;
            var schedule = new FrameSchedule { RateHz = 30 };
            long t = Start;
            schedule.Take(t);
            schedule.Take(t + 3 * Second / 60);

            // Config events set the period again without changing it
            schedule.RateHz = 30;
            Assert.IsTrue(schedule.IsDue(t + 2 * period));
        }

        [Test]
        public void SlowerRateWaitsTheNewPeriod()
        {
            var schedule = new FrameSchedule { RateHz = 60 };
            long t = Start;
            schedule.Take(t);

            schedule.RateHz = 15;
            Assert.IsFalse(schedule.IsDue(t + Second / 60));
            Assert.IsFalse(schedule.IsDue(t + 3 * Second / 60));
            Assert.IsTrue(schedule.IsDue(t + 4 * Second / 60));
        }
    }
}
