namespace QuestNav.Native.AprilTag
{
    /// <summary>
    /// Managed copy of one tag36h11 detection: what PoseLib needs, independent of the detector
    /// that produced it. Corners use libapriltag's conventions whichever backend ran: their
    /// order matches <see cref="AprilTagDetection"/> (and therefore
    /// <c>AprilTagFieldLayout.GetTagCorners</c>), and pixel (0, 0)'s center is at (0.5, 0.5)
    /// in a top-left-origin image.
    /// </summary>
    public readonly struct TagDetection
    {
        public int Id { get; }

        public Point2D CornerBottomRight0 { get; }
        public Point2D CornerBottomLeft1 { get; }
        public Point2D CornerUpperLeft2 { get; }
        public Point2D CornerUpperRight3 { get; }

        public TagDetection(
            int id,
            Point2D corner0,
            Point2D corner1,
            Point2D corner2,
            Point2D corner3
        )
        {
            Id = id;
            CornerBottomRight0 = corner0;
            CornerBottomLeft1 = corner1;
            CornerUpperLeft2 = corner2;
            CornerUpperRight3 = corner3;
        }

        /// <summary>Copies a libapriltag detection before its native result array is freed.</summary>
        public static TagDetection From(AprilTagDetection detection) =>
            new TagDetection(
                detection.Id,
                detection.CornerBottomRight0,
                detection.CornerBottomLeft1,
                detection.CornerUpperLeft2,
                detection.CornerUpperRight3
            );
    }
}
