using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;

namespace RPGCompiler.Core.Classic
{
    // A readable RPG data item: a field, vector element, literal, figurative constant or special word
    public interface IRpgValue
    {
        bool IsNumeric { get; }
        // digits for numeric items, characters for alphanumeric items
        int Length { get; }
        int Decimals { get; }
        // the numeric value (numeric items only)
        RpgDecimal Number { get; }
        // the character representation: alphanumeric content, or for a numeric item its
        // unpacked ("right f-zone") form - one digit per character, with the sign in the zone of
        // the rightmost character ('0'-'9' when positive, '}' and 'J'-'R' when negative)
        string Zoned { get; }
    }

    // A writable data item (a field or vector element)
    public interface IRpgTarget : IRpgValue
    {
        string Name { get; }
        // numeric: decimal alignment (truncating, or rounding with halfAdjust) then high-order truncation
        void Assign(RpgDecimal value, bool halfAdjust = false);
        // replaces the whole content from a zoned/character string of exactly Length characters
        void SetZoned(string zoned);
    }

    public static class Zoned
    {
        // The unpacked representation of a numeric value in `length` digits
        public static string FromNumber(BigInteger unscaled, int length)
        {
            var digits = BigInteger.Abs(unscaled).ToString().PadLeft(length, '0');
            digits = digits.Substring(digits.Length - length);
            if (unscaled.Sign >= 0 || length == 0) return digits;
            return digits.Substring(0, length - 1) + Ebcdic.FromNibbles(Ebcdic.NegativeZone, digits[length - 1] - '0');
        }

        // The digit nibbles of a zoned string as a non-negative integer (non-decimal nibbles count as 0)
        public static BigInteger DigitsOf(string zoned)
        {
            var sb = new StringBuilder(zoned.Length);
            foreach (var c in zoned)
            {
                var d = Ebcdic.Digit(c);
                sb.Append(d <= 9 ? (char)('0' + d) : '0');
            }
            return sb.Length == 0 ? BigInteger.Zero : BigInteger.Parse(sb.ToString());
        }

        public static bool IsNegative(string zoned) => zoned.Length > 0 && Ebcdic.Zone(zoned[^1]) == Ebcdic.NegativeZone;

        public static BigInteger ToNumber(string zoned)
        {
            var value = DigitsOf(zoned);
            return IsNegative(zoned) ? -value : value;
        }
    }

    public sealed class NumField : IRpgTarget
    {
        BigInteger unscaled;
        readonly BigInteger modulus;

        public NumField(string name, int length, int decimals)
        {
            Name = name;
            Length = length;
            Decimals = decimals;
            modulus = RpgDecimal.Pow10(length);
        }

        public string Name { get; }
        public bool IsNumeric => true;
        public int Length { get; }
        public int Decimals { get; }
        public bool ReadOnly { get; init; }
        public RpgDecimal Number => new(unscaled, Decimals);
        public string Zoned => Classic.Zoned.FromNumber(unscaled, Length);

        public void Assign(RpgDecimal value, bool halfAdjust = false)
        {
            // align, then keep only the low-order `Length` digits (BigInteger.Remainder keeps the sign)
            unscaled = BigInteger.Remainder(value.Rescale(Decimals, halfAdjust).Unscaled, modulus);
        }

        public void SetZoned(string zoned) => unscaled = BigInteger.Remainder(Classic.Zoned.ToNumber(zoned), modulus);

        public override string ToString() => Number.ToString();
    }

    public sealed class CharField : IRpgTarget
    {
        string text;

        public CharField(string name, int length)
        {
            Name = name;
            Length = length;
            text = new string(' ', length);
        }

        public string Name { get; }
        public bool IsNumeric => false;
        public int Length { get; }
        public int Decimals => 0;
        public RpgDecimal Number => throw new InvalidOperationException($"{Name} is alphanumeric");
        public string Zoned => text;
        public string Text => text;
        public bool ReadOnly { get; init; }

        public void Assign(RpgDecimal value, bool halfAdjust = false) => throw new InvalidOperationException($"{Name} is alphanumeric");

