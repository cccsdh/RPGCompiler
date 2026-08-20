using System;

namespace RPGCompiler.Core
{
    // Runtime helpers for classical RPG array/vector opcodes (MOVEA, and any future array ops).
    public static class ArrayHelpers
    {
        public static void MoveArray<T>(T[] source, T[] dest, int destStart = 0)
        {
            var n = Math.Min(source.Length, dest.Length - destStart);
            for (int i = 0; i < n; i++)
            {
                dest[destStart + i] = source[i];
            }
        }

        // Backs LOKUP: an exact-match search only (no nearest-higher/lower support, which
        // the classical opcode derives from an already-sorted array via High/Low indicators).
        public static int Lookup<T>(T[] array, T value)
        {
            for (int i = 0; i < array.Length; i++)
            {
                if (Equals(array[i], value)) return i;
            }
            return -1;
        }
    }
}
