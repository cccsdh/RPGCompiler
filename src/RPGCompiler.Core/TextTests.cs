using System.Linq;

namespace RPGCompiler.Core
{
    // Runtime helpers backing the TESTN opcode's numeric/blank content checks.
    public static class TextTests
    {
        public static bool IsAllNumeric(string? s) => !string.IsNullOrEmpty(s) && s.All(char.IsDigit);

        public static bool IsNumericWithLeadingBlanks(string? s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            var trimmed = s.TrimStart(' ');
            return trimmed.Length > 0 && trimmed.Length < s.Length && trimmed.All(char.IsDigit);
        }

        public static bool IsAllBlank(string? s) => string.IsNullOrEmpty(s) || s.Trim().Length == 0;
    }
}
