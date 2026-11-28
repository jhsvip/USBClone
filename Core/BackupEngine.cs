using System;
using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace UsbClone.Core
{
    public sealed class BackupProgress
    {
        public long BytesRead;
        public long PresentBytes;
        public long TotalToRead;
        public double BytesPerSecond;
        public long CurrentBlock;
        public string Phase = "读取中";
        public int Percent => TotalToRead <= 0 ? 0 : (int)Math.Min(100, BytesRead * 100 / TotalToRead);
    }

    internal sealed class BlockResult
    {
        public NativeBuffer Buffer;
        public byte[] Data;
        public int Length;
        public uint Crc;
        public bool Present;
        public long BlockIndex;
        public Exception Error;
    }

    public static class BackupEngine
    {
        public static void Run(IDiskDevice src, DiskInfo disk, DiskAnalysis analysis, string path, bool fastMode,
            IProgress<BackupProgress> progress, CancellationToken ct)
        {
            var plan = Analyzer.BuildPlan(analysis, fastMode, ct);
            var header = ImageHeader.Build(analysis, fastMode);
            var meta = BuildMeta(disk, analysis);
            var bitmap = new byte[(header.TotalBlocks + 7) / 8];
            var crcTable = new uint[header.TotalBlocks];
            long present = 0, bytesRead = 0, presentBytes = 0;
            int blockSize = header.BlockSize;
            long totalToRead = plan.MustRead.CountSet() * (long)blockSize;

            var sw = Stopwatch.StartNew();
            long lastReport = 0;

            using (var pool = new BufferPool(8, blockSize))
            using (var writer = new ImageWriter(path, header, meta))
            {
                var channel = Channel.CreateBounded<Task<BlockResult>>(new BoundedChannelOptions(5)
                {
                    SingleReader = true,
                    SingleWriter = true,
                    FullMode = BoundedChannelFullMode.Wait
                });

                var producer = Task.Run(async () =>
                {
                    try
                    {
                        for (long b = 0; b < header.TotalBlocks; b++)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (!plan.MustRead.Get(b)) continue;
                            var buffer = pool.Rent();
                            long block = b;
                            var task = Task.Run(() => ReadBlock(src, buffer, header, block), ct);
                            await channel.Writer.WriteAsync(task, ct).ConfigureAwait(false);
                        }
                        channel.Writer.TryComplete();
                    }
                    catch (Exception ex) { channel.Writer.TryComplete(ex); }
                }, ct);

                var consumer = Task.Run(async () =>
                {
                    while (await channel.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
                    {
                        Task<BlockResult> task;
                        while (channel.Reader.TryRead(out task))
                        {
                        BlockResult r;
                        try { r = await task.ConfigureAwait(false); }
                        catch (Exception ex) { throw new IOException($"读取块失败: {ex.Message}", ex); }
                        try
                        {
                            if (r.Error != null) throw r.Error;
                            int len = r.Length;
                            bytesRead += len;
                            crcTable[r.BlockIndex] = r.Crc;
                            if (r.Present)
                            {
                                if (r.Data == null) throw new IOException("块数据缺失");
                                writer.AppendBlock(r.BlockIndex, r.Data, len);
                                bitmap[r.BlockIndex >> 3] |= (byte)(1 << (int)(r.BlockIndex & 7));
                                present++;
                                presentBytes += len;
                            }
                        }
                        finally
                        {
                            if (r.Data != null) ArrayPool<byte>.Shared.Return(r.Data);
                            pool.Return(r.Buffer);
                        }

                        long now = sw.ElapsedMilliseconds;
                        if (now - lastReport > 200 || bytesRead >= totalToRead)
                        {
                            lastReport = now;
                            progress?.Report(new BackupProgress
                            {
                                BytesRead = bytesRead,
                                PresentBytes = presentBytes,
                                TotalToRead = totalToRead,
                                BytesPerSecond = now > 0 ? bytesRead * 1000.0 / now : 0,
                                CurrentBlock = r.BlockIndex
                            });
                        }
                        }
                    }
                }, ct);

                try { Task.WaitAll(producer, consumer); }
                catch (AggregateException ae) { throw ae.InnerException ?? ae; }
                writer.Finish(bitmap, crcTable, present);
            }
        }

        private static BlockResult ReadBlock(IDiskDevice src, NativeBuffer buffer, ImageHeader header, long block)
        {
            long offset = block * (long)header.BlockSize;
            int len = (int)header.BlockLength(block);
            if (len <= 0)
                return new BlockResult { Buffer = buffer, BlockIndex = block, Length = 0, Present = false, Crc = 0 };

            src.Read(offset, buffer.Pointer, len);
            bool present = !Crc32.IsAllZero(buffer.Pointer, len);
            uint crc = Crc32.Compute(buffer.Pointer, len);
            byte[] data = null;
            if (present)
            {
                data = ArrayPool<byte>.Shared.Rent(len);
                System.Runtime.InteropServices.Marshal.Copy(buffer.Pointer, data, 0, len);
            }
            return new BlockResult { Buffer = buffer, Data = data, Length = len, Present = present, Crc = crc, BlockIndex = block };
        }

        private static ImageMeta BuildMeta(DiskInfo disk, DiskAnalysis an)
        {
            var meta = new ImageMeta
            {
                SourceModel = disk.Model,
                SourceSerial = disk.Serial,
                SourceDisk = disk.Number,
                DualBoot = an.DualBoot
            };
            foreach (var p in an.Disk.Partitions)
            {
                meta.Partitions.Add(new MetaPart
                {
                    Start = p.Start,
                    Length = p.Length,
                    Type = p.Raw.TypeText,
                    Fs = p.FileSystem,
                    Letter = p.Letter,
                    Name = p.Raw.Name,
                    Hidden = p.IsHidden,
                    Reasons = string.Join("；", p.HiddenReasons)
                });
            }
            foreach (var g in an.Gaps)
            {
                meta.Gaps.Add(new MetaGap
                {
                    Start = g.Start, Length = g.Length, Data = g.HasData,
                    NonZeroBytes = g.NonZeroBytes, BootSectors = g.SuspiciousBootSectors
                });
            }
            meta.Notes.AddRange(an.Notes);
            meta.Notes.Add(an.DualBoot ? "检测到 MBR+UEFI 双启动结构。" : "未检测到明显的双启动结构。");
            return meta;
        }
    }
}
