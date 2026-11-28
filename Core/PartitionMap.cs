using System;
using System.Collections.Generic;
using System.Text;

namespace UsbClone.Core
{
    public enum DiskStyle { Raw = 0, Mbr = 1, Gpt = 2 }

    public sealed class RawPartition
    {
        public long Start;
        public long Length;
        public byte MbrType;
        public Guid GptType;
        public Guid GptId;
        public string Name = "";
        public bool Bootable;
        public bool IsLogical;
        public bool FromGpt;
        public long End => Start + Length;
        public string TypeText => FromGpt
            ? (PartitionTypes.GptName(GptType) ?? GptType.ToString())
            : PartitionTypes.MbrName(MbrType);
    }

    public sealed class PartitionMap
    {
        public DiskStyle Style = DiskStyle.Raw;
        public uint DiskSignature;
        public Guid DiskGuid;
        public List<RawPartition> Partitions = new List<RawPartition>();

        public static PartitionMap Read(IDiskDevice dev)
        {
            var map = new PartitionMap();
            int ss = dev.SectorSize;
            int readLen = 1024 * 1024;
            if (dev.Length < readLen) readLen = (int)(dev.Length / ss) * ss;
            if (readLen <= 0) return map;

            using (var buf = NativeBuffer.Allocate(readLen))
            {
                dev.Read(0, buf.Pointer, readLen);
                byte[] head = buf.ToManaged(Math.Min(readLen, 34 * ss));

                bool mbrValid = head.Length >= 512 && BitConverter.ToUInt16(head, 510) == 0xAA55;
                if (!mbrValid) return map;

                bool protective = false;
                for (int i = 0; i < 4; i++)
                {
                    byte t = head[446 + i * 16 + 4];
                    if (t == 0xEE) protective = true;
                }

                if (protective)
                {
                    ParseGpt(dev, buf, map);
                }
                if (map.Style != DiskStyle.Gpt)
                {
                    map.Style = DiskStyle.Mbr;
                    map.DiskSignature = BitConverter.ToUInt32(head, 440);
                    ParseMbr(head, map);
                    ParseExtended(dev, head, map);
                }
            }
            return map;
        }

        private static void ParseMbr(byte[] head, PartitionMap map)
        {
            for (int i = 0; i < 4; i++)
            {
                int o = 446 + i * 16;
                byte type = head[o + 4];
                long start = BitConverter.ToUInt32(head, o + 8) * 512L;
                long len = BitConverter.ToUInt32(head, o + 12) * 512L;
                if (len <= 0 || type == 0) continue;
                if (type == 0xEE) continue;
                map.Partitions.Add(new RawPartition
                {
                    Start = start, Length = len, MbrType = type,
                    Bootable = head[o] == 0x80, IsLogical = false
                });
            }
        }

        private static void ParseExtended(IDiskDevice dev, byte[] head, PartitionMap map)
        {
            for (int i = 0; i < 4; i++)
            {
                int o = 446 + i * 16;
                byte type = head[o + 4];
                if (type != 0x05 && type != 0x0F && type != 0x85) continue;
                long extBase = BitConverter.ToUInt32(head, o + 8) * 512L;
                long ebr = extBase;
                for (int guard = 0; guard < 64 && ebr > 0; guard++)
                {
                    byte[] sec = new byte[512];
                    using (var nb = NativeBuffer.Allocate(512))
                    {
                        dev.Read(ebr, nb.Pointer, 512);
                        sec = nb.ToManaged(512);
                    }
                    if (BitConverter.ToUInt16(sec, 510) != 0xAA55) break;
                    int e0 = 446;
                    byte t0 = sec[e0 + 4];
                    long s0 = BitConverter.ToUInt32(sec, e0 + 8) * 512L;
                    long l0 = BitConverter.ToUInt32(sec, e0 + 12) * 512L;
                    if (l0 > 0 && t0 != 0x05 && t0 != 0x0F && t0 != 0x85)
                        map.Partitions.Add(new RawPartition { Start = ebr + s0, Length = l0, MbrType = t0, IsLogical = true });
                    int e1 = 446 + 16;
                    long next = BitConverter.ToUInt32(sec, e1 + 8) * 512L;
                    if (next <= 0) break;
                    ebr = extBase + next;
                }
            }
        }

