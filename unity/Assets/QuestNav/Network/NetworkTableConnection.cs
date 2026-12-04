using System;
using System.Net;
using System.Net.Sockets;
using QuestNav.Config;
using QuestNav.Core;
using QuestNav.Native.NTCore;
using QuestNav.Protos.Generated;
using QuestNav.QuestNav.Geometry;
using QuestNav.Utils;
using UnityEngine;

namespace QuestNav.Network
{
    /// <summary>
    /// Interface for NetworkTables connection management.
    /// </summary>
    public interface INetworkTableConnection
    {
        /// <summary>
        /// Fired when connection is established.
        /// </summary>
        public event Action OnConnect;

        /// <summary>
        /// Fired when connection is lost.
        /// </summary>
        public event Action OnDisconnect;

        /// <summary>
        /// Fired when the local IP address changes.
        /// </summary>
        public event Action<string> OnIpAddressChanged;

        /// <summary>
        /// Gets whether the connection is currently established.
        /// </summary>
        bool IsConnected { get; }

        /// <summary>
        /// Gets whether the connection is ready to connect.
        /// </summary>
        /// <returns>true when either an IP or team number has been set</returns>
        bool IsReadyToConnect { get; }

        /// <summary>
        /// Gets the IP address of the NT server this client is connected to, or an empty string
        /// while disconnected. With a team number ntcore tries several addresses, so this is the
        /// only reliable record of which one it reached.
        /// </summary>
        string RobotIpAddress { get; }

        /// <summary>
        /// Gets the current NT time
        /// </summary>
        long NtNow { get; }

        /// <summary>
        /// Gets the time offset between server time and local time. Add it to
        /// <see cref="NtNow"/> to get the equivalent server time. The offset is only valid
        /// once connected and time-synchronized with the server.
        /// </summary>
        /// <param name="offsetNs">Time offset in nanoseconds; only meaningful when this returns true</param>
        /// <returns>True if the offset is valid</returns>
        bool TryGetServerTimeOffset(out long offsetNs);

        /// <summary>
        /// The headset's local IPv4 address, or <see cref="LocalAddressMonitor.NoAddress"/>
        /// ("127.0.0.1") when none is known. Looked up off the main thread and updated in Periodic.
        /// </summary>
        string IpAddress { get; }

        /// <summary>
        /// Publishes frame data to NetworkTables.
        /// </summary>
        /// <param name="frameCount">Current frame index</param>
        /// <param name="timeStamp">Current timestamp</param>
        /// <param name="serverTimestamp">Current NT server time in nanoseconds, or 0 if unknown</param>
        /// <param name="pose">Current field-relative position of the Quest headset</param>
        /// <param name="isTracking">Is the headset is currently tracking its position</param>
        /// <param name="alignmentState">What the pose is referenced to</param>
        /// <param name="resetEpoch">Counter that changes whenever the pose is re-placed</param>
        void PublishFrameData(
            int frameCount,
            double timeStamp,
            long serverTimestamp,
            Pose3d pose,
            bool isTracking,
            AlignmentState alignmentState,
            uint resetEpoch
        );

        /// <summary>
        /// Publishes device data to NetworkTables.
        /// </summary>
        /// <param name="trackingLostCounter">Number of tracking lost events this session</param>
        /// <param name="batteryPercent">Current battery percentage</param>
        void PublishDeviceData(int trackingLostCounter, int batteryPercent);

        /// <summary>
        /// Returns a camera source with the given sub-topic
        /// </summary>
        /// <param name="name">The name of the camera source</param>
        /// <returns>An ICameraSource for the given topic or null</returns>
        INtCameraSource CreateCameraSource(string name);

        /// <summary>
        /// Gets all command requests from the robot since the last read, or an empty array if none available
        /// </summary>
        /// <returns>All command requests since the last read</returns>
        TimestampedValue<ProtobufQuestNavCommand>[] GetCommandRequests();

        /// <summary>
        /// Sends a command processing success response back to the robot
        /// </summary>
        /// <param name="commandId">command_id</param>
        void SendCommandSuccessResponse(uint commandId);

        /// <summary>
        /// Sends a command processing error response back to the robot
        /// </summary>
        /// <param name="commandId">command_id</param>
        /// <param name="errorMessage">error message</param>
        void SendCommandErrorResponse(uint commandId, string errorMessage);

        /// <summary>
        /// Performs periodic updates including connection polling and logging.
        /// </summary>
        void Periodic();

        /// <summary>
        /// Populates subscribed events with initial values
        /// </summary>
        void Initialize();
    }

