using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using FeatBit.Sdk.Client.Model;

namespace FeatBit.Sdk.Client.Store
{
    public class DefaultMemoryStore : IMemoryStore
    {
        private const string FlagArchivedReason = "flag archived";

        private readonly ConcurrentDictionary<string, FeatureFlag> _items;

        // Change events in the order the writes happened. Delivered by one thread at a time, outside any lock of
        // the writer, so a slow or re-entrant subscriber cannot hold up a writer and events never arrive out of
        // order (an old value announced after a newer one).
        private readonly ConcurrentQueue<FlagValueChangedEvent> _pending = new ConcurrentQueue<FlagValueChangedEvent>();
        private int _delivering;

        public DefaultMemoryStore(IEnumerable<FeatureFlag> bootstrap)
        {
            var kvs = bootstrap.Select(flag => new KeyValuePair<string, FeatureFlag>(flag.Id, flag));
            _items = new ConcurrentDictionary<string, FeatureFlag>(kvs);
        }

        public FeatureFlag Get(string key)
        {
            if (_items.TryGetValue(key, out var flag))
            {
                // archived flag is treated as not found
                return flag.MatchReason == FlagArchivedReason ? null : flag;
            }

            return null;
        }

        public ICollection<FeatureFlag> GetAll() => _items.Values
            .Where(flag => flag.MatchReason != FlagArchivedReason)
            .ToArray();

        public void Upsert(FeatureFlag flag)
        {
            Commit(flag);
            Notify();
        }

        // Stores the flag and queues the change event, if any, without raising it. Lets a caller keep its own lock
        // around the write only (so the queue is in write order), and call Notify outside of it.
        internal void Commit(FeatureFlag flag)
        {
            FlagValueChangedEvent theEvent = null;

            _items.AddOrUpdate(
                flag.Id,
                addValueFactory: _ =>
                {
                    theEvent = new FlagValueChangedEvent(flag.Id, null, flag.Variation);
                    return flag;
                },
                updateValueFactory: (_, existingFlag) =>
                {
                    theEvent = existingFlag.Variation != flag.Variation
                        ? new FlagValueChangedEvent(flag.Id, existingFlag.Variation, flag.Variation)
                        : null;

                    return flag;
                }
            );

            if (theEvent != null)
            {
                _pending.Enqueue(theEvent);
            }
        }

        // Raises the queued events. If another thread is already delivering, it picks them up.
        internal void Notify()
        {
            while (Interlocked.CompareExchange(ref _delivering, 1, 0) == 0)
            {
                try
                {
                    while (_pending.TryDequeue(out var theEvent))
                    {
                        FlagValueChanged?.Invoke(this, theEvent);
                    }
                }
                finally
                {
                    Volatile.Write(ref _delivering, 0);
                }

                // an event queued after the last dequeue but before the release above
                if (_pending.IsEmpty)
                {
                    return;
                }
            }
        }

        public event EventHandler<FlagValueChangedEvent> FlagValueChanged;
    }
}