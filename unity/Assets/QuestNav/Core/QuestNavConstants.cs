using QuestNav.Native.NTCore;

namespace QuestNav.Core
{
    /// <summary>
    /// Contains all constants used by the QuestNav application.
    /// These are constants meant NOT to change by the user or during runtime.
    /// </summary>
    public static class QuestNavConstants
    {
        /// <summary>
        /// Constants related to network configuration and communication.
        /// </summary>
        public static class Network
        {
            /// <summary>
            /// Default NetworkTables publisher/subscriber options
            /// </summary>
            public static PubSubOptions NtPublisherSettings = PubSubOptions.AllDefault;

            /// <summary>
            /// NetworkTables server port
            /// </summary>
            public const int NT_SERVER_PORT = 5810;

            /// <summary>
            /// Default team number when none is provided
            /// </summary>
            public const int DEFAULT_TEAM_NUMBER = 9999;

            /// <summary>
            /// Team number to be set when IP override is being used
            /// </summary>
            public const int TEAM_NUMBER_DISABLED = -1;

            /// <summary>
            /// Minimum team number allowed to be set
            /// </summary>
            public const int MIN_TEAM_NUMBER = 1;

            /// <summary>
            /// Maximum team number allowed to be set
            /// </summary>
            public const int MAX_TEAM_NUMBER = 25599;

            /// <summary>
            /// Wire-protocol version this app speaks, published on
            /// <see cref="Topics.PROTOCOL_VERSION"/>. Apps without the topic are version 1.
            /// Keep in step with QuestNav.PROTOCOL_VERSION in questnav-lib and the version
            /// history in data.proto.
            /// </summary>
            public const int PROTOCOL_VERSION = 2;

            /// <summary>
            /// How far in the future, in milliseconds, a command's timestamp may be before a
            /// warning is logged. A small negative age is NT time-sync error; a larger one means
            /// the clocks have drifted apart, so the command runs without latency compensation.
            /// </summary>
            public const long MAX_COMMAND_CLOCK_SKEW_MS = 50;

            /// <summary>
            /// Minimum NT time, in nanoseconds, between warnings about commands from the future
            /// </summary>
            public const long FUTURE_COMMAND_WARNING_INTERVAL_NS = 10_000_000_000;
        }

        /// <summary>
        /// Constants related to NetworkTables topics and paths.
        /// </summary>
        public static class Topics
        {
            /// <summary>
            /// Base path for all QuestNav topics
            /// </summary>
            public const string NT_BASE_PATH = "/QuestNav";

            /// <summary>
            /// Base path for all QuestNav topics
            /// </summary>
            public const string CAMERA_PUBLISHER = "/CameraPublisher";

            /// <summary>
            /// Command response topic (Quest to robot)
            /// </summary>
            public const string COMMAND_RESPONSE = NT_BASE_PATH + "/response";

            /// <summary>
            /// Command request topic (robot to Quest)
            /// </summary>
            public const string COMMAND_REQUEST = NT_BASE_PATH + "/request";

            /// <summary>
            /// Frame data topic
            /// </summary>
            public const string FRAME_DATA = NT_BASE_PATH + "/frameData";

            /// <summary>
            /// Device data topic
            /// </summary>
            public const string DEVICE_DATA = NT_BASE_PATH + "/deviceData";

            /// <summary>
            /// Video streams topic
            /// </summary>
            public const string VIDEO_STREAMS = NT_BASE_PATH + "/streams";

            /// <summary>
            /// QuestNav version topic
            /// </summary>
            public const string VERSION = NT_BASE_PATH + "/version";

            /// <summary>
            /// Wire-protocol version topic, an integer
            /// </summary>
            public const string PROTOCOL_VERSION = NT_BASE_PATH + "/protocolVersion";
        }

        /// <summary>
        /// Constants related to the display and update frequency.
        /// </summary>
        public static class Display
        {
            /// <summary>
            /// Quest display frequency (in Hz)
            /// </summary>
            public const float DISPLAY_FREQUENCY = 120.0f;
        }

        /// <summary>
        /// Constants related to FRC field dimensions and pose resets.
        /// </summary>
        public static class Field
        {
            /// <summary>
            /// How far outside the loaded layout's field a pose reset can be, in meters, before
            /// it is logged as out of bounds. The field size comes from the layout JSON.
            /// </summary>
            public const double BOUNDS_MARGIN_METERS = 0.25;
        }