    /// <summary>
    /// Manages NetworkTables connections for communication with an FRC robot.
    /// </summary>
    public class NetworkTableConnection : INetworkTableConnection
    {
        #region Fields
        /// <summary>
        /// ConfigManager for reading team number and IP override
        /// </summary>
        private readonly IConfigManager configManager;

        /// <summary>
        /// NetworkTables connection for FRC data communication
        /// </summary>
        private readonly NtInstance ntInstance;

        /// <summary>
        /// Logger for NetworkTables internal messages
        /// </summary>
        private PolledLogger ntInstanceLogger;

        /// <summary>
        /// Publisher for frame data (position/rotation updates)
        /// </summary>
        private readonly ProtobufPublisher<ProtobufQuestNavFrameData> frameDataPublisher;

        /// <summary>
        /// Publisher for device data (tracking status, battery, etc.)
        /// </summary>
        private readonly ProtobufPublisher<ProtobufQuestNavDeviceData> deviceDataPublisher;

        /// <summary>
        /// Publisher for command responses (Quest to robot)
        /// </summary>
        private readonly ProtobufPublisher<ProtobufQuestNavCommandResponse> commandResponsePublisher;

        /// <summary>
        /// Subscriber for command requests (robot to Quest)
        /// </summary>
        private readonly ProtobufSubscriber<ProtobufQuestNavCommand> commandRequestSubscriber;

        /// <summary>
        /// Publisher for video streams
        /// </summary>
        private StringArrayPublisher streamsPublisher;

        /// <summary>
        /// Flag indicating if a team number has been set
        /// </summary>
        private bool teamNumberSet = false;

        /// <summary>
        /// Flag indicating if an IP address has been set
        /// </summary>
        private bool ipAddressSet = false;

        /// <summary>
        /// Tracks previous connection state for change detection
        /// </summary>
        private bool wasConnected;

        /// <summary>
        /// Set when reading the NT4 connection threw, so it isn't retried on every poll
        /// </summary>
        private bool connectionLookupFailed;

        /// <summary>
        /// Tracks the headset's local address without blocking the main thread
        /// </summary>
        private readonly LocalAddressMonitor localAddress = new LocalAddressMonitor();
        #endregion

        /// <summary>
        /// Initializes a new NetworkTables connection with publishers and subscribers for QuestNav communication.
        ///
        /// QUESTNAV COMMUNICATION TOPICS:
        /// Publishers (Quest → Robot):
        /// - /QuestNav/frameData: High-frequency pose updates (100Hz)
        /// - /QuestNav/deviceData: Device status updates (3Hz)
        /// - /QuestNav/response: Command execution results
        /// - /QuestNav/version, /QuestNav/protocolVersion: App release and wire-protocol version
        ///
        /// Subscribers (Robot → Quest):
        /// - /QuestNav/request: Commands from robot (pose resets, etc.)
        ///
        /// PROTOBUF SERIALIZATION:
        /// Uses Protocol Buffers for efficient, versioned message serialization.
        /// This provides type safety, backward compatibility, and compact encoding.
        /// </summary>
        public NetworkTableConnection(IConfigManager configManager)
        {
            this.configManager = configManager;

            QueuedLogger.Log($"ntcore {NtCoreNatives.ALLWPILIB_TAG} (timestamps in ns)");

            // Create NetworkTables instance with QuestNav namespace
            // This isolates QuestNav topics from other NetworkTables data
            ntInstance = new NtInstance(QuestNavConstants.Topics.NT_BASE_PATH);

            /*
             * PUBLISHER SETUP - Quest sends data TO robot
             * Each publisher is configured with:
             * - Topic name: Hierarchical path for organization
             * - Protobuf schema: Ensures type safety and versioning
             * - Publisher options: Reliability, frequency, etc.
             */

            // High-frequency pose data (120Hz) - robot needs this for real-time tracking
            frameDataPublisher = ntInstance.GetProtobufPublisher<ProtobufQuestNavFrameData>(
                QuestNavConstants.Topics.FRAME_DATA,
                ProtobufQuestNavFrameData.Descriptor,
                QuestNavConstants.Network.NtPublisherSettings
            );

            // Low-frequency device status (3Hz) - robot uses this for diagnostics
            deviceDataPublisher = ntInstance.GetProtobufPublisher<ProtobufQuestNavDeviceData>(
                QuestNavConstants.Topics.DEVICE_DATA,
                ProtobufQuestNavDeviceData.Descriptor,
                QuestNavConstants.Network.NtPublisherSettings
            );

            // Command responses - Quest confirms command execution to robot
            commandResponsePublisher =
                ntInstance.GetProtobufPublisher<ProtobufQuestNavCommandResponse>(
                    QuestNavConstants.Topics.COMMAND_RESPONSE,
                    ProtobufQuestNavCommandResponse.Descriptor,
                    QuestNavConstants.Network.NtPublisherSettings
                );

            // Video streams - dashboards use this to expose video streams
            streamsPublisher = ntInstance.GetStringArrayPublisher(
                QuestNavConstants.Topics.VIDEO_STREAMS,
                QuestNavConstants.Network.NtPublisherSettings
            );

            // Publish the QuestNav application version
            ntInstance
                .GetStringEntry(
                    QuestNavConstants.Topics.VERSION,
                    new PubSubOptions { Periodic = 0.01 }
                )
                .Set(Application.version);

            // Integer, so robot code can check compatibility even if it can't decode the protos
            ntInstance
                .GetIntegerPublisher(
                    QuestNavConstants.Topics.PROTOCOL_VERSION,
                    new PubSubOptions { Periodic = 0.01 }
                )
                .Set(QuestNavConstants.Network.PROTOCOL_VERSION);

            /*
             * SUBSCRIBER SETUP - Quest receives data FROM robot
             * Robot can send commands like pose resets, calibration requests, etc.
             */
            commandRequestSubscriber = ntInstance.GetProtobufSubscriber<ProtobufQuestNavCommand>(
                QuestNavConstants.Topics.COMMAND_REQUEST,
                "questnav.protos.commands.ProtobufQuestNavCommand",
                new PubSubOptions
                {
                    SendAll = true,
                    KeepDuplicates = true,
                    Periodic = 0.005,
                    PollStorage = 20,
                }
            );

            // Attach local methods to config event methods
            configManager.OnTeamNumberChanged += OnTeamNumberChanged;
            configManager.OnDebugIpOverrideChanged += OnDebugIpOverrideChanged;
            configManager.OnEnableDebugLoggingChanged += OnEnableDebugLoggingChanged;
            localAddress.Changed += OnLocalAddressChanged;
        }

