using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace RPGCompiler.Core.Classic
{
    // Run-time semantics of the calculation operation codes (Section 16). Operand values are
    // always read before the Result Field is written, since Factor 1/2 may name the Result Field.
    public abstract partial class RpgProgram
    {
        // remainder of the most recent DIV, for an immediately following MVR
        RpgDecimal remainder = RpgDecimal.Zero;

        bool AsciiCollating => Options.Collating == 'S';

        // ---- arithmetic ----

        protected void Add(IRpgValue f1, IRpgValue f2, IRpgTarget r, bool h)
        {
            var sum = f1.Number + f2.Number;
            r.Assign(sum, h);
        }

        protected void Sub(IRpgValue f1, IRpgValue f2, IRpgTarget r, bool h)
        {
            var diff = f1.Number - f2.Number;
            r.Assign(diff, h);
        }

        protected void Mult(IRpgValue f1, IRpgValue f2, IRpgTarget r, bool h)
        {
            var product = f1.Number * f2.Number;
            r.Assign(product, h);
        }

        // The quotient is computed to the Result Field's decimal positions (one more when half
        // adjusting); the remainder kept for MVR is Factor 1 minus the truncated quotient times
        // Factor 2
        protected void Div(IRpgValue f1, IRpgValue f2, IRpgTarget r, bool h)
        {
            var a = f1.Number;
            var b = f2.Number;
            if (b.IsZero)
            {
                RuntimeError("DIVIDE BY ZERO");
                r.Assign(RpgDecimal.Zero);
                remainder = RpgDecimal.Zero;
                return;
            }
            var truncated = RpgDecimal.Divide(a, b, r.Decimals);
            remainder = a - truncated * b;
            r.Assign(h ? RpgDecimal.Divide(a, b, r.Decimals + 1) : truncated, h);
        }

        protected void Mvr(IRpgTarget r) => r.Assign(remainder);

        protected void ZAdd(IRpgValue f2, IRpgTarget r, bool h)
        {
            var v = f2.Number;
            r.Assign(v, h);
        }

        protected void ZSub(IRpgValue f2, IRpgTarget r, bool h)
        {
            var v = -f2.Number;
            r.Assign(v, h);
        }

        // The result is rounded at the Result Field's decimal positions
        protected void Sqrt(IRpgValue f2, IRpgTarget r)
        {
            var v = f2.Number;
            if (v.Sign < 0)
            {
                RuntimeError("SQRT OPERATION ERROR");
                r.Assign(RpgDecimal.Zero);
                return;
            }
            r.Assign(RpgDecimal.Sqrt(v, r.Decimals));
        }

        protected void Xfoot(RpgVector array, IRpgTarget r, bool h)
        {
            var sum = RpgDecimal.Zero;
            foreach (var e in array.Elements) sum += e.Number;
            r.Assign(sum, h);
        }

        // ---- comparison ----

        // Numeric items compare by value after decimal alignment; alphanumeric items are
        // left-justified, blank-padded to equal length and compared in the collating sequence
        protected int Compare(IRpgValue a, IRpgValue b) =>
            a.IsNumeric && b.IsNumeric ? a.Number.CompareTo(b.Number) : Ebcdic.Compare(a.Zoned, b.Zoned, AsciiCollating);

        // TESTN: (all numeric, numeric with leading blanks, all blank)
        protected static (bool numeric, bool leadingBlanks, bool blank) TestN(IRpgValue field)
        {
            var s = field.Zoned;
            if (s.Length > 0 && s.All(c => c == ' ')) return (false, false, true);
            var firstNonBlank = 0;
            while (firstNonBlank < s.Length && s[firstNonBlank] == ' ') firstNonBlank++;
            var digits = s.Substring(firstNonBlank);
            if (!IsUnsignedNumeric(digits)) return (false, false, false);
            return firstNonBlank == 0 ? (true, false, false) : (false, s.Length > 1, false);
        }

        // every character an unsigned digit except the low-order one, which may also carry a
        // plus/minus sign zone or be a '+' or '-' character
        static bool IsUnsignedNumeric(string s)
        {
            if (s.Length == 0) return false;
            for (int i = 0; i < s.Length - 1; i++)
                if (Ebcdic.Zone(s[i]) != Ebcdic.UnsignedZone || Ebcdic.Digit(s[i]) > 9) return false;
            var last = s[^1];
            if (last == '+' || last == '-') return true;
            var zone = Ebcdic.Zone(last);
            return Ebcdic.Digit(last) <= 9 && (zone == Ebcdic.UnsignedZone || zone == Ebcdic.PositiveZone || zone == Ebcdic.NegativeZone);
        }

        // TESTZ: (plus, minus, other) from the zone of an alphanumeric field's leftmost character,
        // or a numeric field's sign
        protected static (bool plus, bool minus, bool other) TestZ(IRpgValue field)
        {
            if (field.IsNumeric)
                return (field.Number.Sign >= 0, field.Number.Sign < 0, false);
            var c = field.Zoned.Length > 0 ? field.Zoned[0] : ' ';
            var zone = Ebcdic.Zone(c);
            if (zone == Ebcdic.PositiveZone || c == '&') return (true, false, false);
            if (zone == Ebcdic.NegativeZone || c == '-') return (false, true, false);
            return (false, false, true);
        }

        // ---- moves ----

        // MOVE: characters move right to left from the rightmost position until the source is
        // exhausted or the destination filled; between numeric and alphanumeric items the digit
        // nibbles move and the sign travels in the zone of the rightmost character
        protected static void Move(IRpgValue src, IRpgTarget dst)
        {
            var s = src.Zoned;
            var d = dst.Zoned;
            dst.SetZoned(s.Length >= d.Length ? s.Substring(s.Length - d.Length) : d.Substring(0, d.Length - s.Length) + s);
        }

        // MOVEL: characters move left to right from the leftmost position. The sign is transferred
        // only into a numeric result no longer than Factor 2, or an alphanumeric result no shorter.
        protected static void MoveL(IRpgValue src, IRpgTarget dst)
        {
            var s = src.Zoned;
            var d = dst.Zoned;
            var n = Math.Min(s.Length, d.Length);
            if (src.IsNumeric && dst.IsNumeric)
            {
                var digits = PlainDigits(s).Substring(0, n) + PlainDigits(d).Substring(n);
                var negative = dst.Length <= src.Length ? src.Number.Sign < 0 : dst.Number.Sign < 0;
                dst.SetZoned(WithSign(digits, negative));
            }
            else if (src.IsNumeric)
            {
                // numeric to alphanumeric: the digits, with the sign zone only if the whole source fits
                var chars = dst.Length >= src.Length ? s : PlainDigits(s);
                dst.SetZoned(chars.Substring(0, n) + d.Substring(n));
            }
            else if (dst.IsNumeric)
            {
                // alphanumeric to numeric: digit nibbles; the sign comes from the zone of whichever
                // character ends up in the rightmost position
                var moved = s.Substring(0, n) + d.Substring(n);
                var digits = PlainDigits(moved);
                var negative = n == d.Length ? Ebcdic.Zone(moved[^1]) == Ebcdic.NegativeZone : dst.Number.Sign < 0;
                dst.SetZoned(WithSign(digits, negative));
            }
            else
            {
                dst.SetZoned(s.Substring(0, n) + d.Substring(n));
            }
        }

        static string PlainDigits(string zoned)
        {
            var sb = new StringBuilder(zoned.Length);
            foreach (var c in zoned)
            {
                var digit = Ebcdic.Digit(c);
                sb.Append(digit <= 9 ? (char)('0' + digit) : '0');
            }
            return sb.ToString();
        }

        static string WithSign(string digits, bool negative) =>
            !negative || digits.Length == 0 ? digits
                : digits.Substring(0, digits.Length - 1) + Ebcdic.FromNibbles(Ebcdic.NegativeZone, digits[^1] - '0');

        // MOVEA: contiguous data moves from the leftmost position of Factor 2 (starting at its
        // element, if an indexed array) into the Result Field (likewise), across element
        // boundaries, until either end is reached. Numeric elements take part in their unpacked
        // (right f-zone) form. A figurative constant fills the rest of the result array.
        protected static void MoveA(object src, int srcStart, object dst, int dstStart)
        {
            var targets = dst is RpgVector dv ? dv.Elements.Skip(dstStart - 1).ToList() : new List<IRpgTarget> { (IRpgTarget)dst };
            var total = targets.Sum(t => t.Length);
            string data = src switch
            {
                Figurative f => new string(f.IsNumeric || targets.All(t => t.IsNumeric) ? '0' : ' ', total),
                RpgVector sv => string.Concat(sv.Elements.Skip(srcStart - 1).Select(e => e.Zoned)),
                IRpgValue v => v.Zoned,
                _ => string.Empty
            };
            var pos = 0;
            foreach (var t in targets)
            {
                if (pos >= data.Length) break;
                var current = t.Zoned;
                var take = Math.Min(t.Length, data.Length - pos);
                t.SetZoned(data.Substring(pos, take) + current.Substring(take));
                pos += take;
            }
        }

        // ---- move zone ----

        // Moves the zone of Factor 2's high- or low-order character (a numeric item's sign
        // position) to the Result Field's high- or low-order character (sign position)
        protected static void MoveZone(IRpgValue src, bool fromHigh, IRpgTarget dst, bool toHigh)
        {
            var s = src.Zoned;
            if (s.Length == 0 || dst.Length == 0) return;
            var zone = Ebcdic.Zone(fromHigh ? s[0] : s[^1]);
            var chars = dst.Zoned.ToCharArray();
            var i = toHigh ? 0 : chars.Length - 1;
            chars[i] = Ebcdic.WithZone(chars[i], zone);
            dst.SetZoned(new string(chars));
        }

        // ---- bits ----

        // Factor 2 of BITON/BITOF/TESTB: bit numbers ('0'-'7', bit 0 leftmost) in a literal, or
        // the bits that are on in a 1-byte field
        protected static int BitMask(string bitNumbers)
        {
            var mask = 0;
            foreach (var c in bitNumbers)
                if (c >= '0' && c <= '7') mask |= 0x80 >> (c - '0');
            return mask;
        }

        protected static int BitMask(IRpgValue field) => field.Zoned.Length > 0 ? Ebcdic.ToByte(field.Zoned[0]) : 0;

        protected static void BitOn(int mask, IRpgTarget r) => SetByte(r, GetByte(r) | mask);

        protected static void BitOf(int mask, IRpgTarget r) => SetByte(r, GetByte(r) & ~mask);

        // TESTB: (all the bits off, some on, all on)
        protected static (bool allOff, bool mixed, bool allOn) TestB(int mask, IRpgValue r)
        {
            var bits = GetByte(r) & mask;
            return (bits == 0, bits != 0 && bits != mask, bits == mask);
        }

        static int GetByte(IRpgValue r) => r.Zoned.Length > 0 ? Ebcdic.ToByte(r.Zoned[0]) : 0x40;

        static void SetByte(IRpgTarget r, int b) => r.SetZoned(Ebcdic.ToChar((byte)b) + r.Zoned.Substring(Math.Min(1, r.Zoned.Length)));

        // ---- vectors ----

        // LOKUP: searches `vector` from element `start` for the search word; with high/low
        // resulting indicators it finds the nearest higher/lower entry of an ordered vector
        // (equal takes precedence when also requested). On success a table's hold pointer and
        // hold area (and a related table's) are updated and an index field receives the element
        // number; on failure tables point back at their first element and the index field is 1.
        // Returns the relation of the entry found to the search word (1 higher, -1 lower, 0 equal),
        // or null if the search failed.
        protected int? Lokup(IRpgValue word, RpgVector vector, int start, IRpgTarget? indexField, RpgVector? related,
            bool high, bool low, bool equal)
        {
            var end = related != null ? Math.Min(vector.Count, related.Count) : vector.Count;
            var descending = vector.Sequence == 'D';
            int? found = null;
            int? relation = null;
            int? candidate = null;
            for (int i = start; i <= end; i++)
            {
                var cmp = Compare(vector.At(i), word);
                if (cmp == 0 && equal) { found = i; relation = 0; break; }
                if (high)
                {
                    if (!descending && cmp > 0) { found = i; relation = 1; break; }
                    if (descending) { if (cmp > 0) candidate = i; else break; }
                }
                if (low)
                {
                    if (descending && cmp < 0) { found = i; relation = -1; break; }
                    if (!descending) { if (cmp < 0) candidate = i; else break; }
                }
            }
            if (found == null && candidate != null)
            {
                found = candidate;
                relation = high && descending ? 1 : -1;
            }

            if (found is int f)
            {
                SelectTableEntry(vector, f, indexField);
                if (related != null) SelectTableEntry(related, f, null);
                return relation;
            }
            if (vector.IsTable && indexField == null) vector.HoldPointer = 1;
            if (related is { IsTable: true }) related.HoldPointer = 1;
            indexField?.Assign(RpgDecimal.FromInt(1));
            return null;
        }

        static void SelectTableEntry(RpgVector v, int index, IRpgTarget? indexField)
        {
            if (indexField != null)
            {
                indexField.Assign(RpgDecimal.FromInt(index));
            }
            else if (v.IsTable)
            {
                v.HoldPointer = index;
                v.Hold!.SetZoned(v.At(index).Zoned);
            }
        }

        // SORTA: into the vector's declared sequence (descending for D, otherwise ascending);
        // alphanumeric elements by the EBCDIC collating sequence
        protected static void Sorta(RpgVector array)
        {
            var values = array.Elements.Select(e => e.Zoned).ToList();
            Comparison<string> cmp = array.IsNumeric
                ? (a, b) => Zoned.ToNumber(a).CompareTo(Zoned.ToNumber(b))
                : (a, b) => Ebcdic.Compare(a, b);
            var sorted = values.OrderBy(v => v, Comparer<string>.Create(cmp)).ToList();
            if (array.Sequence == 'D') sorted.Reverse();
            for (int i = 0; i < sorted.Count; i++) array.At(i + 1).SetZoned(sorted[i]);
        }
    }
}
