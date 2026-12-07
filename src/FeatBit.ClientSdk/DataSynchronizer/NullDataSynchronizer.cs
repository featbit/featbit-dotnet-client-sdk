using System;
using System.Threading.Tasks;

namespace FeatBit.Sdk.Client.DataSynchronizer
{
    internal sealed class NullDataSynchronizer : IDataSynchronizer
    {
        public bool Initialized => true;

        public DataSyncStatus Status => DataSyncStatus.Off;

        public event EventHandler<DataSyncStatusChangedEventArgs> StatusChanged
        {
            add { }
            remove { }
        }

        public Task<bool> StartAsync()
        {
            return Task.FromResult(true);
        }

        public void Dispose()
        {
        }
    }
}
