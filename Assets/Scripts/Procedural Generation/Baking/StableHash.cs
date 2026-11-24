using System;

namespace ProceduralGeneration.Baking
{
    /// <summary>
    /// 64 bit FNV-1a, stable across sessions and platforms, unlike <see cref="object.GetHashCode"/> of strings or
    /// <see cref="HashCode"/>. Stamps baked sections with the inputs and settings they were made from.
    /// </summary>
    public struct StableHash
    {
        private const ulong Offset = 14695981039346656037UL;
        private const ulong Prime = 1099511628211UL;

        private ulong _value;
        private bool _started;

        public ulong value => _started ? _value : Offset;

        public StableHash Add(byte b)
        {
            if (!_started)
            {
                _value = Offset;
                _started = true;
            }
            _value = (_value ^ b) * Prime;
            return this;
        }

        public StableHash Add(ulong v)
        {
            for (int i = 0; i < 8; i++)
                Add((byte)(v >> (8 * i)));
            return this;
        }

        public StableHash Add(long v) => Add((ulong)v);
        public StableHash Add(int v) => Add((ulong)(uint)v);
        public StableHash Add(bool v) => Add((byte)(v ? 1 : 0));
        public StableHash Add(float v) => Add(BitConverter.SingleToInt32Bits(v));
        public StableHash Add(double v) => Add(BitConverter.DoubleToInt64Bits(v));

        public StableHash Add(string s)
        {
            if (s == null)
                return Add(-1);
            Add(s.Length);
            foreach (char c in s)
                Add((int)c);
            return this;
        }
    }
}
