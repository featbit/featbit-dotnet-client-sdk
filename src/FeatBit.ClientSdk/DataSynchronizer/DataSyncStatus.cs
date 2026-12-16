using System;

namespace FeatBit.Sdk.Client.DataSynchronizer
{
    /// <summary>
    /// The state of the connection between the client and FeatBit.
    /// </summary>
    public enum DataSyncStatus
    {
        /// <summary>
        /// The data synchronizer is running but has not yet completed its first successful sync.
        /// </summary>
        Initializing,

        /// <summary>
        /// The last sync succeeded; flag data is up to date.
        /// </summary>
        Valid,

        /// <summary>
        /// The client has synced successfully before, but the most recent attempt failed. Flag evaluations keep
        /// using the last known data, and the client keeps retrying with backoff.
        /// </summary>
        Interrupted,

        /// <summary>
        /// No data is being synchronized: the client is offline, was disposed, or stopped permanently
        /// (for example, a rejected secret before the first successful sync).
        /// Calling <see cref="IFbClient.StartAsync"/> again resumes polling, unless the client was disposed.
        /// </summary>
        Off
    }

    /// <summary>
    /// Describes a change of <see cref="DataSyncStatus"/>.
    /// </summary>
    public sealed class DataSyncStatusChangedEventArgs : EventArgs
    {
        public DataSyncStatus OldStatus { get; }

        public DataSyncStatus NewStatus { get; }

        public DataSyncStatusChangedEventArgs(DataSyncStatus oldStatus, DataSyncStatus newStatus)
        {
            OldStatus = oldStatus;
            NewStatus = newStatus;
        }
    }
}
