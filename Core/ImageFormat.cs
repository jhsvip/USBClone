using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace UsbClone.Core
{
    public sealed class ImageMeta
    {
        public string Tool { get; set; } = "UsbClone";
        public string Version { get; set; } = "1.0";
        public string CreatedUtc { get; set; } = "";
        public string SourceModel { get; set; } = "";
        public string SourceSerial { get; set; } = "";
        public int SourceDisk { get; set; } = -1;
        public string Style { get; set; } = "";
        public uint DiskSignature { get; set; }
        public string DiskGuid { get; set; } = "";
        public long DiskSize { get; set; }
        public int SectorSize { get; set; }
        public bool FastMode { get; set; }
        public bool DualBoot { get; set; }
        public List<MetaPart> Partitions { get; set; } = new List<MetaPart>();
        public List<MetaGap> Gaps { get; set; } = new List<MetaGap>();
        public List<string> Notes { get; set; } = new List<string>();
    }

    public sealed class MetaPart
    {
        public long Start { get; set; }
        public long Length { get; set; }
        public string Type { get; set; } = "";
        public string Fs { get; set; } = "";
        public string Letter { get; set; } = "";
        public string Name { get; set; } = "";
        public bool Hidden { get; set; }
        public string Reasons { get; set; } = "";
    }

    public sealed class MetaGap
    {
        public long Start { get; set; }
        public long Length { get; set; }
        public bool Data { get; set; }
        public long NonZeroBytes { get; set; }
        public long BootSectors { get; set; }
    }

    public sealed class ImageHeader
    {
        public const string Magic = "USBCLON1";
        public const int HeaderSize = 4096;
        public int Version = 1;
        public int Flags;
        public int Style;
        public uint DiskSignature;
        public long DiskSize;
        public int SectorSize;
        public int BlockSize = Analyzer.BlockSize;
        public long TotalBlocks;
        public long PresentBlocks;
        public long DataLength;
        public long MetaOffset = Analyzer.BlockSize * 0;
        public long MetaLength;
        public long BitmapOffset;
        public long BitmapLength;
        public long CrcOffset;
        public long CrcLength;
        public long DataOffset;
        public Guid DiskGuid;

        public bool FastMode => (Flags & 1) != 0;

        public long BlockLength(long blockIndex)
        {
            long off = blockIndex * (long)BlockSize;
            return Math.Min((long)BlockSize, DiskSize - off);
        }

        public static ImageHeader Build(DiskAnalysis an, bool fastMode)
        {
            var h = new ImageHeader
            {
                DiskSize = an.Disk.Size,
                SectorSize = an.Disk.SectorSize,
                TotalBlocks = (an.Disk.Size + Analyzer.BlockSize - 1) / Analyzer.BlockSize,
                Style = (int)an.Disk.Map.Style,
                DiskSignature = an.Disk.Map.DiskSignature,
                DiskGuid = an.Disk.Map.DiskGuid,
                Flags = fastMode ? 1 : 0
            };
            h.BitmapLength = (h.TotalBlocks + 7) / 8;
            h.CrcLength = h.TotalBlocks * 4;
            return h;
        }
    }

    public sealed class ImageWriter : IDisposable
    {
        private readonly FileStream _fs;
        public ImageHeader Header { get; }
        public string Path { get; private set; }
        public long DataWritten { get; private set; }

        public ImageWriter(string path, ImageHeader header, ImageMeta meta)
        {
            Path = path;
            Header = header;
            meta.DiskSize = header.DiskSize;
            meta.SectorSize = header.SectorSize;
            meta.FastMode = header.FastMode;
            meta.Style = header.Style == 2 ? "GPT" : header.Style == 1 ? "MBR" : "RAW";
            meta.DiskSignature = header.DiskSignature;
            meta.DiskGuid = header.DiskGuid.ToString();
            meta.CreatedUtc = DateTime.UtcNow.ToString("o");

            _fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 1 << 20, FileOptions.None);
            _fs.SetLength(0);

            byte[] metaBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(meta, JsonCtx.Default.ImageMeta));
            header.MetaOffset = ImageHeader.HeaderSize;
            header.MetaLength = metaBytes.Length;
            header.BitmapOffset = header.MetaOffset + header.MetaLength;
            header.CrcOffset = header.BitmapOffset + header.BitmapLength;
            header.DataOffset = header.CrcOffset + header.CrcLength;

            // 预留 header / meta / bitmap / crc
            _fs.Write(new byte[ImageHeader.HeaderSize], 0, ImageHeader.HeaderSize);
            _fs.Write(metaBytes, 0, metaBytes.Length);
            _fs.Write(new byte[header.BitmapLength], 0, (int)header.BitmapLength);
            _fs.Write(new byte[header.CrcLength], 0, (int)header.CrcLength);
            _fs.Position = header.DataOffset;
            DataWritten = 0;
        }

        public void AppendBlock(long blockIndex, byte[] data, int length)
        {
            long expect = Header.DataOffset + DataWritten;
            if (_fs.Position != expect) _fs.Position = expect;
            _fs.Write(data, 0, length);
            DataWritten += length;
        }

        public void Finish(byte[] bitmap, uint[] crcTable, long presentBlocks)
        {
            Header.PresentBlocks = presentBlocks;
            Header.DataLength = DataWritten;

            _fs.Position = Header.BitmapOffset;
            _fs.Write(bitmap, 0, Math.Min(bitmap.Length, (int)Header.BitmapLength));

            _fs.Position = Header.CrcOffset;
            byte[] crcBytes = new byte[Math.Min(Header.CrcLength, (int)Math.Min(int.MaxValue, Header.CrcLength))];
            int n = (int)(Header.CrcLength / 4);
            for (int i = 0; i < n; i++) BitConverter.GetBytes(crcTable[i]).CopyTo(crcBytes, i * 4);
            _fs.Write(crcBytes, 0, crcBytes.Length);

            _fs.Position = 0;
            WriteHeader(_fs, Header);
            _fs.Flush(true);
        }

        public static void WriteHeader(Stream s, ImageHeader h)
        {
            byte[] buf = new byte[ImageHeader.HeaderSize];
            Encoding.ASCII.GetBytes(ImageHeader.Magic).CopyTo(buf, 0);
            BitConverter.GetBytes(h.Version).CopyTo(buf, 8);
            BitConverter.GetBytes(ImageHeader.HeaderSize).CopyTo(buf, 12);
            BitConverter.GetBytes(h.DiskSize).CopyTo(buf, 16);
            BitConverter.GetBytes(h.SectorSize).CopyTo(buf, 24);
            BitConverter.GetBytes(h.BlockSize).CopyTo(buf, 28);
            BitConverter.GetBytes(h.TotalBlocks).CopyTo(buf, 32);
            BitConverter.GetBytes(h.PresentBlocks).CopyTo(buf, 40);
            BitConverter.GetBytes(h.Flags).CopyTo(buf, 48);
            BitConverter.GetBytes(h.Style).CopyTo(buf, 52);
            BitConverter.GetBytes(h.DiskSignature).CopyTo(buf, 56);
            BitConverter.GetBytes(h.MetaOffset).CopyTo(buf, 64);
            BitConverter.GetBytes(h.MetaLength).CopyTo(buf, 72);
            BitConverter.GetBytes(h.BitmapOffset).CopyTo(buf, 80);
            BitConverter.GetBytes(h.BitmapLength).CopyTo(buf, 88);
            BitConverter.GetBytes(h.CrcOffset).CopyTo(buf, 96);
            BitConverter.GetBytes(h.CrcLength).CopyTo(buf, 104);
            BitConverter.GetBytes(h.DataOffset).CopyTo(buf, 112);
            BitConverter.GetBytes(h.DataLength).CopyTo(buf, 120);
            PartitionMap.GptGuidBytes(h.DiskGuid).CopyTo(buf, 128);
            s.Write(buf, 0, buf.Length);
        }

        public void Dispose() { _fs?.Dispose(); }
    }

    public sealed class ImageRun
    {
        public long StartBlock;
        public long BlockCount;
        public long DiskOffset;
        public long ImageOffset;
        public long ByteLength;
    }

    public sealed class ImageReader
    {
        public ImageHeader Header { get; private set; }
        public ImageMeta Meta { get; private set; }
        public byte[] Bitmap { get; private set; }
        public string Path { get; private set; }
        public long FileLength { get; private set; }

        private ImageReader() { }

        public static ImageReader Open(string path)
        {
            var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var r = new ImageReader();
            r.Path = path;
            r.FileLength = fs.Length;
            try
            {
                byte[] head = new byte[ImageHeader.HeaderSize];
                fs.Read(head, 0, head.Length);
                if (Encoding.ASCII.GetString(head, 0, 8) != ImageHeader.Magic) throw new IOException("不是合法的 UsbClone 镜像文件");
                var h = new ImageHeader
                {
                    Version = BitConverter.ToInt32(head, 8),
                    DiskSize = BitConverter.ToInt64(head, 16),
                    SectorSize = BitConverter.ToInt32(head, 24),
                    BlockSize = BitConverter.ToInt32(head, 28),
                    TotalBlocks = BitConverter.ToInt64(head, 32),
                    PresentBlocks = BitConverter.ToInt64(head, 40),
                    Flags = BitConverter.ToInt32(head, 48),
                    Style = BitConverter.ToInt32(head, 52),
                    DiskSignature = BitConverter.ToUInt32(head, 56),
                    MetaOffset = BitConverter.ToInt64(head, 64),
                    MetaLength = BitConverter.ToInt64(head, 72),
                    BitmapOffset = BitConverter.ToInt64(head, 80),
                    BitmapLength = BitConverter.ToInt64(head, 88),
                    CrcOffset = BitConverter.ToInt64(head, 96),
                    CrcLength = BitConverter.ToInt64(head, 104),
                    DataOffset = BitConverter.ToInt64(head, 112),
                    DataLength = BitConverter.ToInt64(head, 120)
                };
                byte[] gb = new byte[16];
                Buffer.BlockCopy(head, 128, gb, 0, 16);
                h.DiskGuid = PartitionMap.GptGuid(gb);
                if (h.BlockSize <= 0 || h.BlockSize > 16 * 1024 * 1024) throw new IOException("镜像块大小异常");
                if (h.DiskSize <= 0 || h.TotalBlocks <= 0) throw new IOException("镜像头损坏");
                r.Header = h;

                fs.Position = h.MetaOffset;
                byte[] metaBytes = new byte[h.MetaLength];
                fs.Read(metaBytes, 0, metaBytes.Length);
                r.Meta = JsonSerializer.Deserialize(metaBytes, JsonCtx.Default.ImageMeta);

                fs.Position = h.BitmapOffset;
                r.Bitmap = new byte[h.BitmapLength];
                fs.Read(r.Bitmap, 0, (int)h.BitmapLength);
                return r;
            }
            finally { fs.Dispose(); }
        }

        public bool IsPresent(long block)
        {
            long idx = block >> 3;
            if (idx < 0 || idx >= Bitmap.Length) return false;
            return (Bitmap[idx] & (1 << (int)(block & 7))) != 0;
        }

        public uint[] ReadCrcTable()
        {
            var t = new uint[Header.TotalBlocks];
            using (var fs = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                fs.Position = Header.CrcOffset;
                byte[] buf = new byte[Math.Min(Header.CrcLength, int.MaxValue)];
                int read = fs.Read(buf, 0, buf.Length);
                int n = read / 4;
                for (int i = 0; i < n; i++) t[i] = BitConverter.ToUInt32(buf, i * 4);
            }
            return t;
        }

        /// <summary>把镜像里连续存在的块合并成顺序读段，并给出每段在镜像中的偏移。</summary>
        public List<ImageRun> BuildRuns()
        {
            var runs = new List<ImageRun>();
            long imgPos = Header.DataOffset;
            long i = 0;
            while (i < Header.TotalBlocks)
            {
                if (!IsPresent(i)) { i++; continue; }
                long start = i;
                long bytes = 0;
                while (i < Header.TotalBlocks && IsPresent(i))
                {
                    bytes += Header.BlockLength(i);
                    i++;
                }
                runs.Add(new ImageRun
                {
                    StartBlock = start,
                    BlockCount = i - start,
                    DiskOffset = start * (long)Header.BlockSize,
                    ImageOffset = imgPos,
                    ByteLength = bytes
                });
                imgPos += bytes;
            }
            return runs;
        }

        public long TotalPresentBytes()
        {
            long total = 0;
            for (long i = 0; i < Header.TotalBlocks; i++) if (IsPresent(i)) total += Header.BlockLength(i);
            return total;
        }
    }

    [JsonSerializable(typeof(ImageMeta))]
    internal partial class JsonCtx : JsonSerializerContext { }
}
