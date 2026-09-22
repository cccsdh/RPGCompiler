using System;
using System.Collections.Generic;
using System.Text;

namespace RPGCompiler.Core.Classic
{
    // RPG's zone/digit, sign, bit and collating semantics are defined in terms of EBCDIC bytes.
    // Character data is held as .NET strings, and viewed through code page 037 (a one-to-one
    // mapping between the 256 EBCDIC bytes and the Latin-1 characters) whenever the byte-level
    // representation matters.
    public static class Ebcdic
    {
        public const int PositiveZone = 0xC; // binary 1100
        public const int NegativeZone = 0xD; // binary 1101
        public const int UnsignedZone = 0xF; // binary 1111 (the zone of the digits '0'-'9')

        static readonly char[] ToCharTable = new char[256];
        static readonly Dictionary<char, byte> ToByteTable = new();

        static Ebcdic()
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var cp037 = Encoding.GetEncoding(37);
            for (int b = 0; b < 256; b++)
            {
                var c = cp037.GetString(new[] { (byte)b })[0];
                ToCharTable[b] = c;
                ToByteTable[c] = (byte)b;
            }
        }

        // characters outside code page 037 are treated as '?' (0x6F)
        public static byte ToByte(char c) => ToByteTable.TryGetValue(c, out var b) ? b : (byte)0x6F;

        public static char ToChar(byte b) => ToCharTable[b];

        public static int Zone(char c) => ToByte(c) >> 4;

        public static int Digit(char c) => ToByte(c) & 0xF;

        public static char WithZone(char c, int zone) => ToChar((byte)((zone << 4) | (ToByte(c) & 0xF)));

        // The character with the given zone and digit nibbles, e.g. (0xD, 3) -> 'L' (a negative 3)
        public static char FromNibbles(int zone, int digit) => ToChar((byte)((zone << 4) | digit));

        // Compares two alphanumeric values the way RPG does: left-justified in equal-length work
        // areas padded with blanks, character by character in the collating sequence
        public static int Compare(string a, string b, bool asciiCollating = false)
        {
            var len = Math.Max(a.Length, b.Length);
            for (int i = 0; i < len; i++)
            {
                var ca = i < a.Length ? a[i] : ' ';
                var cb = i < b.Length ? b[i] : ' ';
                if (ca == cb) continue;
                var diff = asciiCollating ? ca.CompareTo(cb) : ToByte(ca).CompareTo(ToByte(cb));
                if (diff != 0) return diff;
            }
            return 0;
        }

        // Decodes a hexadecimal literal body (e.g. "C1C2") as EBCDIC bytes
        public static string FromHex(string hex)
        {
            var sb = new StringBuilder(hex.Length / 2);
            for (int i = 0; i + 1 < hex.Length; i += 2)
                sb.Append(ToChar(Convert.ToByte(hex.Substring(i, 2), 16)));
            return sb.ToString();
        }
    }
}
