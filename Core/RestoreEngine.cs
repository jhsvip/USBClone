using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace UsbClone.Core
{
    public sealed class RestoreOptions
    {
        public bool VerifyAfterWrite;
        public bool RefreshIdentity = true;
        public bool StrictZeroAbsent;
    }

    public sealed class RestoreProgress
    {
        public long BytesWritten;
        public long TotalBytes;
        public double BytesPerSecond;
        public string Phase = "准备";
        public int Percent => TotalBytes <= 0 ? 0 : (int)Math.Min(100, BytesWritten * 100 / TotalBytes);
    }

    public sealed class RestoreResult
    {
        public bool Success;
        public string Message = "";
        public List<string> Log = new List<string>();
        public long BytesWritten;
        public long DurationMs;
        public bool Verified;
    }

    public static class RestoreEngine
    {
        public static RestoreResult Run(IDiskDevice dev, ImageReader img, DiskInfo target, RestoreOptions opt,
            IProgress<RestoreProgress> progress, CancellationToken ct)
        {
            var result = new RestoreResult();
            var sw = Stopwatch.StartNew();
            if (target.IsSystemDisk) throw new IOException("拒绝写入系统盘：" + target.Model);
            if (img.Header.SectorSize != dev.SectorSize)
                throw new IOException($"扇区大小不一致：镜像 {img.Header.SectorSize}B，目标 {dev.SectorSize}B");
            if (dev.Length < img.Header.DiskSize)
                throw new IOException($"目标容量不足：镜像 {Analyzer.FormatSize(img.Header.DiskSize)}，目标 {Analyzer.FormatSize(dev.Length)}");

            var volumes = target.Number >= 0 ? Volumes.QueryAll().Where(v => v.DiskNumber == target.Number).ToList() : new List<VolumeInfo>();
            var locks = new List<Microsoft.Win32.SafeHandles.SafeFileHandle>();
            try
            {
                foreach (var v in volumes)
                {
                    var r = Volumes.LockVolume(v.VolumePath, true);
                    if (r.Ok) locks.Add(r.Handle);
                    else result.Log.Add($"卷 {v.Letter} 锁定失败：{r.Error}");
                }
                if (dev is RawDisk rd) { rd.LockVolume(); rd.PreventRemoval(true); }
                result.Log.Add("磁盘已锁定，禁止移除");

                progress?.Report(new RestoreProgress { Phase = "清理旧分区表", TotalBytes = img.TotalPresentBytes() });
                ZeroRemnants(dev);
                result.Log.Add("已清除旧的主/备分区表残留");

                long total = img.TotalPresentBytes();
                var runs = img.BuildRuns();
                long written = 0;
                long lastReport = 0;
                progress?.Report(new RestoreProgress { Phase = "写入镜像", TotalBytes = total });

                using (var imgFs = new FileStream(img.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var buf = NativeBuffer.Allocate(8 * 1024 * 1024))
                {
                    foreach (var run in runs)
                    {
                        ct.ThrowIfCancellationRequested();
                        long remaining = run.ByteLength;
                        long imgPos = run.ImageOffset;
                        long dstPos = run.DiskOffset;
                        while (remaining > 0)
                        {
                            ct.ThrowIfCancellationRequested();
                            int chunk = (int)Math.Min(buf.Size, remaining);
                            imgFs.Position = imgPos;
                            int got = ReadFully(imgFs, buf.Pointer, chunk);
                            dev.Write(dstPos, buf.Pointer, got);
                            imgPos += got; dstPos += got; remaining -= got; written += got;

                            long now = sw.ElapsedMilliseconds;
                            if (now - lastReport > 200)
                            {
                                lastReport = now;
                                progress?.Report(new RestoreProgress
                                {
                                    Phase = "写入镜像", BytesWritten = written, TotalBytes = total,
                                    BytesPerSecond = now > 0 ? written * 1000.0 / now : 0
                                });
                            }
                        }
                    }
                    dev.Flush();
                }

                if (opt.StrictZeroAbsent)
                {
                    progress?.Report(new RestoreProgress { Phase = "清零空闲块", TotalBytes = total });
                    ZeroAbsent(dev, img, ct);
                    result.Log.Add("已清零镜像未覆盖的空闲块");
                }

                if (opt.VerifyAfterWrite)
                {
                    progress?.Report(new RestoreProgress { Phase = "回读校验", BytesWritten = 0, TotalBytes = total });
                    Verify(dev, img, runs, ct, progress, total);
                    result.Verified = true;
                    result.Log.Add("回读校验通过：镜像 CRC 与磁盘内容一致");
                }

                if (opt.RefreshIdentity)
                {
                    progress?.Report(new RestoreProgress { Phase = "刷新磁盘身份", BytesWritten = written, TotalBytes = total });
                    foreach (var line in IdentityPatcher.Refresh(dev)) result.Log.Add(line);
                }

                dev.Flush();
                if (dev is RawDisk rawDev) rawDev.UpdateProperties();
                result.BytesWritten = written;

                result.Success = true;
                result.Message = "写入完成";
            }
            catch (OperationCanceledException)
            {
                result.Message = "已取消";
                throw;
            }
            catch (Exception ex)
            {
                result.Message = ex.Message;
                result.Success = false;
                throw;
            }
            finally
            {
                if (dev is RawDisk rd2) { try { rd2.PreventRemoval(false); } catch { } }
                foreach (var h in locks) { try { h.Dispose(); } catch { } }
                result.DurationMs = sw.ElapsedMilliseconds;
            }
            return result;
        }

        private static int ReadFully(FileStream fs, IntPtr dst, int count)
        {
            int total = 0;
            byte[] tmp = null;
            while (total < count)
            {
                if (tmp == null) tmp = new byte[Math.Min(count, 8 * 1024 * 1024)];
                int n = fs.Read(tmp, 0, Math.Min(count - total, tmp.Length));
                if (n <= 0) break;
                System.Runtime.InteropServices.Marshal.Copy(tmp, 0, dst + total, n);
                total += n;
            }
            return total;
        }

        private static void ZeroRemnants(IDiskDevice dev)
        {
            int ss = dev.SectorSize;
            using (var buf = NativeBuffer.Allocate(4 * 1024 * 1024))
            {
                // LBA1..LBA33（旧 GPT 头 + 分区项）
                long len = Math.Min(33L * ss, dev.Length);
                len = (len / ss) * ss;
                if (len > 0) dev.Write(ss, buf.Pointer, (int)len);

                // 磁盘末尾 33 个扇区（旧备份 GPT）
                long tailLen = Math.Min(33L * ss, dev.Length);
                tailLen = (tailLen / ss) * ss;
                long tailOff = dev.Length - tailLen;
                if (tailLen > 0) dev.Write((tailOff / ss) * ss, buf.Pointer, (int)tailLen);
            }
        }

        private static void ZeroAbsent(IDiskDevice dev, ImageReader img, CancellationToken ct)
        {
            int bs = img.Header.BlockSize;
            using (var buf = NativeBuffer.Allocate(bs))
            {
                for (long b = 0; b < img.Header.TotalBlocks; b++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (img.IsPresent(b)) continue;
                    int len = (int)img.Header.BlockLength(b);
                    if (len <= 0) continue;
                    dev.Write(b * (long)bs, buf.Pointer, len);
                }
            }
        }

        private static void Verify(IDiskDevice dev, ImageReader img, List<ImageRun> runs, CancellationToken ct,
            IProgress<RestoreProgress> progress, long total)
        {
            uint[] crcTable = img.ReadCrcTable();
            int bs = img.Header.BlockSize;
            long verified = 0;
            using (var buf = NativeBuffer.Allocate(bs))
            {
                foreach (var run in runs)
                {
                    for (long i = 0; i < run.BlockCount; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        long block = run.StartBlock + i;
                        int len = (int)img.Header.BlockLength(block);
                        long off = block * (long)bs;
                        dev.Read(off, buf.Pointer, len);
                        uint crc = Crc32.Compute(buf.Pointer, len);
                        if (crc != crcTable[block])
                            throw new IOException($"校验失败：块 {block}（偏移 {off}）CRC 不一致");
                        verified += len;
                        progress?.Report(new RestoreProgress { Phase = "回读校验", BytesWritten = verified, TotalBytes = total });
                    }
                }
            }
        }
    }
}
