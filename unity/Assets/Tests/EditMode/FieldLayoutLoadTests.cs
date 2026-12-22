using System;
using System.IO;
using NUnit.Framework;
using QuestNav.Core;
using QuestNav.QuestNav.AprilTag;
using QuestNav.QuestNav.Geometry;
using QuestNav.WebServer.Server;

namespace QuestNav.Tests
{
    public class FieldLayoutLoadTests
    {
        private static readonly string[] BundledLayouts = QuestNavConstants
            .AprilTag
            .BUNDLED_FIELD_LAYOUTS;

        [TestCaseSource(nameof(BundledLayouts))]
        public void BundledLayoutLoadsWithFieldSize(string fileName)
        {
            var layout = LoadBundled(fileName);

            Assert.IsNotNull(layout.Field);
            Assert.Greater(layout.Field.Length, 15.0);
            Assert.Greater(layout.Field.Width, 7.0);
            Assert.Greater(layout.Field.Length, layout.Field.Width);
        }

        [TestCase("2026-rebuilt-welded")]
        [TestCase("2025-reefscape-welded")]
        public void CenterOriginLayoutIsTheSameFieldRotatedAboutItsCenter(string name)
        {
            var corner = LoadBundled(name + ".json");
            var center = LoadBundled(name + "-center-origin.json");

            Assert.IsFalse(corner.Field.IsCenterOrigin);
            Assert.IsTrue(center.Field.IsCenterOrigin);
            Assert.AreEqual(corner.Field.Length, center.Field.Length);
            Assert.AreEqual(corner.Field.Width, center.Field.Width);
            Assert.AreEqual(corner.Tags.Count, center.Tags.Count);

            // The center origin, seen from the blue corner: +X points back towards blue
            var origin = new Pose3d(
                corner.Field.Length / 2,
                corner.Field.Width / 2,
                0,
                new Rotation3d(0, 0, Math.PI)
            );
            foreach (var tag in corner.Tags)
            {
                var expected = tag.Pose.RelativeTo(origin);
                var actual = center.GetTagPose(tag.ID);

                Assert.IsNotNull(actual, $"tag {tag.ID}");
                Assert.Less(
                    expected.Translation.GetDistance(actual.Translation),
                    1e-6,
                    $"tag {tag.ID}"
                );
                Assert.Less(
                    expected.Rotation.Minus(actual.Rotation).Angle,
                    1e-6,
                    $"tag {tag.ID}"
                );
            }
        }

        [TestCaseSource(nameof(BundledLayouts))]
        public void UploadAcceptsBothWpilibFormats(string fileName)
        {
            string json = File.ReadAllText(BundledPath(fileName));

            Assert.IsTrue(
                ConfigServer.TryValidateFieldLayoutJson(json, out int tagCount, out string error),
                error
            );
            Assert.AreEqual(LoadBundled(fileName).Tags.Count, tagCount);
        }

        // EditMode tests run with the project folder as the working directory
        private static string BundledPath(string fileName) =>
            Path.Combine("Assets", "StreamingAssets", "apriltag", "fieldlayouts", fileName);

        private static AprilTagFieldLayout LoadBundled(string fileName)
        {
            var layout = new AprilTagFieldLayout();
            Assert.IsTrue(layout.TryLoadFrom(BundledPath(fileName)));
            return layout;
        }
    }
}
