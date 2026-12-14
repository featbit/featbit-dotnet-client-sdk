using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using FeatBit.Sdk.Client.Model;

namespace FeatBit.Sdk.Client.Store
{
    public class DefaultMemoryStore : IMemoryStore
    {
        private const string FlagArchivedReason = "flag archived";

        private readonly ConcurrentDictionary<string, FeatureFlag> _items;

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

        public void Upsert(FeatureFlag flag) => Notify(Commit(flag));

        // Stores the flag and returns the change event, if any, without raising it. Lets a caller keep its own
        // lock around the write only, and run subscribers (application code) outside of it.
        internal FlagValueChangedEvent Commit(FeatureFlag flag)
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

            return theEvent;
        }

        internal void Notify(FlagValueChangedEvent theEvent)
        {
            if (theEvent != null)
            {
                FlagValueChanged?.Invoke(this, theEvent);
            }
        }

        public event EventHandler<FlagValueChangedEvent> FlagValueChanged;
    }
}