        /// <summary>
        /// Constants related to logging
        /// </summary>
        public static class Logging
        {
            /// <summary>
            /// NetworkTables logging levels constants
            /// </summary>
            public static class NtLogLevel
            {
                /// <summary>Critical level logging</summary>
                internal const int CRITICAL = 50;

                /// <summary>Error level logging</summary>
                internal const int ERROR = 40;

                /// <summary>Warning level logging</summary>
                internal const int WARNING = 30;

                /// <summary>Info level logging</summary>
                internal const int INFO = 20;

                /// <summary>Debug level logging</summary>
                internal const int DEBUG = 10;

                /// <summary>Debug1 level logging</summary>
                internal const int DEBUG1 = 9;

                /// <summary>Debug2 level logging</summary>
                internal const int DEBUG2 = 8;

                /// <summary>Debug3 level logging</summary>
                internal const int DEBUG3 = 7;

                /// <summary>Debug4 level logging</summary>
                internal const int DEBUG4 = 6;
            }

            /// <summary>
            /// The lowest level to log when using DEBUG logging. Usually this is INFO, or DEBUG1
            /// </summary>
            public const int NT_LOG_LEVEL_MIN_DEBUG = NtLogLevel.DEBUG1;

            /// <summary>
            /// The lowest level to log when using STANDARD logging. Usually this is WARNING
            /// </summary>
            public const int NT_LOG_LEVEL_MIN_STANDARD = NtLogLevel.WARNING;

            /// <summary>
            /// The highest level to log. Almost ALWAYS this is CRITICAL.
            /// </summary>
            public const int NT_LOG_LEVEL_MAX = NtLogLevel.CRITICAL;

            /// <summary>
            /// Maximum number of logs to keep in memory
            /// </summary>
            public const int MAX_LOGS = 500;
        }

        /// <summary>
        /// Constants related to non-main loop timing
        /// </summary>
        public static class Timing
        {
            /// <summary>
            /// The rate to run the "SlowUpdate" loop at
            /// </summary>
            public const int SLOW_UPDATE_HZ = 3;

            /// <summary>
            /// The rate to run the "MainUpdate" loop at
            /// </summary>
            public const int MAIN_UPDATE_HZ = 120;
        }

        /// <summary>
        /// Constants for the web server configuration
        /// </summary>
        public static class WebServer
        {
            /// <summary>
            /// The port the web server listens on
            /// </summary>
            public const int SERVER_PORT = 5801;

            /// <summary>
            /// Largest JSON request body the API reads, in bytes
            /// </summary>
            public const int MAX_JSON_BODY_BYTES = 64 * 1024;

            /// <summary>
            /// Largest field-layout upload body, in bytes. Real layouts are tens of KB.
            /// </summary>
            public const int MAX_FIELD_LAYOUT_BODY_BYTES = 1024 * 1024;

            /// <summary>
            /// Largest config database upload, in bytes. Real databases are tens of KB.
            /// </summary>
            public const int MAX_DATABASE_BYTES = 4 * 1024 * 1024;

            /// <summary>
            /// How long startup waits for the web server to start listening
            /// </summary>
            public const int START_TIMEOUT_SECONDS = 10;
        }

        /// <summary>
        /// Constants for the Tagalong UI behavior
        /// </summary>
        public static class TagalongUI
        {
            /// <summary>
            /// The distance the UI should follow the user at (in meters).
            /// </summary>
            public const float FOLLOW_DISTANCE = 2.0f;

            /// <summary>
            /// How quickly the UI moves towards the target position.
            /// </summary>
            public const float POSITION_SPEED = 4.0f;

            /// <summary>
            /// How quickly the UI rotates to match the user's rotation.
            /// </summary>
            public const float ROTATION_SPEED = 4.0f;

            /// <summary>
            /// Distance threshold for UI movement along the World X-axis (sideways).
            /// </summary>
            public const float POSITION_THRESHOLD_X = 0.5f;

            /// <summary>
            /// Distance threshold for UI movement along the World Y-axis (up/down).
            /// </summary>
            public const float POSITION_THRESHOLD_Y = 0.3f;

            /// <summary>
            /// The difference in angle at which the UI starts rotating.
            /// </summary>
            public const float ANGLE_THRESHOLD = 0.1f;
        }

