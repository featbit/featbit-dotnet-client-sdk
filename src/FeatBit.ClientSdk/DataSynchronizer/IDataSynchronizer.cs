using System;
using System.Threading.Tasks;

namespace FeatBit.Sdk.Client.DataSynchronizer
{
    public interface IDataSynchronizer : IDisposable
    {
        /// <summary>
        /// Indicates whether the data synchronizer has finished initializing, i.e. has synced at least once.
        /// </summary>
        public bool Initialized { get; }

        /// <summary>
        /// The current data synchronization status.
        /// </summary>
        DataSyncStatus Status { get; }

        /// <summary>
        /// Raised, on an arbitrary thread, whenever <see cref="Status"/> changes.
        /// </summary>
        event EventHandler<DataSyncStatusChangedEventArgs> StatusChanged;

        /// <summary>
        /// Starts the data synchronizer. Calling it again while running returns the pending start; calling it
        /// after the synchronizer stopped (<see cref="DataSyncStatus.Off"/>) resumes it.
        /// </summary>
        /// <returns>a <c>Task</c> which is completed once the data synchronizer has finished starting up</returns>
        Task<bool> StartAsync();
    }
}