        #region Properties

        /// <inheritdoc />
        public string IpAddress => localAddress.Address ?? LocalAddressMonitor.NoAddress;

        /// <summary>
        /// Gets whether the connection is currently established.
        /// </summary>
        public bool IsConnected => ntInstance.IsConnected();

        /// <summary>
        /// Gets whether the connection is currently established.
        /// </summary>
        public bool IsReadyToConnect => teamNumberSet || ipAddressSet;

        /// <inheritdoc />
        public string RobotIpAddress { get; private set; } = "";

        /// <summary>
        /// Gets the current NT time
        /// </summary>
        public long NtNow => ntInstance.Now();

        /// <inheritdoc />
        public bool TryGetServerTimeOffset(out long offsetNs) =>
            ntInstance.TryGetServerTimeOffset(out offsetNs);
        #endregion

        #region Event Publishers
        /// <summary>
        /// Fired when connection is established.
        /// </summary>
        public event Action OnConnect;

        /// <summary>
        /// Fired when connection is lost.
        /// </summary>
        public event Action OnDisconnect;

        /// <summary>
        /// Fired when the local IP address changes.
        /// </summary>
        public event Action<string> OnIpAddressChanged;
        #endregion

        #region Event Subscribers
        /// <summary>
        /// Changes to team number resolution mode and triggers an asynchronous connection reset
        /// </summary>
        /// <param name="teamNumber">The team number to resolve</param>
        private void OnTeamNumberChanged(int teamNumber)
        {
            // Skip if -1 (indicates debug IP override in use)
            if (teamNumber.Equals(-1))
                return;

            // Standard mode: Use team number to resolve robot address
            QueuedLogger.Log($"Setting Team number to {teamNumber}");
            ntInstance.SetTeamNumber(
                teamNumber.ToString(),
                QuestNavConstants.Network.NT_SERVER_PORT
            );
            teamNumberSet = true;
            ipAddressSet = false;
            localAddress.RobotAddress = LocalAddressMonitor.RobotAddressForTeam(teamNumber);
        }

