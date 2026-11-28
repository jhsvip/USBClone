using System;
using System.Text;

namespace UsbClone.Core
{
    public sealed class BootSectorInfo
    {
        public string FileSystem = "未知";
        public int BytesPerSector;
        public int ClusterSize;
        public long VolumeSerial;
        public long PartitionBytes;
        public bool HasBootSignature;
        public string Oem = "";

        /// <summary>从分区的第一个扇区解析文件系统参数；失败返回 null。</summary>
        public static BootSectorInfo Read(IDiskDevice dev, long partitionStart)
        {
            if (partitionStart < 0 || partitionStart + dev.SectorSize > dev.Length) return null;
            using (var nb = NativeBuffer.Allocate(Math.Max(dev.SectorSize, 4096)))
            {
                try { dev.Read(partitionStart, nb.Pointer, dev.SectorSize); }
                catch { return null; }
                var b = nb.ToManaged(dev.SectorSize);
                return Parse(b);
            }
        }

        public static BootSectorInfo Parse(byte[] b)
        {
            if (b == null || b.Length < 512) return null;
            var info = new BootSectorInfo();
            info.HasBootSignature = b[510] == 0x55 && b[511] == 0xAA;
            info.Oem = Encoding.ASCII.GetString(b, 3, 8).TrimEnd('\0', ' ');

            string fsAt36 = Encoding.ASCII.GetString(b, 54, 8).TrimEnd('\0', ' ');
            string fsAt82 = Encoding.ASCII.GetString(b, 82, 8).TrimEnd('\0', ' ');

            if (info.Oem.StartsWith("NTFS"))
            {
                info.FileSystem = "NTFS";
                info.BytesPerSector = BitConverter.ToUInt16(b, 0x0B);
                sbyte spc = (sbyte)b[0x0D];
                info.ClusterSize = info.BytesPerSector * (spc > 0 ? spc : (1 << -spc));
                info.VolumeSerial = BitConverter.ToInt64(b, 0x48);
                info.PartitionBytes = BitConverter.ToInt64(b, 0x28) * info.BytesPerSector;
                return info;
            }
            if (info.Oem.StartsWith("EXFAT"))
            {
                info.FileSystem = "exFAT";
                byte bpsPow = b[0x6C], spcPow = b[0x6D];
                info.BytesPerSector = bpsPow > 0 && bpsPow < 16 ? 1 << bpsPow : 512;
                info.ClusterSize = info.BytesPerSector * (spcPow > 0 && spcPow < 25 ? 1 << spcPow : 1);
                info.VolumeSerial = BitConverter.ToUInt32(b, 0x64);
                info.PartitionBytes = BitConverter.ToInt64(b, 0x48);
                return info;
            }
            if (fsAt82.StartsWith("FAT32"))
            {
                info.FileSystem = "FAT32";
                info.BytesPerSector = BitConverter.ToUInt16(b, 0x0B);
                info.ClusterSize = info.BytesPerSector * (b[0x0D] == 0 ? 1 : b[0x0D]);
                info.VolumeSerial = BitConverter.ToUInt32(b, 0x43);
                info.PartitionBytes = BitConverter.ToUInt32(b, 0x20) * info.BytesPerSector;
                return info;
            }
            if (fsAt36.StartsWith("FAT"))
            {
                info.FileSystem = fsAt36.StartsWith("FAT32") ? "FAT32" : "FAT16";
                info.BytesPerSector = BitConverter.ToUInt16(b, 0x0B);
                info.ClusterSize = info.BytesPerSector * (b[0x0D] == 0 ? 1 : b[0x0D]);
                info.VolumeSerial = BitConverter.ToUInt32(b, 0x43);
                ushort total16 = BitConverter.ToUInt16(b, 0x13);
                info.PartitionBytes = (total16 != 0 ? total16 : BitConverter.ToUInt32(b, 0x20)) * info.BytesPerSector;
                return info;
            }
            if (info.HasBootSignature)
            {
                info.FileSystem = "RAW/未知";
                info.BytesPerSector = BitConverter.ToUInt16(b, 0x0B) is var v && v > 0 ? v : 512;
                info.ClusterSize = info.BytesPerSector * (b[0x0D] == 0 ? 8 : b[0x0D]);
                return info;
            }
            return null;
        }
    }
}
