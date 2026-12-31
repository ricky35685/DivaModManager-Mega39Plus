using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace DivaModManager
{
    public enum ModClassificationConfidence
    {
        None,
        Low,
        Medium,
        High
    }

    public sealed class ModClassification
    {
        private IReadOnlyList<string> displayCategories;
        private IReadOnlyList<string> displayEvidence;

        public ModClassification(
            string primaryCategory,
            IEnumerable<string> detectedCategories,
            string formatVariant,
            ModClassificationConfidence confidence,
            IEnumerable<string> evidence)
        {
            PrimaryCategory = primaryCategory ?? String.Empty;
            DetectedCategories = Array.AsReadOnly(detectedCategories?.ToArray() ?? Array.Empty<string>());
            FormatVariant = formatVariant ?? String.Empty;
            Confidence = confidence;
            Evidence = Array.AsReadOnly(evidence?.ToArray() ?? Array.Empty<string>());
        }

        public string PrimaryCategory { get; }
        public IReadOnlyList<string> DetectedCategories { get; }
        public string FormatVariant { get; }
        public ModClassificationConfidence Confidence { get; }
        public IReadOnlyList<string> Evidence { get; }
        public bool IsUnknown => DetectedCategories.Count == 0;

        [JsonIgnore] public string DisplayPrimaryCategory => ModDisplay.Category(PrimaryCategory);
        [JsonIgnore] public IReadOnlyList<string> DisplayCategories =>
            displayCategories ??= Array.AsReadOnly(DetectedCategories.Select(ModDisplay.Category).ToArray());
        [JsonIgnore] public string DisplayVariant => ModDisplay.Variant(FormatVariant);
        [JsonIgnore] public string DisplayConfidence => ModDisplay.Label(Confidence);
        [JsonIgnore] public IReadOnlyList<string> DisplayEvidence =>
            displayEvidence ??= Array.AsReadOnly(Evidence.Select(ModDisplay.Evidence).ToArray());

        public static ModClassification Unknown(params string[] evidence)
        {
            return new ModClassification(
                String.Empty,
                Array.Empty<string>(),
                String.Empty,
                ModClassificationConfidence.None,
                evidence ?? Array.Empty<string>());
        }
    }
}