        /// <summary>
        /// Changes to direct IP override mode for debugging.
        /// </summary>
        /// <param name="ipOverride">The IP address to connect to directly</param>
        private void OnDebugIpOverrideChanged(string ipOverride)
        {
            // Skip if empty (indicates team number being used)
            if (string.IsNullOrEmpty(ipOverride))
                return;

            // Debug mode: Use direct IP address (bypasses team number resolution)
            QueuedLogger.LogWarning(
                $"[DEBUG MODE] Using IP Override: {ipOverride} - This should only be used for debugging!"
            );
            ntInstance.SetAddresses(
                new (string addr, int port)[]
                {
                    (ipOverride, QuestNavConstants.Network.NT_SERVER_PORT),
                }
            );
            ipAddressSet = true;
            teamNumberSet = false;
            // A host name override leaves the default route to pick the address
            localAddress.RobotAddress =
                IPAddress.TryParse(ipOverride, out var robot)
                && robot.AddressFamily == AddressFamily.InterNetwork
                    ? robot
                    : null;
        }

        /// <summary>
        /// Updates the internal logger's verbosity level.
        /// </summary>
        /// <param name="enableDebugLogging">Whether to enable debug-level logging</param>
        private void OnEnableDebugLoggingChanged(bool enableDebugLogging)
        {
            ntInstanceLogger = ntInstance.CreateLogger(
                enableDebugLogging
                    ? QuestNavConstants.Logging.NT_LOG_LEVEL_MIN_DEBUG
                    : QuestNavConstants.Logging.NT_LOG_LEVEL_MIN_STANDARD,
                QuestNavConstants.Logging.NT_LOG_LEVEL_MAX
            );
        }
        #endregion

        #region Data Publishing Methods

        /// <summary>
        /// Reusable frame data object to avoid allocations
        /// </summary>
        private readonly ProtobufQuestNavFrameData frameData = new();

        /// <summary>
        /// Publishes current frame data to NetworkTables including position, rotation, and timing information
        /// </summary>
        /// <param name="frameCount">Unity frame count</param>
        /// <param name="timeStamp">Unity time stamp</param>
        /// <param name="serverTimestamp">Current NT server time in nanoseconds, or 0 if unknown</param>
        /// <param name="pose">Current VR headset position</param>
        /// <param name="isTracking">Is the headset is currently tracking its position</param>
        /// <param name="alignmentState">What the pose is referenced to</param>
        /// <param name="resetEpoch">Counter that changes whenever the pose is re-placed</param>
        public void PublishFrameData(
            int frameCount,
            double timeStamp,
            long serverTimestamp,
            Pose3d pose,
            bool isTracking,
            AlignmentState alignmentState,
            uint resetEpoch
        )
        {
            frameData.FrameCount = frameCount;
            frameData.Timestamp = timeStamp;
            frameData.ServerTimestamp = serverTimestamp;
            frameData.Pose3D = pose.ToProtobuf();
            frameData.IsTracking = isTracking;
            frameData.AlignmentState = alignmentState;
            frameData.ResetEpoch = resetEpoch;

            // Publish data
            frameDataPublisher.Set(frameData);
        }

        /// <summary>
        /// Reusable device data object to avoid allocations
        /// </summary>
        private readonly ProtobufQuestNavDeviceData deviceData = new();

        /// <summary>
        /// Publishes current device data to NetworkTables including tracking status and battery level
        /// </summary>
        /// <param name="trackingLostCounter">Number of times tracking was lost this session</param>
        /// <param name="batteryPercent">Current battery percentage</param>
        public void PublishDeviceData(int trackingLostCounter, int batteryPercent)
        {
            deviceData.TrackingLostCounter = trackingLostCounter;
            deviceData.BatteryPercent = batteryPercent;

            // Publish data
            deviceDataPublisher.Set(deviceData);
        }

        /// <summary>
        /// Returns a camera source with the given sub-topic
        /// </summary>
        /// <param name="name">The sub-topic for the camera source</param>
        /// <returns>An ICameraSource for the given topic or null</returns>
        public INtCameraSource CreateCameraSource(string name)
        {
            return new NtCameraSource(ntInstance, name);
        }

        #endregion

        #region Command Processing

        /// <summary>
        /// Default command returned when no command is available from the robot
        /// </summary>
        private readonly ProtobufQuestNavCommand defaultCommand = new()
        {
            Type = QuestNavCommandType.CommandTypeUnspecified,
            CommandId = 0,
        };

        /// <summary>
        /// Gets all command requests from the robot since the last read, or an empty array if none available
        /// </summary>
        /// <returns>All command requests since the last read</returns>
        public TimestampedValue<ProtobufQuestNavCommand>[] GetCommandRequests()
        {
            return commandRequestSubscriber.ReadQueueValues();
        }

        /// <summary>
        /// Sends a command response back to the robot
        /// </summary>
        /// <param name="response">The response containing success status and any error messages</param>
        private void SetCommandResponse(ProtobufQuestNavCommandResponse response)
        {
            commandResponsePublisher.Set(response);
        }

