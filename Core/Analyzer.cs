using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace UsbClone.Core
{
    public sealed class GapInfo
    {
        public long Start;
        public long Length;
        public long ScannedBytes;
        public long NonZeroBytes;
        public long SuspiciousBootSectors;
        public bool Truncated;
        public List<long> SuspiciousOffsets = new List<long>();
        public bool HasData => NonZeroBytes > 0 || SuspiciousBootSectors > 0;
    }

    public sealed class DiskAnalysis
    {
        public DiskInfo Disk;
        public List<GapInfo> Gaps = new List<GapInfo>();
        public List<string> Notes = new List<string>();
        public bool DualBoot;
        public bool HasOemHidden;
        public long FullReadBytes;
        public long FastReadBytes;
        public long GapDataBytes;

        public string StyleText => Disk.Map.Style == DiskStyle.Gpt ? "GPT" : Disk.Map.Style == DiskStyle.Mbr ? "MBR" : "RAW";
    }

    /// <summary>大容量块位图（1 块 = 1 MiB），按字批量填充。</summary>
    public sealed class BlockMap
    {
        public long TotalBlocks { get; }
        private readonly ulong[] _words;

        public BlockMap(long totalBlocks)
        {
            TotalBlocks = totalBlocks;
            _words = new ulong[(totalBlocks + 63) / 64];
        }

        public bool Get(long block)
        {
            if (block < 0 || block >= TotalBlocks) return false;
            return (_words[block >> 6] & (1UL << (int)(block & 63))) != 0;
        }

        public void Set(long block)
        {
            if (block < 0 || block >= TotalBlocks) return;
            _words[block >> 6] |= 1UL << (int)(block & 63);
        }

        public void SetRange(long startBlock, long blockCount)
        {
            if (blockCount <= 0) return;
            long end = Math.Min(TotalBlocks, startBlock + blockCount);
            long i = Math.Max(0, startBlock);
            while (i < end)
            {
                if ((i & 63) == 0 && i + 64 <= end) { _words[i >> 6] = ulong.MaxValue; i += 64; }
                else { Set(i); i++; }
            }
        }

        public long CountSet()
        {
            long c = 0;
            foreach (ulong w in _words)
            {
                ulong v = w;
                while (v != 0) { v &= v - 1; c++; }
            }
            return c;
        }
    }

    public sealed class BackupPlan
    {
        public DiskAnalysis Analysis;
        public BlockMap MustRead;
        public bool FastMode;
        public long EstimatedReadBytes;
    }

    public static class Analyzer
    {
        public const int BlockSize = 1024 * 1024;

        public static DiskAnalysis Analyze(DiskInfo disk, IDiskDevice dev, Action<int> progress = null, CancellationToken ct = default)
        {
            var an = new DiskAnalysis { Disk = disk };
            var map = disk.Map;

            // 1. 空隙
            long cursor = 0;
            var sorted = disk.Partitions.OrderBy(p => p.Start).ToList();
            foreach (var p in sorted)
            {
                if (p.Start > cursor + 4096) an.Gaps.Add(new GapInfo { Start = cursor, Length = p.Start - cursor });
                cursor = Math.Max(cursor, p.Start + p.Length);
            }
            if (disk.Size - cursor > 4096) an.Gaps.Add(new GapInfo { Start = cursor, Length = disk.Size - cursor });

            // 2. 深度扫描空隙（找表外数据 / 被抹掉分区表的隐藏引导扇区）
            long scannedTotal = 0, scannedMax = Math.Max(4L * 1024 * 1024 * 1024, 0);
            int idx = 0;
            foreach (var g in an.Gaps)
            {
                ct.ThrowIfCancellationRequested();
                ScanGap(dev, g, scannedMax, ct);
                an.GapDataBytes += g.NonZeroBytes;
                progress?.Invoke(++idx);
            }

            // 3. 双启动判定
            bool legacy = disk.Partitions.Any(p => p.Raw.Bootable && (p.FileSystem == "FAT16" || p.FileSystem == "FAT32" || p.FileSystem == "NTFS" || p.FileSystem == "exFAT"));
            bool uefi = disk.Partitions.Any(p => (p.FileSystem == "FAT16" || p.FileSystem == "FAT32") && p.Length < 4L * 1024 * 1024 * 1024);
            an.DualBoot = legacy && uefi;
            an.HasOemHidden = disk.Partitions.Any(p => p.IsHidden && p.FileSystem.StartsWith("FAT"));

            // 4. 读量估算
            long fast = 0, full = 0;
            foreach (var p in disk.Partitions)
            {
                full += p.Length;
                fast += EstimateFastBytes(p);
            }
            foreach (var g in an.Gaps) { full += g.Length; fast += g.Length; }
            an.FullReadBytes = full;
            an.FastReadBytes = Math.Min(fast, full);

            // 5. 提示
            if (an.Gaps.Any(g => g.HasData))
                an.Notes.Add($"发现 {an.Gaps.Count(g => g.HasData)} 处分区表之外的隐藏数据（共 {FormatSize(an.GapDataBytes)} 已扫描非零内容），备份时会被完整保留。");
            if (disk.Partitions.Any(p => p.IsHidden))
                an.Notes.Add($"发现 {disk.HiddenCount} 个隐藏分区（无盘符或类型伪装），已纳入备份范围。");
            if (map.Style == DiskStyle.Gpt)
            {
                string g = map.DiskGuid.ToString();
                an.Notes.Add($"GPT 磁盘 GUID：{g}。批量还原时会为每支 U 盘重新生成磁盘 GUID 与分区 GUID，避免冲突。");
            }
            else if (map.Style == DiskStyle.Mbr)
            {
                an.Notes.Add($"MBR 磁盘签名：0x{map.DiskSignature:X8}。批量还原时会为每支 U 盘写入全新的磁盘签名与卷序列号。");
            }
            return an;
        }

        private static long EstimateFastBytes(PartitionView p)
        {
            if (p.Volume == null || p.Boot == null) return p.Length;
            if (p.Boot.ClusterSize <= 0) return p.Length;
            try
            {
                long totalClusters;
                byte[] bm = Volumes.TryGetBitmap(p.Volume.VolumePath, p.Length / p.Boot.ClusterSize + 1024, out totalClusters);
                if (bm == null) return p.Length;
                long allocated = 0;
                for (long i = 0; i < totalClusters; i++) if (Volumes.BitmapBit(bm, i)) allocated++;
                long bytes = allocated * (long)p.Boot.ClusterSize;
                if (bytes <= 0 || bytes > p.Length) return p.Length;
                return bytes;
            }
            catch { return p.Length; }
        }

        private static void ScanGap(IDiskDevice dev, GapInfo g, long maxScan, CancellationToken ct)
        {
            using (var pool = new BufferPool(2, BlockSize))
            {
                long pos = g.Start;
                long scanBudget = Math.Min(g.Length, maxScan);
                bool truncated = g.Length > scanBudget;
                if (truncated)
                {
                    // 大空隙：首 2G、尾 2G、以及每 64G 抽样 8M
                    var segs = new List<long[]>();
                    segs.Add(new long[] { g.Start, Math.Min(2L << 30, g.Length) });
                    if (g.Length > 4L << 30) segs.Add(new long[] { g.Start + g.Length - (2L << 30), 2L << 30 });
                    for (long s = 32L << 30; s < g.Length; s += 64L << 30)
                        segs.Add(new long[] { g.Start + s, Math.Min(8L << 20, g.Length - s) });
                    foreach (var seg in segs)
                    {
                        ct.ThrowIfCancellationRequested();
                        ScanSegment(dev, pool, seg[0], seg[1], g, ct);
                    }
                    g.ScannedBytes = 0;
                    g.Truncated = true;
                    return;
                }
                ScanSegment(dev, pool, g.Start, scanBudget, g, ct);
            }
        }

        private static void ScanSegment(IDiskDevice dev, BufferPool pool, long start, long len, GapInfo g, CancellationToken ct)
        {
            int ss = dev.SectorSize;
            long end = start + len;
            for (long pos = start; pos < end; pos += BlockSize)
            {
                ct.ThrowIfCancellationRequested();
                int read = (int)Math.Min(BlockSize, end - pos);
                read = (read / ss) * ss;
                if (read <= 0) break;
                var buf = pool.Rent();
                try
                {
                    dev.Read(pos, buf.Pointer, read);
                    bool nz = !Crc32.IsAllZero(buf.Pointer, read);
                    if (nz) g.NonZeroBytes += read;
                    g.ScannedBytes += read;
                    // 扫描扇区级引导签名
                    byte[] bytes = buf.ToManaged(read);
                    for (int s = 0; s + 512 <= read; s += 512)
                    {
                        if (bytes[s + 510] != 0x55 || bytes[s + 511] != 0xAA) continue;
                        byte[] sec = new byte[512];
                        Buffer.BlockCopy(bytes, s, sec, 0, 512);
                        var bs = BootSectorInfo.Parse(sec);
                        if (bs != null && (bs.FileSystem == "FAT32" || bs.FileSystem == "FAT16" || bs.FileSystem == "NTFS" || bs.FileSystem == "exFAT"))
                        {
                            if (g.SuspiciousBootSectors < 8) g.SuspiciousOffsets.Add(pos + s);
                            g.SuspiciousBootSectors++;
                        }
                    }
                }
                finally { pool.Return(buf); }
            }
        }

        public static BackupPlan BuildPlan(DiskAnalysis an, bool fastMode, CancellationToken ct = default)
        {
            var plan = new BackupPlan { Analysis = an, FastMode = fastMode };
            long blocks = (an.Disk.Size + BlockSize - 1) / BlockSize;
            var bm = new BlockMap(blocks);
            long estimate = 0;

            foreach (var p in an.Disk.Partitions)
            {
                ct.ThrowIfCancellationRequested();
                bool usedBitmap = false;
                if (fastMode && p.Volume != null && p.Boot != null && p.Boot.ClusterSize > 0)
                {
                    try
                    {
                        long totalClusters;
                        byte[] bitmap = Volumes.TryGetBitmap(p.Volume.VolumePath, p.Length / p.Boot.ClusterSize + 1024, out totalClusters);
                        if (bitmap != null && totalClusters > 0)
                        {
                            long clusterBytes = p.Boot.ClusterSize;
                            long maxClusters = (p.Length + clusterBytes - 1) / clusterBytes;
                            long allocated = 0;
                            for (long byteIdx = 0; byteIdx < bitmap.Length; byteIdx++)
                            {
                                byte b = bitmap[byteIdx];
                                if (b == 0) continue;
                                for (int bit = 0; bit < 8; bit++)
                                {
                                    if ((b & (1 << bit)) == 0) continue;
                                    long cluster = byteIdx * 8 + bit;
                                    if (cluster >= maxClusters) break;
                                    long off = p.Start + cluster * clusterBytes;
                                    long blk = off / BlockSize;
                                    bm.Set(blk);
                                    allocated++;
                                }
                            }
                            // 分区首尾元数据块保底
                            bm.Set(p.Start / BlockSize);
                            bm.Set((p.Start + p.Length - 1) / BlockSize);
                            long bytes = allocated * clusterBytes + BlockSize * 2;
                            estimate += Math.Min(bytes, p.Length);
                            usedBitmap = true;
                        }
                    }
                    catch { usedBitmap = false; }
                }
                if (!usedBitmap)
                {
                    bm.SetRange(p.Start / BlockSize, (p.Length + BlockSize - 1) / BlockSize);
                    estimate += p.Length;
                }
            }
            foreach (var g in an.Gaps)
            {
                bm.SetRange(g.Start / BlockSize, (g.Length + BlockSize - 1) / BlockSize);
                estimate += g.Length;
            }
            plan.MustRead = bm;
            plan.EstimatedReadBytes = estimate;
            return plan;
        }

        public static string FormatSize(long bytes)
        {
            if (bytes >= 1024L * 1024 * 1024) return $"{(bytes / 1024.0 / 1024 / 1024):N2} GB";
            if (bytes >= 1024L * 1024) return $"{(bytes / 1024.0 / 1024):N2} MB";
            if (bytes >= 1024) return $"{(bytes / 1024.0):N1} KB";
            return bytes + " B";
        }
    }
}