        private static void ParseGpt(IDiskDevice dev, NativeBuffer buf, PartitionMap map)
        {
            int ss = dev.SectorSize;
            byte[] head = buf.ToManaged(4096);
            int off = ss;
            if (head.Length < off + 92) return;
            if (Encoding.ASCII.GetString(head, off, 8) != "EFI PART") return;

            long entryLba = BitConverter.ToInt64(head, off + 0x48);
            int numEntries = BitConverter.ToInt32(head, off + 0x50);
            int entrySize = BitConverter.ToInt32(head, off + 0x54);
            if (entrySize < 128 || entrySize > 1024 || numEntries <= 0 || numEntries > 256) return;

            map.Style = DiskStyle.Gpt;
            byte[] guidBytes = new byte[16];
            Buffer.BlockCopy(head, off + 0x38, guidBytes, 0, 16);
            map.DiskGuid = GptGuid(guidBytes);

            long total = (long)numEntries * entrySize;
            long need = entryLba * ss + total;
            int readLen = (int)Math.Min(need, 8L * 1024 * 1024);
            readLen = Math.Max(readLen, 4096);
            using (var eb = NativeBuffer.Allocate(readLen))
            {
                dev.Read(0, eb.Pointer, readLen);
                byte[] entries = eb.ToManaged(readLen);
                int baseOff = (int)(entryLba * ss);
                for (int i = 0; i < numEntries; i++)
                {
                    int o = baseOff + i * entrySize;
                    if (o + 128 > entries.Length) break;
                    byte[] tg = new byte[16], ug = new byte[16];
                    Buffer.BlockCopy(entries, o, tg, 0, 16);
                    Buffer.BlockCopy(entries, o + 16, ug, 0, 16);
                    Guid type = GptGuid(tg);
                    if (type == Guid.Empty) continue;
                    long first = BitConverter.ToInt64(entries, o + 32);
                    long last = BitConverter.ToInt64(entries, o + 40);
                    var sb = new StringBuilder();
                    for (int c = 0; c < 36; c++)
                    {
                        char ch = (char)BitConverter.ToUInt16(entries, o + 56 + c * 2);
                        if (ch == '\0') break;
                        sb.Append(ch);
                    }
                    map.Partitions.Add(new RawPartition
                    {
                        Start = first * ss, Length = (last - first + 1) * ss,
                        GptType = type, GptId = GptGuid(ug), Name = sb.ToString(), FromGpt = true
                    });
                }
            }
        }

        public static Guid GptGuid(byte[] b)
        {
            return new Guid(b[0] | (b[1] << 8) | (b[2] << 16) | (b[3] << 24),
                (short)(b[4] | (b[5] << 8)), (short)(b[6] | (b[7] << 8)),
                b[8], b[9], b[10], b[11], b[12], b[13], b[14], b[15]);
        }

        public static byte[] GptGuidBytes(Guid g)
        {
            byte[] b = new byte[16];
            byte[] gb = g.ToByteArray();
            b[0] = gb[3]; b[1] = gb[2]; b[2] = gb[1]; b[3] = gb[0];
            b[4] = gb[5]; b[5] = gb[4];
            b[6] = gb[7]; b[7] = gb[6];
            for (int i = 8; i < 16; i++) b[i] = gb[i];
            return b;
        }
    }

    public static class PartitionTypes
    {
        public static string MbrName(byte t)
        {
            switch (t)
            {
                case 0x00: return "空";
                case 0x01: return "FAT12";
                case 0x04: return "FAT16 <32M";
                case 0x05: return "扩展分区";
                case 0x06: return "FAT16";
                case 0x07: return "NTFS/exFAT/HPFS";
                case 0x0B: return "FAT32";
                case 0x0C: return "FAT32 LBA";
                case 0x0E: return "FAT16 LBA";
                case 0x0F: return "扩展分区 LBA";
                case 0x11: return "隐藏 FAT12";
                case 0x12: return "隐藏 OEM/配置";
                case 0x14: return "隐藏 FAT16 <32M";
                case 0x16: return "隐藏 FAT16";
                case 0x17: return "隐藏 NTFS";
                case 0x1B: return "隐藏 FAT32";
                case 0x1C: return "隐藏 FAT32 LBA";
                case 0x1E: return "隐藏 FAT16 LBA";
                case 0x27: return "WinRE";
                case 0x7F: return "自定义";
                case 0x82: return "Linux Swap";
                case 0x83: return "Linux";
                case 0x84: return "隐藏 OS/2";
                case 0x8E: return "Linux LVM";
                case 0xA5: return "FreeBSD";
                case 0xAF: return "HFS+";
                case 0xEE: return "GPT 保护分区";
                case 0xEF: return "EFI 系统分区";
                case 0xED: return "隐藏 EFI/自定义";
                default: return $"0x{t:X2}";
            }
        }

        public static string GptName(Guid g)
        {
            if (g == Guid.Parse("C12A7328-F81F-11D2-BA4B-00A0C93EC93B")) return "EFI 系统分区";
            if (g == Guid.Parse("EBD0A0A2-B9E5-4433-87C0-68B6B72699C7")) return "基本数据分区";
            if (g == Guid.Parse("E3C9E316-0B5C-4DB8-817D-F92DF00215AE")) return "MSR 保留";
            if (g == Guid.Parse("DE94BBA4-06D1-4D40-A16A-BFD50179D6AC")) return "Windows 恢复分区";
            if (g == Guid.Parse("21686148-6449-6E6F-744E-656564454649")) return "BIOS 引导分区";
            return null;
        }
    }
}
