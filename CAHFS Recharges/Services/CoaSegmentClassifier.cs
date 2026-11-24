using System;

namespace CAHFS_Recharges.Services
{
    /// <summary>
    /// Maps chart strings / AE validate output to GL vs PPM for journal field selection.
    /// Values stored on C_AE_Feed_Items.DebitSegmentType / CreditSegmentType.
    /// </summary>
    public static class CoaSegmentClassifier
    {
        public const string Gl = "GL";
        public const string Ppm = "PPM";

        public static bool IsPpm(string? segmentType) =>
            string.Equals(segmentType, Ppm, StringComparison.OrdinalIgnoreCase);

        public static bool IsGl(string? segmentType) =>
            string.Equals(segmentType, Gl, StringComparison.OrdinalIgnoreCase);

        /// <summary>Prefer persisted type; fall back to string classification.</summary>
        public static string Resolve(string? storedType, string? chartString)
        {
            if (IsPpm(storedType)) return Ppm;
            if (IsGl(storedType)) return Gl;
            return Classify(chartString) ?? Gl;
        }

        /// <summary>
        /// Aligns with feed-load #COA rules: digit entity → GL; PPM*/SP/CP/FP / non-digit → PPM.
        /// </summary>
        public static string? Classify(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            raw = raw.Trim();
            if (raw.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase)) return null;

            if (raw.StartsWith("GL-", StringComparison.OrdinalIgnoreCase))
                return Gl;

            if (raw.StartsWith("PPM", StringComparison.OrdinalIgnoreCase)
                || raw.StartsWith("SP", StringComparison.OrdinalIgnoreCase)
                || raw.StartsWith("CP", StringComparison.OrdinalIgnoreCase)
                || raw.StartsWith("FP", StringComparison.OrdinalIgnoreCase))
                return Ppm;

            var clean = raw.Replace("-", "", StringComparison.Ordinal);
            if (clean.Length >= 4
                && char.IsDigit(clean[0]) && char.IsDigit(clean[1]) && char.IsDigit(clean[2])
                && (char.IsDigit(clean[3]) || clean[3] is 'A' or 'B' or 'a' or 'b'))
                return Gl;

            if (clean.Length > 0 && !char.IsDigit(clean[0]))
                return Ppm;

            return Gl;
        }

        /// <summary>
        /// AE erpValidateChartstring returns ppmSegments and/or segments when parse succeeds.
        /// </summary>
        public static string? FromErpValidate(object? glSegments, object? ppmSegments)
        {
            if (ppmSegments != null) return Ppm;
            if (glSegments != null) return Gl;
            return null;
        }
    }
}
