using System;
using System.Collections.Generic;

namespace RPGCompiler.Core
{
    // A single in-memory, optionally-keyed "file" backing the classical file I/O opcodes
    // (CHAIN/READ/READP/READE/SETLL/DELET/CLOSE). There is no external file system or
    // database behind this - records are seeded at runtime via FileHelpers.Seed.
    public class RpgFile
    {
        public string? KeyField;
        public List<Dictionary<string, object?>> Records { get; } = new();
        public int Cursor = -1; // -1 = positioned before the first record
        public bool Closed;
    }

    public static class FileHelpers
    {
        private static readonly Dictionary<string, RpgFile> Files = new(StringComparer.OrdinalIgnoreCase);

        private static RpgFile GetOrCreate(string name)
        {
            if (!Files.TryGetValue(name, out var f))
            {
                f = new RpgFile();
                Files[name] = f;
            }
            return f;
        }

        public static void DeclareFile(string name, string? keyField)
        {
            var f = GetOrCreate(name);
            f.KeyField = keyField;
        }

        // Seeds (replacing) a file's records - the only way records get into an RpgFile,
        // since this compiler has no external file/database-backed input for classical files.
        public static void Seed(string name, IEnumerable<Dictionary<string, object?>> records)
        {
            var f = GetOrCreate(name);
            f.Records.Clear();
            f.Records.AddRange(records);
            f.Cursor = -1;
        }

        // Appends a single record - backs WRITE and EXCPT (which write a computed record
        // rather than reposition/read an existing one).
        public static void Append(string name, Dictionary<string, object?> record)
        {
            GetOrCreate(name).Records.Add(record);
        }

        public static (Dictionary<string, object?>? record, bool eof) Read(string name)
        {
            var f = GetOrCreate(name);
            f.Cursor++;
            if (f.Cursor >= f.Records.Count)
            {
                f.Cursor = f.Records.Count;
                return (null, true);
            }
            return (f.Records[f.Cursor], false);
        }

        public static (Dictionary<string, object?>? record, bool eof) ReadPrevious(string name)
        {
            var f = GetOrCreate(name);
            if (f.Cursor <= 0)
            {
                f.Cursor = -1;
                return (null, true);
            }
            f.Cursor--;
            return (f.Records[f.Cursor], false);
        }

        public static (Dictionary<string, object?>? record, bool found) Chain(string name, object? key)
        {
            var f = GetOrCreate(name);
            for (int i = 0; i < f.Records.Count; i++)
            {
                if (f.KeyField != null && f.Records[i].TryGetValue(f.KeyField, out var v) && Equals(v?.ToString(), key?.ToString()))
                {
                    f.Cursor = i;
                    return (f.Records[i], true);
                }
            }
            return (null, false);
        }

        // Reads the next sequential record and reports whether its key matches; if it
        // doesn't match, the cursor is left in place so a later READE call still sees it.
        public static (Dictionary<string, object?>? record, bool matched) ReadEqualKey(string name, object? key)
        {
            var f = GetOrCreate(name);
            var nextPos = f.Cursor + 1;
            if (nextPos >= f.Records.Count) return (null, false);
            var rec = f.Records[nextPos];
            if (f.KeyField != null && rec.TryGetValue(f.KeyField, out var v) && Equals(v?.ToString(), key?.ToString()))
            {
                f.Cursor = nextPos;
                return (rec, true);
            }
            return (null, false);
        }

        // Positions the cursor just before the first record whose key is >= the given value.
        public static void SetLowerLimit(string name, object? key)
        {
            var f = GetOrCreate(name);
            var pos = f.Records.Count - 1;
            for (int i = 0; i < f.Records.Count; i++)
            {
                if (f.KeyField != null && f.Records[i].TryGetValue(f.KeyField, out var v) &&
                    string.CompareOrdinal(v?.ToString(), key?.ToString()) >= 0)
                {
                    pos = i - 1;
                    break;
                }
            }
            f.Cursor = pos;
        }

        public static bool Delete(string name)
        {
            var f = GetOrCreate(name);
            if (f.Cursor < 0 || f.Cursor >= f.Records.Count) return false;
            f.Records.RemoveAt(f.Cursor);
            f.Cursor--;
            return true;
        }

        public static void Close(string name)
        {
            GetOrCreate(name).Closed = true;
        }
    }
}
