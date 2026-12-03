using System;
using NUnit.Framework;
using QuestNav.QuestNav.AprilTag;

namespace QuestNav.Tests
{
    public class FrameScheduleTests
    {
        /// <summary>
        /// Feeds a camera running at <paramref name="cameraHz"/> for one simulated minute,
        /// starting at a realistic UTC exposure time, and returns the detected frames per second.
        /// </summary>
        private static double DetectedRate(
            double cameraHz,
            int targetHz,
            double jitterSeconds = 0,
            int seed = 1
        )
        {
            var schedule = new FrameSchedule { PeriodSeconds = 1.0 / targetHz };
            var random = new Random(seed);
            double start = 63_900_000_000.0;
            int frames = (int)(60 * cameraHz);
            int taken = 0;
            for (int i = 0; i < frames; i++)
            {
                double jitter = (random.NextDouble() * 2 - 1) * jitterSeconds;
                double exposure = start + i / cameraHz + jitter;
                if (!schedule.IsDue(exposure))
                    continue;
                schedule.Take(exposure);
                taken++;
            }
            return taken / 60.0;
        }

        [TestCase(60, 30, 30)]
        [TestCase(60, 15, 15)]
        [TestCase(60, 60, 60)]
        [TestCase(60, 24, 24)]
        [TestCase(30, 30, 30)]
        [TestCase(60, 120, 60)]
        public void DetectsAtTheConfiguredRate(double cameraHz, int targetHz, double expected)
        {
            Assert.AreEqual(expected, DetectedRate(cameraHz, targetHz), 0.1);
        }

        [TestCase(60, 30)]
        [TestCase(60, 60)]
        [TestCase(60, 24)]
        public void ToleratesTimestampJitter(double cameraHz, int targetHz)
        {
            Assert.AreEqual(targetHz, DetectedRate(cameraHz, targetHz, jitterSeconds: 0.002), 0.2);
        }

        [Test]
        public void FirstFrameIsAlwaysDue()
        {
            var schedule = new FrameSchedule { PeriodSeconds = 1.0 / 30 };
            Assert.IsTrue(schedule.IsDue(63_900_000_000.0));
        }

        [Test]
        public void ReanchorsAfterAStallOrAJump()
        {
            const double period = 1.0 / 30;
            var schedule = new FrameSchedule { PeriodSeconds = period };
            double t = 63_900_000_000.0;
            schedule.Take(t);
            Assert.IsFalse(schedule.IsDue(t + period / 2));

            // A stall: the next frame is late, and the one a period after it is due again
            double late = t + 1.0;
            Assert.IsTrue(schedule.IsDue(late));
            schedule.Take(late);
            Assert.IsFalse(schedule.IsDue(late + period / 2));
            Assert.IsTrue(schedule.IsDue(late + period));

            // The wall clock stepping back is not mistaken for an early frame
            double stepped = late - 5.0;
            Assert.IsTrue(schedule.IsDue(stepped));
            schedule.Take(stepped);
            Assert.IsTrue(schedule.IsDue(stepped + period));
        }

        [Test]
        public void PeriodChangesApplyAtTheNextFrame()
        {
            var schedule = new FrameSchedule { PeriodSeconds = 1.0 / 15 };
            double t = 63_900_000_000.0;
            schedule.Take(t);
            Assert.IsFalse(schedule.IsDue(t + 1.0 / 60));

            schedule.PeriodSeconds = 1.0 / 60;
            Assert.IsTrue(
                schedule.IsDue(t + 1.0 / 60),
                "a faster rate does not wait out the old period"
            );
        }

        [Test]
        public void RateChangeCountsFromALateFrame()
        {
            const double period = 1.0 / 30;
            var schedule = new FrameSchedule { PeriodSeconds = period };
            double t = 63_900_000_000.0;
            schedule.Take(t);
            // A late frame still fills the slot at t + period
            double late = t + 3.0 / 60;
            Assert.IsTrue(schedule.IsDue(late));
            schedule.Take(late);

            schedule.PeriodSeconds = 1.0 / 15;
            Assert.IsFalse(schedule.IsDue(t + 6.0 / 60), "only 50 ms after the late frame");
            Assert.IsTrue(schedule.IsDue(late + 1.0 / 15));
        }

        [Test]
        public void SameRateKeepsThePhase()
        {
            const double period = 1.0 / 30;
            var schedule = new FrameSchedule { PeriodSeconds = period };
            double t = 63_900_000_000.0;
            schedule.Take(t);
            schedule.Take(t + 3.0 / 60);

            // Config events set the period again without changing it
            schedule.PeriodSeconds = period;
            Assert.IsTrue(schedule.IsDue(t + 2 * period));
        }

        [Test]
        public void SlowerRateWaitsTheNewPeriod()
        {
            var schedule = new FrameSchedule { PeriodSeconds = 1.0 / 60 };
            double t = 63_900_000_000.0;
            schedule.Take(t);

            schedule.PeriodSeconds = 1.0 / 15;
            Assert.IsFalse(schedule.IsDue(t + 1.0 / 60));
            Assert.IsFalse(schedule.IsDue(t + 3.0 / 60));
            Assert.IsTrue(schedule.IsDue(t + 4.0 / 60));
        }
    }
}
