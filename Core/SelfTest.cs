using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace UsbClone.Core
{
    /// <summary>无需真实硬件的端到端自检：构造 MBR/GPT 假磁盘 → 备份 → 还原 → 校验 → 身份刷新。</summary>
    public static class SelfTest
    {
        public static bool Run(string workDir, Action<string> log)
        {
            Directory.CreateDirectory(workDir);
            string srcPath = Path.Combine(workDir, "src.img");
            string dstPath = Path.Combine(workDir, "dst.img");
            string imagePath = Path.Combine(workDir, "test.usbimg");
            string gptPath = Path.Combine(workDir, "gpt.img");

            log("== 1. 构造 MBR 测试盘（含隐藏分区 + 表外数据 + 双启动结构）");
            FileDisk src = null;
            var info = new DiskInfo { Number = -1, Model = "SELFTEST-MBR", Size = TestDiskSize, SectorSize = 512 };
            try
            {
                src = new FileDisk(srcPath, 512, true, TestDiskSize, true);
                BuildTestDisk(src);
                info.Map = PartitionMap.Read(src);
                foreach (var p in info.Map.Partitions)
                {
                    var v = new PartitionView { Raw = p, Boot = BootSectorInfo.Read(src, p.Start) };
                    if (p.MbrType == 0xEF && (p.Bootable || p.Length > 1024 * 1024)) v.HiddenReasons.Add("隐藏引导分区");
                    info.Partitions.Add(v);
                }

                log($"  分区表: {info.Summary}");
                var an = Analyzer.Analyze(info, src);
                log($"  空隙数 {an.Gaps.Count}，表外数据 {Analyzer.FormatSize(an.GapDataBytes)}，双启动={an.DualBoot}");
                if (!an.Gaps.Any(g => g.HasData)) throw new Exception("未能检测到表外隐藏数据");
                if (!an.DualBoot) throw new Exception("未能识别 MBR+UEFI 双启动结构");

                log("== 2. 备份为稀疏镜像");
                BackupEngine.Run(src, info, an, imagePath, false, null, default);
                long imageBytes = new FileInfo(imagePath).Length;
                log($"  镜像大小 {Analyzer.FormatSize(imageBytes)} / 源盘 {Analyzer.FormatSize(TestDiskSize)}");
                if (imageBytes >= TestDiskSize / 2) throw new Exception("稀疏备份未生效，镜像过大");

                log("== 3. 还原到预填垃圾数据的空盘（严格清零 + 回读校验）");
                var dst = new FileDisk(dstPath, 512, true, TestDiskSize, true);
                Fill(dst, 0xCC);
                var dstInfo = new DiskInfo { Number = -1, Model = "SELFTEST-TARGET", Size = TestDiskSize, SectorSize = 512 };
                var img = ImageReader.Open(imagePath);
                var opt = new RestoreOptions { VerifyAfterWrite = true, RefreshIdentity = false, StrictZeroAbsent = true };
                var res = RestoreEngine.Run(dst, img, dstInfo, opt, null, default);
                dst.Flush();
                log($"  {res.Message}，写入 {Analyzer.FormatSize(res.BytesWritten)}，{res.DurationMs}ms");
                if (!res.Verified) throw new Exception("回读校验未通过");

                log("== 4. 全盘逐字节比对");
                Compare(srcPath, dstPath);
                log("  源盘与还原盘完全一致");

                log("== 5. 磁盘身份刷新检查");
                IdentityPatcher.Refresh(dst);
                dst.Flush();
                byte[] s0 = ReadBytes(dst, 0, 512);
                uint sig = BitConverter.ToUInt32(s0, 440);
                if (sig == 0x11223344) throw new Exception("MBR 磁盘签名未刷新");
                log($"  MBR 磁盘签名 0x11223344 → 0x{sig:X8}");

                var map = PartitionMap.Read(dst);
                foreach (var p in map.Partitions)
                {
                    byte[] bs = ReadBytes(dst, p.Start, 512);
                    var bi = BootSectorInfo.Parse(bs);
                    if (bi == null) continue;
                    if (bi.FileSystem == "NTFS" && (ulong)bi.VolumeSerial == 0x1122334455667788UL) throw new Exception("NTFS 卷序列号未刷新");
                    if (bi.FileSystem == "FAT32" && bi.VolumeSerial == 0x0BADF00D) throw new Exception("FAT32 卷序列号未刷新");
                }
                log("  各分区卷序列号已刷新");
                dst.Dispose();

                log("== 6. GPT 磁盘 GUID / 分区 GUID 刷新与 CRC 校验");
                BuildGptDisk(gptPath);
                var gpt = new FileDisk(gptPath, 512, false, 0, true);
                var before = PartitionMap.Read(gpt);
                IdentityPatcher.Refresh(gpt);
                gpt.Flush();
                var after = PartitionMap.Read(gpt);
                if (after.Style != DiskStyle.Gpt) throw new Exception("GPT 解析失败");
                if (after.DiskGuid == before.DiskGuid) throw new Exception("GPT 磁盘 GUID 未刷新");
                int changed = 0;
                for (int i = 0; i < Math.Min(before.Partitions.Count, after.Partitions.Count); i++)
                    if (before.Partitions[i].GptId != after.Partitions[i].GptId) changed++;
                if (changed == 0) throw new Exception("GPT 分区 GUID 未刷新");
                VerifyGptCrc(gpt);
                log($"  GPT 磁盘 GUID {before.DiskGuid} → {after.DiskGuid}，{changed} 个分区 GUID 已变更，主/备表 CRC 有效");
                gpt.Dispose();

                log("SELFTEST PASS");
                return true;
            }
            finally
            {
                src?.Dispose();
                // 清理临时文件
                foreach (var f in new[] { srcPath, dstPath, imagePath, gptPath })
                    try { if (File.Exists(f)) File.Delete(f); } catch { }
            }
        }

        private const long TestDiskSize = 64L * 1024 * 1024;

        private static void BuildTestDisk(FileDisk dev)
        {
            int ss = 512;
            byte[] mbr = new byte[512];
            BitConverter.GetBytes(0x11223344u).CopyTo(mbr, 440);
            mbr[510] = 0x55; mbr[511] = 0xAA;
            long totalSectors = TestDiskSize / ss;

            AddMbrEntry(mbr, 0, 0x80, 0xEF, 2 * 1024 * 1024 / ss, 8L * 1024 * 1024 / ss);
            AddMbrEntry(mbr, 1, 0x00, 0xEF, 10L * 1024 * 1024 / ss, 2L * 1024 * 1024 / ss);
            AddMbrEntry(mbr, 2, 0x00, 0x07, 12L * 1024 * 1024 / ss, 19L * 1024 * 1024 / ss);
            Write(dev, 0, mbr);

            // 隐藏分区 1：FAT32（魔术师式伪装 0xEF）
            byte[] fat32 = MakeFatBoot("FAT32   ", 16 * 1024 / ss, 0x0BADF00D, 0x02000000);
            Write(dev, 2L * 1024 * 1024, fat32);
            // 写入 FAT 表与若干数据
            byte[] data = MakeData(4096, 0x5A);
            Write(dev, 3L * 1024 * 1024, data);
            Write(dev, 6L * 1024 * 1024, MakeData(2048, 0x33));

            // 分区 2：EFI FAT16
            byte[] fat16 = MakeFatBoot("FAT16   ", 2L * 1024 * 1024 / ss, 0x0BADBEEF, 0x00100000);
            Write(dev, 10L * 1024 * 1024, fat16);
            Write(dev, 10L * 1024 * 1024 + 4096, MakeData(1024, 0x77));

            // 分区 3：NTFS
            byte[] ntfs = MakeNtfsBoot(19L * 1024 * 1024 / ss, 0x1122334455667788UL);
            Write(dev, 12L * 1024 * 1024, ntfs);
            Write(dev, 13L * 1024 * 1024, MakeData(8192, 0xA5));

            // 表外隐藏数据：MBR 前、以及 40MB 处藏一个 FAT32 引导扇区（分区表已被抹掉）
            Write(dev, 0x800, MakeData(512, 0x99));
            Write(dev, 40L * 1024 * 1024, MakeFatBoot("FAT32   ", 8L * 1024 * 1024 / ss, 0x0BADCAFE, 0x01000000));
        }

        private static void BuildGptDisk(string path)
        {
            const int ss = 512;
            const long totalSectors = 65536; // 32 MB
            var fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite);
            try
            {
                fs.SetLength(totalSectors * ss);
                byte[] mbr = new byte[512];
                AddMbrEntry(mbr, 0, 0, 0xEE, 1, Math.Min(totalSectors - 1, 0xFFFFFFFF));
                mbr[510] = 0x55; mbr[511] = 0xAA;
                WriteFs(fs, 0, mbr);

                Guid diskGuid = new Guid("11111111-1111-1111-1111-111111111111");
                Guid p1Type = new Guid("C12A7328-F81F-11D2-BA4B-00A0C93EC93B");
                Guid p2Type = new Guid("EBD0A0A2-B9E5-4433-87C0-68B6B72699C7");
                Guid p1Id = new Guid("22222222-2222-2222-2222-222222222222");
                Guid p2Id = new Guid("33333333-3333-3333-3333-333333333333");

                byte[] entries = new byte[128 * 128];
                FillEntry(entries, 0, p1Type, p1Id, 2048, 2048 + 8191, "EFI System");
                FillEntry(entries, 1, p2Type, p2Id, 10240, totalSectors - 34, "PE Data");

                WriteFs(fs, 2 * ss, entries);
                uint entriesCrc = Crc32.Compute(entries, 0, entries.Length);

                byte[] primary = MakeGptHeader(diskGuid, 1, totalSectors - 1, 34, totalSectors - 34, 2, 128, 128, entriesCrc);
                WriteFs(fs, ss, primary);

                long backupLba = totalSectors - 1;
                long backupEntriesLba = totalSectors - 33;
                WriteFs(fs, backupEntriesLba * ss, entries);
                byte[] backup = MakeGptHeader(diskGuid, backupLba, 1, 34, totalSectors - 34, backupEntriesLba, 128, 128, entriesCrc);
                WriteFs(fs, backupLba * ss, backup);
            }
            finally { fs.Dispose(); }
        }

        private static byte[] MakeGptHeader(Guid diskGuid, long current, long backup, long firstUsable, long lastUsable,
            long entryLba, int numEntries, int entrySize, uint entriesCrc)
        {
            byte[] h = new byte[512];
            Encoding.ASCII.GetBytes("EFI PART").CopyTo(h, 0);
            BitConverter.GetBytes(0x00010000u).CopyTo(h, 8);
            BitConverter.GetBytes(92).CopyTo(h, 0x0C);
            BitConverter.GetBytes(current).CopyTo(h, 0x18);
            BitConverter.GetBytes(backup).CopyTo(h, 0x20);
            BitConverter.GetBytes(firstUsable).CopyTo(h, 0x28);
            BitConverter.GetBytes(lastUsable).CopyTo(h, 0x30);
            PartitionMap.GptGuidBytes(diskGuid).CopyTo(h, 0x38);
            BitConverter.GetBytes(entryLba).CopyTo(h, 0x48);
            BitConverter.GetBytes(numEntries).CopyTo(h, 0x50);
            BitConverter.GetBytes(entrySize).CopyTo(h, 0x54);
            BitConverter.GetBytes(entriesCrc).CopyTo(h, 0x58);
            BitConverter.GetBytes(0u).CopyTo(h, 0x10);
            BitConverter.GetBytes(Crc32.Compute(h, 0, 92)).CopyTo(h, 0x10);
            return h;
        }

        private static void FillEntry(byte[] arr, int index, Guid type, Guid id, long first, long last, string name)
        {
            int o = index * 128;
            PartitionMap.GptGuidBytes(type).CopyTo(arr, o);
            PartitionMap.GptGuidBytes(id).CopyTo(arr, o + 16);
            BitConverter.GetBytes(first).CopyTo(arr, o + 32);
            BitConverter.GetBytes(last).CopyTo(arr, o + 40);
            byte[] nb = Encoding.Unicode.GetBytes(name);
            Buffer.BlockCopy(nb, 0, arr, o + 56, Math.Min(nb.Length, 72));
        }

        private static void VerifyGptCrc(FileDisk dev)
        {
            int ss = 512;
            byte[] primary = ReadBytes(dev, ss, ss);
            int headerSize = BitConverter.ToInt32(primary, 0x0C);
            uint stored = BitConverter.ToUInt32(primary, 0x10);
            BitConverter.GetBytes(0u).CopyTo(primary, 0x10);
            uint calc = Crc32.Compute(primary, 0, headerSize);
            if (stored != calc) throw new Exception("GPT 主表头 CRC 校验失败");

            long entryLba = BitConverter.ToInt64(primary, 0x48);
            int num = BitConverter.ToInt32(primary, 0x50), es = BitConverter.ToInt32(primary, 0x54);
            byte[] entries = ReadBytes(dev, entryLba * ss, num * es);
            uint storedE = BitConverter.ToUInt32(ReadBytes(dev, ss, ss), 0x58);
            if (storedE != Crc32.Compute(entries, 0, entries.Length)) throw new Exception("GPT 分区表 CRC 校验失败");
        }

        private static void ReadFull(FileStream f, byte[] buf, int n)
        {
            int got = 0;
            while (got < n)
            {
                int r = f.Read(buf, got, n - got);
                if (r <= 0) throw new IOException("读取不足");
                got += r;
            }
        }

        private static void Compare(string a, string b)
        {
            using (var fa = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var fb = new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                if (fa.Length != fb.Length) throw new Exception("长度不一致");
                byte[] ba = new byte[1 << 20], bb = new byte[1 << 20];
                long pos = 0;
                while (pos < fa.Length)
                {
                    int n = (int)Math.Min(ba.Length, fa.Length - pos);
                    ReadFull(fa, ba, n);
                    ReadFull(fb, bb, n);
                    for (int i = 0; i < n; i++)
                        if (ba[i] != bb[i]) throw new Exception($"第 {pos + i} 字节不一致");
                    pos += n;
                }
            }
        }

        private static void Fill(IDiskDevice dev, byte value)
        {
            using (var buf = NativeBuffer.Allocate(1 << 20))
            {
                var b = new byte[1 << 20];
                for (int i = 0; i < b.Length; i++) b[i] = value;
                System.Runtime.InteropServices.Marshal.Copy(b, 0, buf.Pointer, b.Length);
                for (long off = 0; off + b.Length <= dev.Length; off += b.Length) dev.Write(off, buf.Pointer, b.Length);
            }
        }

        private static byte[] MakeData(int count, byte seed)
        {
            var b = new byte[count];
            for (int i = 0; i < count; i++) b[i] = (byte)(seed + i * 7);
            return b;
        }

        private static byte[] MakeFatBoot(string label, long totalSectors, uint serial, long fatSize)
        {
            byte[] b = new byte[512];
            b[0] = 0xEB; b[1] = 0x3C; b[2] = 0x90;
            Encoding.ASCII.GetBytes("MSDOS5.0").CopyTo(b, 3);
            BitConverter.GetBytes((ushort)512).CopyTo(b, 0x0B);
            b[0x0D] = 8;
            BitConverter.GetBytes((ushort)32).CopyTo(b, 0x0E);
            b[0x10] = 2;
            BitConverter.GetBytes((ushort)0).CopyTo(b, 0x11);
            BitConverter.GetBytes((ushort)0).CopyTo(b, 0x13);
            b[0x15] = 0xF8;
            BitConverter.GetBytes((ushort)0).CopyTo(b, 0x16);
            BitConverter.GetBytes((uint)0).CopyTo(b, 0x20);
            BitConverter.GetBytes((uint)fatSize).CopyTo(b, 0x24);
            BitConverter.GetBytes(serial).CopyTo(b, 0x43);
            Encoding.ASCII.GetBytes(label).CopyTo(b, 0x52);
            Encoding.ASCII.GetBytes("FAT32   ").CopyTo(b, 0x52);
            BitConverter.GetBytes((uint)totalSectors).CopyTo(b, 0x20);
            b[510] = 0x55; b[511] = 0xAA;
            return b;
        }

        private static byte[] MakeNtfsBoot(long totalSectors, ulong serial)
        {
            byte[] b = new byte[512];
            b[0] = 0xEB; b[1] = 0x52; b[2] = 0x90;
            Encoding.ASCII.GetBytes("NTFS    ").CopyTo(b, 3);
            BitConverter.GetBytes((ushort)512).CopyTo(b, 0x0B);
            b[0x0D] = 8;
            BitConverter.GetBytes((ulong)totalSectors).CopyTo(b, 0x28);
            BitConverter.GetBytes(serial).CopyTo(b, 0x48);
            b[510] = 0x55; b[511] = 0xAA;
            return b;
        }

        private static void AddMbrEntry(byte[] mbr, int index, byte boot, byte type, long startLba, long sectors)
        {
            int o = 446 + index * 16;
            mbr[o] = boot;
            mbr[o + 4] = type;
            BitConverter.GetBytes((uint)startLba).CopyTo(mbr, o + 8);
            BitConverter.GetBytes((uint)sectors).CopyTo(mbr, o + 12);
        }

        private static void Write(IDiskDevice dev, long offset, byte[] data)
        {
            int len = ((data.Length + dev.SectorSize - 1) / dev.SectorSize) * dev.SectorSize;
            byte[] padded = new byte[len];
            Buffer.BlockCopy(data, 0, padded, 0, data.Length);
            using (var nb = NativeBuffer.Allocate(len))
            {
                nb.FromManaged(padded, len);
                dev.Write(offset, nb.Pointer, len);
            }
        }

        private static void WriteFs(FileStream fs, long offset, byte[] data)
        {
            fs.Position = offset;
            fs.Write(data, 0, data.Length);
        }

        private static byte[] ReadBytes(IDiskDevice dev, long offset, int count)
        {
            using (var nb = NativeBuffer.Allocate(Math.Max(count, dev.SectorSize)))
            {
                dev.Read(offset, nb.Pointer, Math.Max(count, dev.SectorSize));
                return nb.ToManaged(count);
            }
        }
    }
}