        /// <summary>
        /// Sends a command processing success response back to the robot
        /// </summary>
        /// <param name="commandId">command_id</param>
        public void SendCommandSuccessResponse(uint commandId)
        {
            SetCommandResponse(
                new ProtobufQuestNavCommandResponse { CommandId = commandId, Success = true }
            );
        }

        /// <summary>
        /// Sends a command processing error response back to the robot
        /// </summary>
        /// <param name="commandId">command_id</param>
        /// <param name="errorMessage">error message</param>
        public void SendCommandErrorResponse(uint commandId, string errorMessage)
        {
            SetCommandResponse(
                new ProtobufQuestNavCommandResponse
                {
                    CommandId = commandId,
                    Success = false,
                    ErrorMessage = errorMessage,
                }
            );
        }

        #endregion

        #region Lifecycle
        /// <summary>
        /// Populates event subscribers with initial data. Should be called AFTER all other classes subscribe.
        /// </summary>
        public void Initialize()
        {
            // Starts the first lookup; the address arrives through a later Periodic.
            localAddress.Poll();
            OnIpAddressChanged?.Invoke(IpAddress);
            if (IsConnected)
            {
                OnConnect?.Invoke();
            }
            else
            {
                OnDisconnect?.Invoke();
            }
        }

        /// <summary>
        /// Performs periodic updates including connection polling and logging.
        /// </summary>
        public void Periodic()
        {
            PollForNewIpAddress();
            PollForConnectionStatus();
            PollInternalNtLog();
        }

        /// <summary>
        /// Applies a finished local address lookup and raises the change event on this thread.
        /// </summary>
        private void PollForNewIpAddress()
        {
            localAddress.Poll();
        }

        private void OnLocalAddressChanged(string address)
        {
            QueuedLogger.Log(
                address == null ? "Lost local IP address" : $"Got new IP Address: {address}"
            );
            OnIpAddressChanged?.Invoke(IpAddress);
        }

        /// <summary>
        /// Monitors connection state and raises connect/disconnect events.
        /// </summary>
        private void PollForConnectionStatus()
        {
            switch (IsConnected)
            {
                case true when !wasConnected:
                    // If we connected and weren't previously
                    wasConnected = true;
                    if (!UpdateRobotAddress())
                        QueuedLogger.Log("Connected to NT4");
                    OnConnect?.Invoke();
                    break;
                case true:
                    // The address can be unknown at the connect edge, and a reconnect to another
                    // address (USB to Wi-Fi) can happen between two polls
                    UpdateRobotAddress();
                    break;
                case false when wasConnected:
                    // If we disconnected and were previously
                    QueuedLogger.Log("Disconnected from NT4");
                    RobotIpAddress = "";
                    wasConnected = false;
                    OnDisconnect?.Invoke();
                    break;
            }
        }

        /// <summary>
        /// Records which server the client reached, and logs it with the negotiated protocol
        /// when it changes. The address is diagnostic only, so a failed lookup never stops
        /// connection handling.
        /// </summary>
        /// <returns>Whether the server's address is known</returns>
        private bool UpdateRobotAddress()
        {
            if (connectionLookupFailed)
                return false;

            NtConnectionInfo[] connections;
            try
            {
                connections = ntInstance.GetConnections();
            }
            catch (Exception e)
            {
                connectionLookupFailed = true;
                QueuedLogger.LogWarning(
                    $"Can't read the NT4 connection, so the robot address is unknown: {e.Message}"
                );
                return false;
            }

            if (connections.Length == 0)
            {
                // Dropped again between NT_IsConnected and NT_GetConnections
                return RobotIpAddress != "";
            }

            var connection = connections[0];
            if (connection.RemoteIp == RobotIpAddress)
                return true;

            RobotIpAddress = connection.RemoteIp;
            QueuedLogger.Log(
                $"Connected to NT4 at {connection.RemoteIp}:{connection.RemotePort} "
                    + $"(protocol {connection.ProtocolVersionString})"
            );
            return true;
        }

        /// <summary>
        /// Processes and logs any pending NetworkTables internal messages.
        /// Respects the enableDebugLogging tunable - when disabled, only WARNING and above are logged.
        /// </summary>
        private void PollInternalNtLog()
        {
            if (ntInstanceLogger == null)
            {
                QueuedLogger.LogWarning("NT Instance logger not initialized");
                return;
            }
            var messages = ntInstanceLogger.PollForMessages();
            if (messages == null)
                return;

            foreach (var message in messages)
            {
                QueuedLogger.Log($"[NTCoreInternal/{message.filename}] {message.message}");
            }
        }
        #endregion
    }
}