        /// <summary>
        /// Constants for the AprilTag detector / field layout discovery.
        /// </summary>
        public static class AprilTag
        {
            /// <summary>
            /// Bundled field-layout JSON files that ship inside the APK under
            /// <c>StreamingAssets/apriltag/fieldlayouts/</c>. Hardcoded here because
            /// Android's <c>UnityWebRequest</c> path to streaming assets does not allow
            /// directory enumeration; this list is the authoritative source for the
            /// <c>/api/apriltag-field-layouts</c> endpoint.
            ///
            /// Add a new entry here whenever a new field layout JSON is added to the
            /// StreamingAssets directory.
            ///
            /// The "center-origin" files are WPILib 2027's versions of the same fields, for
            /// robot code that uses its field coordinates (origin at the field center).
            /// </summary>
            public static readonly string[] BUNDLED_FIELD_LAYOUTS =
            {
                "2026-rebuilt-welded.json",
                "2026-rebuilt-welded-center-origin.json",
                "2025-reefscape-welded.json",
                "2025-reefscape-welded-center-origin.json",
            };

            /// <summary>
            /// Default field layout used when the user has not chosen one and on hard
            /// recovery from a missing custom file. Must appear in
            /// <see cref="BUNDLED_FIELD_LAYOUTS"/>.
            /// </summary>
            public const string DEFAULT_FIELD_LAYOUT_FILE = "2026-rebuilt-welded.json";

            /// <summary>
            /// Physical edge length of the black square of a tag36h11 tag, in meters
            /// (6.5 in). FRC has used this size since 2023, and every layout in
            /// <see cref="BUNDLED_FIELD_LAYOUTS"/> assumes it.
            ///
            /// This cannot be read from the layout file: the WPILib field-layout JSON
            /// schema carries only the tags and the field size, no tag size. A practice
            /// field printed with different-sized tags requires constructing
            /// <c>AprilTagFieldLayout</c> with an explicit size instead - the value feeds
            /// <c>GetTagCorners</c> and therefore the PnP solve, so a wrong size scales
            /// every solved distance proportionally.
            /// </summary>
            public const double TAG_SIZE_METERS = 0.1651;

            /// <summary>
            /// Highest tag ID in the tag36h11 family (587 codes, IDs 0-586).
            /// </summary>
            public const int MAX_TAG36H11_ID = 586;

            /// <summary>
            /// Most entries accepted in the ignored-ID list. FRC fields use fewer than 40 tags.
            /// </summary>
            public const int MAX_IGNORED_IDS = 64;

            /// <summary>
            /// Allowed values for the "Minimum Tags Required" dropdown. The estimator
            /// already rejects pose updates with fewer than this many kept tags. The list
            /// starts at two because a single-tag solve never moves the pose, and stops at
            /// four because the camera FOV makes 5+ tags in one frame vanishingly rare.
            /// </summary>
            public static readonly int[] MINIMUM_TAGS_OPTIONS = { 2, 3, 4 };
        }

        /// <summary>
        /// Constants for video streaming
        /// </summary>
        public static class VideoStream
        {
            /// <summary>
            /// Default max stream width when high-quality streams are disabled
            /// </summary>
            public const int DEFAULT_LOW_QUAL_STREAM_WIDTH = 640;

            /// <summary>
            /// Default max stream height when high-quality streams are disabled
            /// </summary>
            public const int DEFAULT_LOW_QUAL_STREAM_HEIGHT = 480;

            /// <summary>
            /// The maximum stream pixelcount (width * height) allowed when high-quality streams are disabled
            /// </summary>
            public const int MAX_LOW_QUAL_STREAM_PIXEL_COUNT =
                DEFAULT_LOW_QUAL_STREAM_HEIGHT * DEFAULT_LOW_QUAL_STREAM_WIDTH;

            /// <summary>
            /// The maximum framerate allowed when high-quality streams are disabled
            /// </summary>
            public const int MAX_LOW_QUAL_FRAMERATE = 30;

            /// <summary>
            /// Framerate options exposed to the UI dropdown. Used by both
            /// <c>PassthroughFrameSource</c> and the AprilTag detector since they share the
            /// same Meta SDK camera; FPS is enforced via coroutine timing, not at the SDK
            /// level, so any value is technically callable but these are the values we
            /// actively support.
            /// </summary>
            public static readonly int[] SUPPORTED_FPS = { 1, 5, 15, 24, 30, 48, 60 };
        }
    }
}
