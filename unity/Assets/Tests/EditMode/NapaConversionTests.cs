using NUnit.Framework;
using QuestNav.Native.AprilTag;
using QuestNav.Native.Napa;

namespace QuestNav.Tests
{
    public class NapaConversionTests
    {
        [Test]
        public unsafe void ConvertsAnUprightTagToLibAprilTagCorners()
        {
            // NAPA's corners for an upright 20 px tag in a y-down image: bottom-right,
            // bottom-left, top-left, top-right of the official artwork, pixel centers at integers
            double* napaCorners = stackalloc double[] { 110, 60, 90, 60, 90, 40, 110, 40 };

            var detection = NapaCore.ToTagDetection(7, napaCorners);

            // libapriltag starts at the artwork's bottom-left and puts pixel centers at +0.5.
            // Its corner names describe the mirrored passthrough image, not these positions
            Assert.AreEqual(7, detection.Id);
            AssertPoint(90.5, 60.5, detection.CornerBottomRight0);
            AssertPoint(110.5, 60.5, detection.CornerBottomLeft1);
            AssertPoint(110.5, 40.5, detection.CornerUpperLeft2);
            AssertPoint(90.5, 40.5, detection.CornerUpperRight3);
        }

        private static void AssertPoint(double x, double y, Point2D actual)
        {
            Assert.AreEqual(x, actual.x, 1e-9);
            Assert.AreEqual(y, actual.y, 1e-9);
        }
    }
}
