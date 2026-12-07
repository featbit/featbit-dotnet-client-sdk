using System;
using FeatBit.Sdk.Client.Model;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FeatBit.Sdk.Client.Options
{
    public class FbOptionsBuilder
    {
        private readonly string _secret;
        private bool _offline;
        private FeatureFlag[] _bootstrap;
        private DataSyncMode _dataSyncMode;
        private Uri _pollingUri;
        private TimeSpan _pollingInterval;
        private Uri _eventUri;
        private ILoggerFactory _loggerFactory;
        private TimeSpan _retryInitialDelay;
        private TimeSpan _retryMaxDelay;
        private bool _failFastOnUnauthorized;

        public FbOptionsBuilder() : this(string.Empty)
        {
        }

        public FbOptionsBuilder(string secret)
        {
            _offline = false;
            _bootstrap = Array.Empty<FeatureFlag>();
            _secret = secret;
            _dataSyncMode = DataSyncMode.Polling;

            _pollingUri = new Uri("http://localhost:5100");
            _pollingInterval = TimeSpan.FromMinutes(5);

            _eventUri = new Uri("http://localhost:5100");

            _loggerFactory = NullLoggerFactory.Instance;

            _retryInitialDelay = TimeSpan.FromSeconds(2);
            _retryMaxDelay = TimeSpan.FromMinutes(5);
            _failFastOnUnauthorized = true;
        }

        public FbOptions Build()
        {
            return new FbOptions(_offline, _bootstrap, _secret, _dataSyncMode, _pollingUri, _pollingInterval, _eventUri,
                _loggerFactory, _retryInitialDelay, _retryMaxDelay, _failFastOnUnauthorized);
        }

        /// <param name="pollingUri">the base URI of the evaluation server; a path without a trailing slash is
        /// treated as if it had one</param>
        /// <param name="pollingInterval">how often to poll; must be greater than zero</param>
        public FbOptionsBuilder Polling(Uri pollingUri, TimeSpan? pollingInterval = null)
        {
            if (pollingUri == null)
            {
                throw new ArgumentNullException(nameof(pollingUri));
            }

            if (pollingInterval.HasValue && pollingInterval.Value <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(pollingInterval), "must be greater than zero");
            }

            _dataSyncMode = DataSyncMode.Polling;

            _pollingUri = WithTrailingSlash(pollingUri);
            if (pollingInterval.HasValue)
            {
                _pollingInterval = pollingInterval.Value;
            }

            return this;
        }

        /// <summary>
        /// Configures the exponential backoff applied after consecutive failed polls.
        /// </summary>
        /// <param name="initialDelay">the delay before the first retry; doubles on each consecutive failure</param>
        /// <param name="maxDelay">the upper bound of the delay</param>
        public FbOptionsBuilder PollingRetry(TimeSpan initialDelay, TimeSpan maxDelay)
        {
            if (initialDelay <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(initialDelay), "must be greater than zero");
            }

            if (maxDelay < initialDelay)
            {
                throw new ArgumentOutOfRangeException(nameof(maxDelay), "must not be less than initialDelay");
            }

            _retryInitialDelay = initialDelay;
            _retryMaxDelay = maxDelay;
            return this;
        }

        /// <summary>
        /// Whether an HTTP 401 before the first successful sync stops polling for good. Defaults to true.
        /// A 401 after the first successful sync is always retried with backoff.
        /// </summary>
        public FbOptionsBuilder FailFastOnUnauthorized(bool failFast)
        {
            _failFastOnUnauthorized = failFast;
            return this;
        }

        /// <param name="eventUri">the base URI of the event endpoint; a path without a trailing slash is
        /// treated as if it had one</param>
        public FbOptionsBuilder Event(Uri eventUri)
        {
            if (eventUri == null)
            {
                throw new ArgumentNullException(nameof(eventUri));
            }

            _eventUri = WithTrailingSlash(eventUri);
            return this;
        }

        // Relative URLs are resolved against the last '/' of the base, so "http://host/featbit" would lose
        // "featbit" when "api/..." is appended to it.
        private static Uri WithTrailingSlash(Uri uri)
        {
            if (!uri.IsAbsoluteUri || uri.AbsolutePath.EndsWith("/", StringComparison.Ordinal))
            {
                return uri;
            }

            return new UriBuilder(uri) { Path = uri.AbsolutePath + "/" }.Uri;
        }

        public FbOptionsBuilder Offline(bool offline)
        {
            _offline = offline;
            return this;
        }

        public FbOptionsBuilder Bootstrap(FeatureFlag[] bootstrap)
        {
            _bootstrap = bootstrap ?? Array.Empty<FeatureFlag>();
            return this;
        }

        public FbOptionsBuilder LoggerFactory(ILoggerFactory loggerFactory)
        {
            _loggerFactory = loggerFactory;
            return this;
        }
    }
}