        public void SetZoned(string zoned) => text = Fit(zoned, Length);

        // pads with blanks / truncates on the right to exactly `length` characters
        public static string Fit(string s, int length) => s.Length >= length ? s.Substring(0, length) : s.PadRight(length);

        public override string ToString() => text;
    }

    public sealed class NumLiteral : IRpgValue
    {
        public NumLiteral(string text)
        {
            Number = RpgDecimal.Parse(text);
            Decimals = Number.Scale;
            Length = Math.Max(1, text.Count(char.IsAsciiDigit));
        }

        public bool IsNumeric => true;
        public int Length { get; }
        public int Decimals { get; }
        public RpgDecimal Number { get; }
        public string Zoned => Classic.Zoned.FromNumber(Number.Unscaled, Length);
        public override string ToString() => Number.ToString();
    }

    public sealed class CharLiteral : IRpgValue
    {
        public CharLiteral(string value) => Zoned = value;

        public bool IsNumeric => false;
        public int Length => Zoned.Length;
        public int Decimals => 0;
        public RpgDecimal Number => throw new InvalidOperationException("alphanumeric literal");
        public string Zoned { get; }
        public override string ToString() => Zoned;
    }

    // *BLANK(S) / *ZERO(S): both give blanks in an alphanumeric context and zeros in a numeric
    // one, with the length of the other factor (or the Result Field)
    public sealed class Figurative : IRpgValue
    {
        public Figurative(bool numeric, int length)
        {
            IsNumeric = numeric;
            Length = length;
        }

        public bool IsNumeric { get; }
        public int Length { get; }
        public int Decimals => 0;
        public RpgDecimal Number => RpgDecimal.Zero;
        public string Zoned => new(IsNumeric ? '0' : ' ', Length);
    }

    // The *INxx alias: a 1-character alphanumeric view of an indicator ('1' when on, '0' when
    // off); setting it turns the indicator on when the low-order bit of the character is on
    public sealed class IndicatorAlias : IRpgTarget
    {
        readonly Indicators indicators;
        readonly string indicator;

        public IndicatorAlias(Indicators indicators, string indicator)
        {
            this.indicators = indicators;
            this.indicator = indicator;
        }

        public string Name => "*IN" + indicator;
        public bool IsNumeric => false;
        public int Length => 1;
        public int Decimals => 0;
        public RpgDecimal Number => throw new InvalidOperationException(Name + " is alphanumeric");
        public string Zoned => indicators[indicator] ? "1" : "0";
        public void Assign(RpgDecimal value, bool halfAdjust = false) => throw new InvalidOperationException(Name + " is alphanumeric");
        public void SetZoned(string zoned) => indicators[indicator] = zoned.Length > 0 && (Ebcdic.ToByte(zoned[0]) & 1) == 1;
    }

    // An array or table (names beginning with TAB) declared in the Extension Specifications
    public sealed class RpgVector
    {
        readonly IRpgTarget[] elements;

        public RpgVector(string name, int count, int length, int? decimals, char sequence = ' ')
        {
            Name = name;
            IsNumeric = decimals.HasValue;
            ElementLength = length;
            ElementDecimals = decimals ?? 0;
            Sequence = sequence;
            elements = new IRpgTarget[count];
            for (int i = 0; i < count; i++)
                elements[i] = MakeElement($"{name},{i + 1}");
            IsTable = name.StartsWith("TAB", StringComparison.OrdinalIgnoreCase);
            if (IsTable) Hold = MakeElement(name);
        }

        // the *IN array: indicators 01-99 as 1-character elements
        public RpgVector(Indicators indicators)
        {
            Name = "*IN";
            ElementLength = 1;
            Sequence = ' ';
            elements = Enumerable.Range(1, 99).Select(i => (IRpgTarget)new IndicatorAlias(indicators, i.ToString("00"))).ToArray();
        }

        IRpgTarget MakeElement(string name) =>
            IsNumeric ? new NumField(name, ElementLength, ElementDecimals) : new CharField(name, ElementLength);

