using System;
using System.Collections.Generic;
using System.Security.Cryptography;

namespace UsbClone.Core
{
    /// <summary>还原后刷新磁盘身份：MBR 磁盘签名、GPT 磁盘/分区 GUID、各卷序列号，避免批量复制后的冲突。</summary>
    public static class IdentityPatcher
    {
        public static List<string> Refresh(IDiskDevice dev)
        {
            var log = new List<string>();
            int ss = dev.SectorSize;

            byte[] sector0 = ReadSector(dev, 0, ss);
            if (sector0.Length >= 512 && sector0[510] == 0x55 && sector0[511] == 0xAA)
            {
                bool gptProtective = sector0[446 + 4] == 0xEE;
                if (gptProtective)
                {
                    if (PatchGpt(dev, log)) { }
                }
                else
                {
                    uint sig = NewUInt32();
                    BitConverter.GetBytes(sig).CopyTo(sector0, 440);
                    WriteSector(dev, 0, sector0);
                    log.Add($"MBR 磁盘签名刷新为 0x{sig:X8}");
                }
            }

            var map = PartitionMap.Read(dev);
            foreach (var p in map.Partitions)
            {
                if (p.Start <= 0 || p.Start >= dev.Length) continue;
                byte[] bs = ReadSector(dev, p.Start, ss);
                var info = BootSectorInfo.Parse(Take(bs, 0, 512));
                if (info == null) continue;
                bool changed = false;
                if (info.FileSystem == "NTFS")
                {
                    ulong serial = NewUInt64();
                    BitConverter.GetBytes(serial).CopyTo(bs, 0x48);
                    changed = true;
                }
                else if (info.FileSystem == "FAT16" || info.FileSystem == "FAT32")
                {
                    uint serial = NewUInt32();
                    BitConverter.GetBytes(serial).CopyTo(bs, 0x43);
                    changed = true;
                }
                else if (info.FileSystem == "exFAT")
                {
                    uint serial = NewUInt32();
                    BitConverter.GetBytes(serial).CopyTo(bs, 0x64);
                    changed = true;
                }
                if (changed)
                {
                    WriteSector(dev, p.Start, bs);
                    log.Add($"分区 @{p.Start / 1024 / 1024}MB 卷序列号已刷新（{info.FileSystem}）");
                }
            }
            return log;
        }

        private static bool PatchGpt(IDiskDevice dev, List<string> log)
        {
            int ss = dev.SectorSize;
            byte[] primary = ReadSector(dev, (long)ss, ss);
            if (primary.Length < 92 || System.Text.Encoding.ASCII.GetString(primary, 0, 8) != "EFI PART") return false;

            int headerSize = BitConverter.ToInt32(primary, 0x0C);
            long backupLba = BitConverter.ToInt64(primary, 0x20);
            long entryLba = BitConverter.ToInt64(primary, 0x48);
            int numEntries = BitConverter.ToInt32(primary, 0x50);
            int entrySize = BitConverter.ToInt32(primary, 0x54);
            if (entrySize < 128 || numEntries <= 0 || numEntries > 256) return false;

            Guid newDiskGuid = NewGuid();
            int entriesBytes = numEntries * entrySize;
            int entriesAlloc = ((entriesBytes + ss - 1) / ss) * ss;

            PatchEntryArray(dev, entryLba * ss, numEntries, entrySize, log);
            byte[] entries = ReadRegion(dev, entryLba * ss, entriesAlloc);
            uint entriesCrc = Crc32.Compute(entries, 0, entriesBytes);

            PatchHeader(primary, newDiskGuid, entriesCrc, headerSize);
            WriteSector(dev, (long)ss, primary);

            // 备份 GPT
            byte[] backup = ReadSector(dev, backupLba * ss, ss);
            if (backup.Length >= 92 && System.Text.Encoding.ASCII.GetString(backup, 0, 8) == "EFI PART")
            {
                long backupEntryLba = BitConverter.ToInt64(backup, 0x48);
                PatchEntryArray(dev, backupEntryLba * ss, numEntries, entrySize, log);
                byte[] bentries = ReadRegion(dev, backupEntryLba * ss, entriesAlloc);
                uint bcrc = Crc32.Compute(bentries, 0, entriesBytes);
                PatchHeader(backup, newDiskGuid, bcrc, headerSize);
                WriteSector(dev, backupLba * ss, backup);
            }

            log.Add($"GPT 磁盘 GUID 刷新为 {newDiskGuid}");
            return true;
        }

