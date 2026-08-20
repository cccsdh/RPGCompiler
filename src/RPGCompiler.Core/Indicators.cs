using System.Collections.Generic;

namespace RPGCompiler.Core
{
    // Extension helpers over the per-program indicator dictionary that generated code
    // uses to model classical RPG indicators (*IN01.."*IN99, *INLR, etc.).
    public static class IndicatorExtensions
    {
        public static bool Get(this Dictionary<string, bool> indicators, string name)
            => indicators.TryGetValue(name.ToUpperInvariant(), out var v) && v;

        public static void Set(this Dictionary<string, bool> indicators, string name, bool value)
            => indicators[name.ToUpperInvariant()] = value;
    }
}
