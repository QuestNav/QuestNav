using Newtonsoft.Json;

namespace QuestNav.QuestNav.Geometry
{
    /// <summary>
    /// Field dimensions from the "field" object ("field-dimensions" since WPILib 2027) of a
    /// WPILib AprilTag layout JSON.
    /// </summary>
    public class Field2d
    {
        /// <summary>
        /// Field length along the FRC X axis, in meters
        /// </summary>
        [JsonProperty("length")]
        public double Length { get; set; }

        /// <summary>
        /// Field width along the FRC Y axis, in meters
        /// </summary>
        [JsonProperty("width")]
        public double Width { get; set; }

        /// <summary>
        /// True when the origin is the field center with +X towards blue (WPILib 2027 layouts),
        /// false when it is the blue alliance corner with +X towards red
        /// </summary>
        [JsonIgnore]
        public bool IsCenterOrigin { get; set; }

        // Newtonsoft binds constructor parameters by name, so these must match the JSON keys
        [JsonConstructor]
        public Field2d(double length, double width)
        {
            Length = length;
            Width = width;
        }
    }
}
