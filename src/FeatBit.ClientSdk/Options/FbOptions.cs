using System;
using FeatBit.Sdk.Client.Model;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FeatBit.Sdk.Client.Options
{
    public sealed class FbOptions
    {
        /// <summary>
        /// Whether or not this client is offline. If true, no calls to FeatBit will be made.
        /// </summary>
        /// <value>Defaults to <c>false</c></value>
        public bool Offline { get; set; }

        /// <summary>
        /// Feature flags to be used as initial data before the first data synchronization with FeatBit.
        /// </summary>
        /// <value>Defaults to an empty array.</value>
        public FeatureFlag[] Bootstrap { get; set; }

        /// <summary>
        /// The SDK secret for your FeatBit environment.
        /// </summary>
        public string Secret { get; set; }

        /// <summary>
        /// The data sync mode for the SDK.
        /// </summary>
        /// <value>Defaults to <see cref="DataSyncMode.Polling"/>.</value>
        public DataSyncMode DataSyncMode { get; set; }

        /// <summary>
        /// The base URI of the polling service
        /// </summary>
        /// <value>Defaults to http://localhost:5100.</value>
        public Uri PollingUri { get; set; }

        /// <summary>
        /// The time between polls. Must be greater than zero.
        /// </summary>
        /// <value>Defaults to 5 minutes.</value>
        public TimeSpan PollingInterval { get; set; }

        /// <summary>
        /// The base URI of the event service
        /// </summary>
        /// <value>Defaults to http://localhost:5100.</value>
        public Uri EventUri { get; set; }

        /// <summary>
        /// The logger factory used by FbClient.
        /// </summary>
        /// <value>Defaults to <see cref="NullLoggerFactory.Instance"/></value>
        public ILoggerFactory LoggerFactory { get; set; }

        /// <summary>
        /// The delay before the first retry after a failed poll. Doubles on every consecutive failure.
        /// </summary>
        /// <value>Defaults to 2 seconds, and never more than <see cref="PollingInterval"/> unless set explicitly.</value>
        public TimeSpan RetryInitialDelay
        {
            get => _retryInitialDelay;
            set
            {
                _retryInitialDelay = value;
                RetryConfigured = true;
            }
        }

        /// <summary>
        /// The upper bound of the retry delay after consecutive failed polls.
        /// </summary>
        /// <value>Defaults to 5 minutes, and never more than <see cref="PollingInterval"/> unless set explicitly.</value>
        public TimeSpan RetryMaxDelay
        {
            get => _retryMaxDelay;
            set
            {
                _retryMaxDelay = value;
                RetryConfigured = true;
            }
        }

        // true once the retry delays were set on purpose; until then they are kept within the polling interval,
        // so a failed poll is never retried later than it would be without backoff
        internal bool RetryConfigured { get; private set; }

        private TimeSpan _retryInitialDelay;
        private TimeSpan _retryMaxDelay;

        /// <summary>
        /// Whether an HTTP 401 received before the first successful sync stops polling for good
        /// (a 401 at that point almost always means a wrong secret). A 401 after the first successful sync
        /// is always treated as transient. If false, a 401 is retried with backoff at any time.
        /// </summary>
        /// <value>Defaults to <c>true</c>.</value>
        public bool FailFastOnUnauthorized { get; set; }

        internal FbOptions(
            bool offline,
            FeatureFlag[] bootstrap,
            string secret,
            DataSyncMode dataSyncMode,
            Uri pollingUri,
            TimeSpan pollingInterval,
            Uri eventUri,
            ILoggerFactory loggerFactory,
            TimeSpan retryInitialDelay,
            TimeSpan retryMaxDelay,
            bool retryConfigured,
            bool failFastOnUnauthorized)
        {
            Offline = offline;
            Bootstrap = bootstrap;
            Secret = secret;

            DataSyncMode = dataSyncMode;

            PollingUri = pollingUri;
            PollingInterval = pollingInterval;

            EventUri = eventUri;

            LoggerFactory = loggerFactory;

            _retryInitialDelay = retryInitialDelay;
            _retryMaxDelay = retryMaxDelay;
            RetryConfigured = retryConfigured;
            FailFastOnUnauthorized = failFastOnUnauthorized;
        }
    }
}