        private static void PatchHeader(byte[] header, Guid diskGuid, uint entriesCrc, int headerSize)
        {
            PartitionMap.GptGuidBytes(diskGuid).CopyTo(header, 0x38);
            BitConverter.GetBytes(entriesCrc).CopyTo(header, 0x58);
            BitConverter.GetBytes(0u).CopyTo(header, 0x10);
            uint crc = Crc32.Compute(header, 0, headerSize);
            BitConverter.GetBytes(crc).CopyTo(header, 0x10);
        }

        private static void PatchEntryArray(IDiskDevice dev, long offset, int numEntries, int entrySize, List<string> log)
        {
            int total = numEntries * entrySize;
            int alloc = ((total + dev.SectorSize - 1) / dev.SectorSize) * dev.SectorSize;
            byte[] arr = ReadRegion(dev, offset, alloc);
            int patched = 0;
            for (int i = 0; i < numEntries; i++)
            {
                int o = i * entrySize;
                if (o + 128 > total) break;
                Guid type = PartitionMap.GptGuid(Take(arr, o, 16));
                if (type == Guid.Empty) continue;
                Guid ng = NewGuid();
                PartitionMap.GptGuidBytes(ng).CopyTo(arr, o + 16);
                patched++;
                if (log.Count < 40) log.Add($"GPT 分区 {i + 1} 唯一 GUID 刷新为 {ng}");
            }
            WriteRegion(dev, offset, arr, alloc);
            if (patched > 0 && log.Count < 40) log.Add($"共刷新 {patched} 个 GPT 分区 GUID");
        }

        private static byte[] ReadSector(IDiskDevice dev, long offset, int ss)
        {
            using (var nb = NativeBuffer.Allocate(Math.Max(ss, 4096)))
            {
                dev.Read(offset, nb.Pointer, ss);
                return nb.ToManaged(ss);
            }
        }

        private static void WriteSector(IDiskDevice dev, long offset, byte[] data)
        {
            using (var nb = NativeBuffer.Allocate(Math.Max(dev.SectorSize, 4096)))
            {
                nb.FromManaged(data, dev.SectorSize);
                dev.Write(offset, nb.Pointer, dev.SectorSize);
            }
        }

        private static byte[] ReadRegion(IDiskDevice dev, long offset, int length)
        {
            using (var nb = NativeBuffer.Allocate(length))
            {
                dev.Read(offset, nb.Pointer, length);
                return nb.ToManaged(length);
            }
        }

        private static void WriteRegion(IDiskDevice dev, long offset, byte[] data, int length)
        {
            using (var nb = NativeBuffer.Allocate(length))
            {
                nb.FromManaged(data, length);
                dev.Write(offset, nb.Pointer, length);
            }
        }

        private static byte[] Take(byte[] src, int offset, int count)
        {
            var b = new byte[count];
            Buffer.BlockCopy(src, offset, b, 0, count);
            return b;
        }

        private static uint NewUInt32()
        {
            byte[] b = new byte[4];
            uint v;
            do { RandFill(b); v = BitConverter.ToUInt32(b, 0); } while (v == 0 || v == 0xFFFFFFFF);
            return v;
        }

        private static ulong NewUInt64()
        {
            byte[] b = new byte[8];
            ulong v;
            do { RandFill(b); v = BitConverter.ToUInt64(b, 0); } while (v == 0 || v == ulong.MaxValue);
            return v;
        }

        private static void RandFill(byte[] b) { using (var r = RandomNumberGenerator.Create()) r.GetBytes(b); }

        private static Guid NewGuid()
        {
            Guid g;
            do { g = Guid.NewGuid(); } while (g == Guid.Empty);
            return g;
        }
    }
}

namespace UsbClone.Core
{
    internal static class GuidExt
    {
        public static Guid ToGuid(this byte[] b)
        {
            return PartitionMap.GptGuid(b);
        }
    }
}
