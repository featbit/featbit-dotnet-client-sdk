using System;
using System.Collections.Generic;
using System.Linq;
using FeatBit.Sdk.Client.Store;
using Microsoft.Extensions.Logging;

namespace FeatBit.Sdk.Client.ChangeTracker
{
    public delegate void Subscriber(FlagValueChangedEvent theEvent);

    internal class FlagTracker : IFlagTracker
    {
        private readonly IMemoryStore _store;
        private readonly ILogger _logger;

        private readonly object _subscriberLock = new object();
        internal readonly List<Subscriber> Subscribers = new List<Subscriber>();

        private readonly object _keyedSubscriberLock = new object();
        internal readonly Dictionary<string, List<Subscriber>> KeyedSubscribers =
            new Dictionary<string, List<Subscriber>>();

        public FlagTracker(IMemoryStore store, ILogger logger = null)
        {
            _store = store;
            _logger = logger;
            store.FlagValueChanged += HandleFlagValueChangedEvent;
        }

        public void Subscribe(Subscriber subscriber)
        {
            lock (_subscriberLock)
            {
                if (!Subscribers.Contains(subscriber))
                {
                    Subscribers.Add(subscriber);
                }
            }
        }

        public void Subscribe(string key, Subscriber subscriber)
        {
            lock (_keyedSubscriberLock)
            {
                if (!KeyedSubscribers.TryGetValue(key, out var keyedSubscribers))
                {
                    keyedSubscribers = new List<Subscriber>();
                    KeyedSubscribers[key] = keyedSubscribers;
                }

                if (!keyedSubscribers.Contains(subscriber))
                {
                    keyedSubscribers.Add(subscriber);
                }
            }
        }

        public void Unsubscribe(Subscriber subscriber)
        {
            lock (_subscriberLock)
            {
                Subscribers.Remove(subscriber);
            }
        }

        public void Unsubscribe(string key, Subscriber subscriber)
        {
            lock (_keyedSubscriberLock)
            {
                if (KeyedSubscribers.TryGetValue(key, out var keyedSubscribers))
                {
                    keyedSubscribers.Remove(subscriber);
                }
            }
        }

        // Runs on the polling thread. Subscribers come from application code, so a failing one must not stop the
        // others or abort the sync that raised the event, and the lists may change while we are notifying.
        private void HandleFlagValueChangedEvent(object sender, FlagValueChangedEvent theEvent)
        {
            Subscriber[] subscribers;
            lock (_subscriberLock)
            {
                subscribers = Subscribers.ToArray();
            }

            Subscriber[] keyedSubscribers = null;
            lock (_keyedSubscriberLock)
            {
                if (KeyedSubscribers.TryGetValue(theEvent.Key, out var list))
                {
                    keyedSubscribers = list.ToArray();
                }
            }

            Notify(subscribers, theEvent);
            Notify(keyedSubscribers, theEvent);
        }

        private void Notify(Subscriber[] subscribers, FlagValueChangedEvent theEvent)
        {
            if (subscribers == null)
            {
                return;
            }

            foreach (var subscriber in subscribers)
            {
                try
                {
                    subscriber.Invoke(theEvent);
                }
                catch (Exception ex)
                {
                    _logger?.LogError(ex, "A flag change subscriber threw an exception for flag {FlagKey}.", theEvent.Key);
                }
            }
        }

        public void Dispose()
        {
            lock (_subscriberLock)
            {
                Subscribers.Clear();
            }

            lock (_keyedSubscriberLock)
            {
                KeyedSubscribers.Clear();
            }

            _store.FlagValueChanged -= HandleFlagValueChangedEvent;
        }
    }
}