using System;
using System.Collections.Generic;
using System.Linq;

namespace RPGCompiler.Core.Classic
{
    // The program's indicators, by name: 01-99, L0-L9, LR, MR, H0-H9, U1-U8, OA-OG, OV and 1P
    public sealed class Indicators
    {
        public static readonly IReadOnlyList<string> All =
            Enumerable.Range(1, 99).Select(i => i.ToString("00"))
                .Concat(Enumerable.Range(0, 10).Select(i => "L" + i))
                .Concat(new[] { "LR", "MR", "1P" })
                .Concat(Enumerable.Range(0, 10).Select(i => "H" + i))
                .Concat(Enumerable.Range(1, 8).Select(i => "U" + i))
                .Concat("ABCDEFG".Select(c => "O" + c))
                .Concat(new[] { "OV" })
                .ToList();

        static readonly HashSet<string> Valid = new(All, StringComparer.OrdinalIgnoreCase);

        readonly Dictionary<string, bool> state = new(StringComparer.OrdinalIgnoreCase);

        public static bool IsValid(string name) => Valid.Contains(Normalize(name));

        // "1" -> "01" so single-digit numeric indicators can be written either way
        public static string Normalize(string name)
        {
            name = name.Trim().ToUpperInvariant();
            return name.Length == 1 && char.IsAsciiDigit(name[0]) ? "0" + name : name;
        }

        public bool this[string name]
        {
            get => state.TryGetValue(Normalize(name), out var on) && on;
            set
            {
                var n = Normalize(name);
                if (!Valid.Contains(n)) throw new RpgRuntimeException($"Unknown indicator {name}");
                state[n] = value;
            }
        }

        // The indicators currently on, in the standard order
        public IEnumerable<string> On => All.Where(n => this[n]);

        public bool AnyOn(IEnumerable<string> names) => names.Any(n => this[n]);

        public void SetAll(IEnumerable<string> names, bool value)
        {
            foreach (var n in names) this[n] = value;
        }
    }
}
