using System;
using System.Globalization;
using System.Numerics;

namespace RPGCompiler.Core.Classic
{
    // An exact signed decimal value (Unscaled / 10^Scale). RPG numeric fields hold up to 23
    // digits, and intermediate products up to twice that, which exceeds System.Decimal, so
    // arithmetic is done exactly on BigInteger and only aligned/truncated when stored in a field.
    public readonly struct RpgDecimal : IComparable<RpgDecimal>, IEquatable<RpgDecimal>
    {
        public BigInteger Unscaled { get; }
        public int Scale { get; }

        public RpgDecimal(BigInteger unscaled, int scale)
        {
            if (scale < 0) throw new ArgumentOutOfRangeException(nameof(scale));
            Unscaled = unscaled;
            Scale = scale;
        }

        public static readonly RpgDecimal Zero = new(BigInteger.Zero, 0);

        public static RpgDecimal FromInt(long value) => new(value, 0);

        public int Sign => Unscaled.Sign;
        public bool IsZero => Unscaled.IsZero;

        public static BigInteger Pow10(int n) => BigInteger.Pow(10, n);

        // Parses "[+|-]digits[.digits]" (the numeric literal syntax); a decimal comma is accepted too
        public static RpgDecimal Parse(string text)
        {
            var s = text.Trim().Replace(',', '.');
            var negative = false;
            if (s.StartsWith("+") || s.StartsWith("-"))
            {
                negative = s[0] == '-';
                s = s.Substring(1);
            }
            var dot = s.IndexOf('.');
            var digits = dot >= 0 ? s.Remove(dot, 1) : s;
            var scale = dot >= 0 ? s.Length - dot - 1 : 0;
            if (digits.Length == 0) digits = "0";
            var value = BigInteger.Parse(digits, NumberStyles.None, CultureInfo.InvariantCulture);
            return new RpgDecimal(negative ? -value : value, scale);
        }

        public static bool TryParse(string text, out RpgDecimal value)
        {
            value = Zero;
            var s = text.Trim().Replace(',', '.');
            if (s.Length == 0) return false;
            var start = s[0] == '+' || s[0] == '-' ? 1 : 0;
            var dots = 0;
            var digits = 0;
            for (int i = start; i < s.Length; i++)
            {
                if (s[i] == '.') dots++;
                else if (char.IsAsciiDigit(s[i])) digits++;
                else return false;
            }
            if (digits == 0 || dots > 1) return false;
            value = Parse(s);
            return true;
        }

        public RpgDecimal WithScale(int scale) =>
            scale >= Scale ? new RpgDecimal(Unscaled * Pow10(scale - Scale), scale) : Rescale(scale, false);

        // Aligns to `scale` decimal positions, dropping extra digits (truncation toward zero), or
        // with halfAdjust, first adding 5 (subtracting 5 if negative) at the digit to the right of
        // the last kept position
        public RpgDecimal Rescale(int scale, bool halfAdjust)
        {
            if (scale >= Scale) return WithScale(scale);
            var divisor = Pow10(Scale - scale);
            var q = BigInteger.DivRem(Unscaled, divisor, out var r);
            if (halfAdjust && BigInteger.Abs(r) * 2 >= divisor)
                q += Unscaled.Sign;
            return new RpgDecimal(q, scale);
        }

        public static RpgDecimal operator +(RpgDecimal a, RpgDecimal b)
        {
            var s = Math.Max(a.Scale, b.Scale);
            return new RpgDecimal(a.WithScale(s).Unscaled + b.WithScale(s).Unscaled, s);
        }

        public static RpgDecimal operator -(RpgDecimal a, RpgDecimal b)
        {
            var s = Math.Max(a.Scale, b.Scale);
            return new RpgDecimal(a.WithScale(s).Unscaled - b.WithScale(s).Unscaled, s);
        }

        public static RpgDecimal operator -(RpgDecimal a) => new(-a.Unscaled, a.Scale);

        public static RpgDecimal operator *(RpgDecimal a, RpgDecimal b) => new(a.Unscaled * b.Unscaled, a.Scale + b.Scale);

        // a / b truncated toward zero at `scale` decimal positions; throws DivideByZeroException
        public static RpgDecimal Divide(RpgDecimal a, RpgDecimal b, int scale)
        {
            if (b.IsZero) throw new DivideByZeroException();
            // a/b = (ua/10^sa) / (ub/10^sb); scaled by 10^scale: ua * 10^(scale + sb - sa) / ub
            var exp = scale + b.Scale - a.Scale;
            var numerator = a.Unscaled;
            var denominator = b.Unscaled;
            if (exp >= 0) numerator *= Pow10(exp);
            else denominator *= Pow10(-exp);
            return new RpgDecimal(BigInteger.Divide(numerator, denominator), scale);
        }

        // Square root rounded (half adjusted) at `scale` decimal positions; the value must not be negative
        public static RpgDecimal Sqrt(RpgDecimal a, int scale)
        {
            if (a.Sign < 0) throw new ArgumentOutOfRangeException(nameof(a));
            // compute with at least one extra digit, then round
            var k = Math.Max(scale + 1, (a.Scale + 1) / 2);
            var m = a.Unscaled * Pow10(2 * k - a.Scale);
            return new RpgDecimal(ISqrt(m), k).Rescale(scale, true);
        }

        // floor(sqrt(n)) by Newton's method, starting above the root so the iteration decreases monotonically
        static BigInteger ISqrt(BigInteger n)
        {
            if (n < 2) return n;
            var x = BigInteger.One << (int)((n.GetBitLength() + 1) / 2);
            while (true)
            {
                var y = (x + n / x) >> 1;
                if (y >= x) return x;
                x = y;
            }
        }

        public int CompareTo(RpgDecimal other)
        {
            var s = Math.Max(Scale, other.Scale);
            return WithScale(s).Unscaled.CompareTo(other.WithScale(s).Unscaled);
        }

        public bool Equals(RpgDecimal other) => CompareTo(other) == 0;
        public override bool Equals(object? obj) => obj is RpgDecimal d && Equals(d);
        public override int GetHashCode() => Rescale(0, false).Unscaled.GetHashCode();

        public static bool operator ==(RpgDecimal a, RpgDecimal b) => a.Equals(b);
        public static bool operator !=(RpgDecimal a, RpgDecimal b) => !a.Equals(b);
        public static bool operator <(RpgDecimal a, RpgDecimal b) => a.CompareTo(b) < 0;
        public static bool operator >(RpgDecimal a, RpgDecimal b) => a.CompareTo(b) > 0;
        public static bool operator <=(RpgDecimal a, RpgDecimal b) => a.CompareTo(b) <= 0;
        public static bool operator >=(RpgDecimal a, RpgDecimal b) => a.CompareTo(b) >= 0;

        // Integer part as an int (for indexes and loop counters); throws on overflow
        public int ToInt32() => (int)Rescale(0, false).Unscaled;

        public override string ToString()
        {
            var digits = BigInteger.Abs(Unscaled).ToString(CultureInfo.InvariantCulture).PadLeft(Scale + 1, '0');
            var text = Scale == 0 ? digits : digits.Substring(0, digits.Length - Scale) + "." + digits.Substring(digits.Length - Scale);
            return Unscaled.Sign < 0 ? "-" + text : text;
        }
    }
}
