using System;
using System.Runtime.InteropServices;

namespace UsbClone.Core
{
    public static class Crc32
    {
        private static readonly uint[] Table = BuildTable();

        private static uint[] BuildTable()
        {
            var t = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                t[i] = c;
            }
            return t;
        }

        public static uint Compute(byte[] data, int offset, int count)
        {
            uint crc = 0xFFFFFFFFu;
            for (int i = 0; i < count; i++) crc = Table[(crc ^ data[offset + i]) & 0xFF] ^ (crc >> 8);
            return crc ^ 0xFFFFFFFFu;
        }

        public static unsafe uint Compute(IntPtr data, int count)
        {
            uint crc = 0xFFFFFFFFu;
            byte* p = (byte*)data.ToPointer();
            for (int i = 0; i < count; i++) crc = Table[(crc ^ p[i]) & 0xFF] ^ (crc >> 8);
            return crc ^ 0xFFFFFFFFu;
        }

        public static unsafe bool IsAllZero(IntPtr data, int count)
        {
            byte* p = (byte*)data.ToPointer();
            int i = 0;
            for (; i + 8 <= count; i += 8)
            {
                if (*(ulong*)(p + i) != 0UL) return false;
            }
            for (; i < count; i++) if (p[i] != 0) return false;
            return true;
        }
    }
}