        public string Name { get; }
        public bool IsNumeric { get; }
        public bool IsTable { get; }
        public int ElementLength { get; }
        public int ElementDecimals { get; }
        // ' ' unordered, 'A' ascending, 'D' descending
        public char Sequence { get; }
        public int Count => elements.Length;
        public IReadOnlyList<IRpgTarget> Elements => elements;

        // tables: the hold area and the (1-based) hold pointer
        public IRpgTarget? Hold { get; }
        public int HoldPointer { get; set; } = 1;

        // The element at a 1-based index; an out-of-range index is a SUBSCRIPT ERROR
        public IRpgTarget At(int index)
        {
            if (index < 1 || index > elements.Length)
                throw new RpgRuntimeException($"SUBSCRIPT ERROR: {Name},{index} (valid range 1-{elements.Length})");
            return elements[index - 1];
        }

        public IRpgTarget At(IRpgValue index) => At(index.Number.ToInt32());

        // An unindexed table name: reads come from the hold area; writes go to both the hold area
        // and the element the hold pointer refers to
        public IRpgTarget Current => new TableCurrent(this);

        sealed class TableCurrent : IRpgTarget
        {
            readonly RpgVector table;
            public TableCurrent(RpgVector table) => this.table = table;
            IRpgTarget Hold => table.Hold!;
            public string Name => table.Name;
            public bool IsNumeric => Hold.IsNumeric;
            public int Length => Hold.Length;
            public int Decimals => Hold.Decimals;
            public RpgDecimal Number => Hold.Number;
            public string Zoned => Hold.Zoned;

            public void Assign(RpgDecimal value, bool halfAdjust = false)
            {
                Hold.Assign(value, halfAdjust);
                table.At(table.HoldPointer).SetZoned(Hold.Zoned);
            }

            public void SetZoned(string zoned)
            {
                Hold.SetZoned(zoned);
                table.At(table.HoldPointer).SetZoned(Hold.Zoned);
            }
        }

        // Loads compile-time data records: each record holds up to `perRecord` entries of
        // ElementLength characters (alternating with a second vector's entries when given)
        public static void LoadCompileTime(IReadOnlyList<string> records, int perRecord, RpgVector first, RpgVector? second = null)
        {
            var index = 0;
            foreach (var record in records)
            {
                var pos = 0;
                for (int e = 0; e < perRecord && index < first.Count; e++, index++)
                {
                    pos = LoadEntry(record, pos, first.At(index + 1));
                    if (second != null && index < second.Count)
                        pos = LoadEntry(record, pos, second.At(index + 1));
                }
                if (index >= first.Count) break;
            }
            // a short load fills the remaining elements by sequence (Section 20)
            for (; index < first.Count; index++)
            {
                first.FillDefault(index + 1);
                if (second != null && index < second.Count) second.FillDefault(index + 1);
            }
        }

        static int LoadEntry(string record, int pos, IRpgTarget element)
        {
            var text = pos < record.Length ? record.Substring(pos, Math.Min(element.Length, record.Length - pos)) : string.Empty;
            text = element.IsNumeric ? text.PadLeft(element.Length, '0').Replace(' ', '0') : text.PadRight(element.Length);
            element.SetZoned(text);
            return pos + element.Length;
        }

        void FillDefault(int index)
        {
            var e = At(index);
            if (Sequence == ' ') { e.SetZoned(new string(IsNumeric ? '0' : ' ', e.Length)); return; }
            if (IsNumeric)
                e.SetZoned(Classic.Zoned.FromNumber((Sequence == 'A' ? BigInteger.One : BigInteger.MinusOne) * (RpgDecimal.Pow10(e.Length) - 1), e.Length));
            else
                e.SetZoned(new string(Ebcdic.ToChar(Sequence == 'A' ? (byte)0xFF : (byte)0x00), e.Length));
        }
    }

    public class RpgRuntimeException : Exception
    {
        public RpgRuntimeException(string message) : base(message) { }
    }
}
