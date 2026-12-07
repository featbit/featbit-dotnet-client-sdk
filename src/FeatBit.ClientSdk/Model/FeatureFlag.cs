namespace FeatBit.Sdk.Client.Model
{
    public class FeatureFlag
    {
        public string Id { get; set; }

        public string Variation { get; set; }

        public string VariationType { get; set; }

        public string VariationId { get; set; }

        public bool SendToExperiment { get; set; }

        public string MatchReason { get; set; }

        /// <summary>
        /// Whether evaluations of this flag are reported as insights. Defaults to true, which is also what a
        /// server that does not send the setting means.
        /// </summary>
        public bool InsightsEnabled { get; set; } = true;

        /// <summary>
        /// When the flag was last updated, in Unix milliseconds on the server clock. Zero when the server did not
        /// send it.
        /// </summary>
        public long Timestamp { get; set; }
    }
}