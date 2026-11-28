using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace UsbClone.Core
{
    public sealed class PartitionView
    {
        public RawPartition Raw;
        public VolumeInfo Volume;
        public BootSectorInfo Boot;
        public List<string> HiddenReasons = new List<string>();
        public bool IsHidden => HiddenReasons.Count > 0;
        public long Start => Raw.Start;
        public long Length => Raw.Length;
        public string FileSystem => Boot != null ? Boot.FileSystem : (Volume != null && Volume.FileSystem.Length > 0 ? Volume.FileSystem : "未知");
        public string Letter => Volume != null ? Volume.Letter : "";
    }

    public sealed class DiskInfo
    {
        public int Number;
        public string Model = "";
        public string Serial = "";
        public long Size;
        public int SectorSize = 512;
        public bool IsUsb;
        public bool IsRemovable;
        public uint BusType;
        public PartitionMap Map = new PartitionMap();
        public List<VolumeInfo> Volumes = new List<VolumeInfo>();
        public List<PartitionView> Partitions = new List<PartitionView>();
        public bool IsSystemDisk;

        public string BusName
        {
            get
            {
                switch (BusType)
                {
                    case 7: return "USB";
                    case 8: return "RAID";
                    case 11: return "SATA";
                    case 12: return "SD";
                    case 13: return "MMC";
                    case 14: return "虚拟盘";
                    case 15: return "虚拟盘";
                    case 17: return "NVMe";
                    default: return "BUS " + BusType;
                }
            }
        }

        public int HiddenCount => Partitions.Count(p => p.IsHidden);
        public string Summary
        {
            get
            {
                string style = Map.Style == DiskStyle.Gpt ? "GPT" : (Map.Style == DiskStyle.Mbr ? "MBR" : "RAW");
                return $"{style} · {Partitions.Count} 个分区" + (HiddenCount > 0 ? $" · {HiddenCount} 个隐藏" : "");
            }
        }

        public long VolumeOverhead => Volumes.Sum(v => v.ExtentLength);
    }

    public static class DiskEnumerator
    {
        public static List<DiskInfo> Enumerate(bool includeInternal, Action<string> log = null)
        {
            var result = new List<DiskInfo>();
            var vols = Volumes.QueryAll();
            string sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";

            for (int n = 0; n < 32; n++)
            {
                RawDisk disk = null;
                try { disk = RawDisk.Open(n, false); }
                catch { continue; }

                try
                {
                    var info = new DiskInfo { Number = n, Size = disk.Length, SectorSize = disk.SectorSize };
                    QueryDescriptor(disk, info);
                    try { info.Map = PartitionMap.Read(disk); } catch { }
                    info.Volumes = vols.Where(v => v.DiskNumber == n).ToList();

                    foreach (RawPartition p in info.Map.Partitions.OrderBy(x => x.Start))
                    {
                        var view = new PartitionView { Raw = p };
                        view.Volume = info.Volumes.FirstOrDefault(v => Math.Abs(v.StartOffset - p.Start) < 64 * 1024);
                        try { view.Boot = BootSectorInfo.Read(disk, p.Start); } catch { }
                        Classify(view);
                        info.Partitions.Add(view);
                    }

                    foreach (VolumeInfo v in info.Volumes)
                    {
                        if (v.ExtentLength <= 0) continue;
                        if (info.Partitions.Any(p => Math.Abs(p.Start - v.StartOffset) < 64 * 1024)) continue;
                        info.Partitions.Add(new PartitionView
                        {
                            Raw = new RawPartition { Start = v.StartOffset, Length = v.ExtentLength },
                            Volume = v,
                            Boot = BootSectorInfo.Read(disk, v.StartOffset)
                        });
                    }

                    info.IsSystemDisk = info.Volumes.Any(v => v.Letter.Length == 2 && sysRoot.StartsWith(v.Letter, StringComparison.OrdinalIgnoreCase));
                    if (!info.IsUsb && info.BusType == 7) info.IsUsb = true;
                    info.IsUsb = info.IsUsb || info.BusType == 7;

                    if (!includeInternal && !info.IsUsb) { log?.Invoke($"跳过内置磁盘 {n} ({info.Model})"); continue; }
                    result.Add(info);
                }
                catch (Exception ex) { log?.Invoke($"磁盘 {n} 枚举失败: {ex.Message}"); }
                finally { disk.Dispose(); }
            }
            return result;
        }

        private static void Classify(PartitionView view)
        {
            RawPartition p = view.Raw;
            if (p.FromGpt) return;
            byte t = p.MbrType;
            bool hiddenType = t == 0x11 || t == 0x12 || t == 0x14 || t == 0x16 || t == 0x17 || t == 0x1B || t == 0x1C ||
                              t == 0x1E || t == 0x27 || t == 0x84 || t == 0xED || t == 0xEF;
            if (hiddenType) view.HiddenReasons.Add($"分区类型 0x{t:X2}（{PartitionTypes.MbrName(t)}）");

            if (p.Bootable) view.HiddenReasons.Add("MBR 活动引导标记");

            if (t == 0xEF && view.Boot != null && (view.Boot.FileSystem == "FAT16" || view.Boot.FileSystem == "FAT32" || view.Boot.FileSystem == "NTFS"))
                view.HiddenReasons.Add($"类型标注 0xEF 实为 {view.Boot.FileSystem} —— 典型 U盘魔术师隐藏引导分区");

            if (view.Volume == null || view.Volume.Letter.Length < 2)
            {
                if (view.Boot != null && view.Boot.FileSystem != "RAW/未知")
                    view.HiddenReasons.Add("无盘符（资源管理器不可见）");
            }

            if (view.Boot == null && p.Length > 8 * 1024 * 1024)
                view.HiddenReasons.Add("分区块首扇区无引导签名（表外数据/残留）");
        }

        private static void QueryDescriptor(RawDisk disk, DiskInfo info)
        {
            byte[] query = new byte[12];
            byte[] outBuf = new byte[1024];
            uint ret;
            if (!Native.DeviceIoControl(disk.Handle, Native.IOCTL_STORAGE_QUERY_PROPERTY, query, (uint)query.Length, outBuf, (uint)outBuf.Length, out ret, IntPtr.Zero))
                return;
            int vendorOff = BitConverter.ToInt32(outBuf, 12);
            int productOff = BitConverter.ToInt32(outBuf, 16);
            int serialOff = BitConverter.ToInt32(outBuf, 24);
            info.BusType = (uint)BitConverter.ToInt32(outBuf, 28);
            info.IsRemovable = outBuf[10] != 0;
            string vendor = ReadAnsi(outBuf, vendorOff);
            string product = ReadAnsi(outBuf, productOff);
            info.Model = (vendor + " " + product).Trim();
            info.Serial = ReadAnsi(outBuf, serialOff);
            info.IsUsb = info.BusType == 7;
        }

        private static string ReadAnsi(byte[] buf, int off)
        {
            if (off <= 0 || off >= buf.Length) return "";
            int end = off;
            while (end < buf.Length && buf[end] != 0) end++;
            return Encoding.ASCII.GetString(buf, off, end - off).Trim();
        }
    }
}
