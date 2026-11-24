using System;

namespace CAHFS_Recharges.Services
{
    public static class CoaDashFormatter
    {
        public const int Gl11UndashedLength = 59;
        public const int Gl8CoreUndashedLength = 43;

        public static bool CanAddDashes(string? raw) => TryFormatGl11(raw, out _);

        public static bool TryFormatGl11(string? raw, out string? dashed)
        {
            dashed = null;
            if (string.IsNullOrWhiteSpace(raw)) return false;

            var trimmed = raw.Trim();
            if (trimmed.Contains('-', StringComparison.Ordinal))
                return false;

            var cc = trimmed
                .Replace(" ", "", StringComparison.Ordinal)
                .Replace("/", "", StringComparison.Ordinal)
                .Replace("\t", "", StringComparison.Ordinal);

            // Same padding idea as journal ToGl11: core (43) through full (59) → pad right with zeros
            if (cc.Length < Gl8CoreUndashedLength || cc.Length > Gl11UndashedLength)
                return false;
            if (cc.Length < Gl11UndashedLength)
                cc = (cc + new string('0', Gl11UndashedLength)).Substring(0, Gl11UndashedLength);

            // AE entity: 0000–9999 or 000A/000B style
            if (!(char.IsDigit(cc[0]) && char.IsDigit(cc[1]) && char.IsDigit(cc[2])
                  && (char.IsDigit(cc[3]) || cc[3] is 'A' or 'B' or 'a' or 'b')))
                return false;

            dashed =
                cc.Substring(0, 4) + "-" +
                cc.Substring(4, 5) + "-" +
                cc.Substring(9, 7) + "-" +
                cc.Substring(16, 6) + "-" +
                cc.Substring(22, 2) + "-" +
                cc.Substring(24, 3) + "-" +
                cc.Substring(27, 10) + "-" +
                cc.Substring(37, 6) + "-" +
                cc.Substring(43, 4) + "-" +
                cc.Substring(47, 6) + "-" +
                cc.Substring(53, 6);

            return true;
        }
    }
}
