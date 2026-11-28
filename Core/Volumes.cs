using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace UsbClone.Core
{
    public sealed class VolumeInfo
    {
        public string VolumePath;       // \\?\Volume{guid}\
        public List<string> MountPoints = new List<string>();
        public string Label = "";
        public string FileSystem = "";
        public int DiskNumber = -1;
        public long StartOffset;
        public long ExtentLength;
        public string Letter => MountPoints.Count > 0 ? MountPoints[0].TrimEnd('\\') : "";
        public bool IsMounted => MountPoints.Count > 0 && MountPoints[0].Length >= 2 && MountPoints[0][1] == ':';
    }

    public static class Volumes
    {
        public static List<VolumeInfo> QueryAll()
        {
            var list = new List<VolumeInfo>();
            var sb = new StringBuilder(260);
            IntPtr find = Native.FindFirstVolumeW(sb, 260);
            if (find == IntPtr.Zero || find == new IntPtr(-1)) return list;
            try
            {
                do
                {
                    string vol = sb.ToString();
                    var info = new VolumeInfo { VolumePath = vol };
                    try
                    {
                        var paths = GetMountPoints(vol);
                        info.MountPoints.AddRange(paths);
                        var fsb = new StringBuilder(64);
                        var vlb = new StringBuilder(128);
                        uint serial, maxComp, flags;
                        if (Native.GetVolumeInformationW(vol, vlb, 128, out serial, out maxComp, out flags, fsb, 64))
                        {
                            info.Label = vlb.ToString();
                            info.FileSystem = fsb.ToString();
                        }
                        QueryExtents(vol, info);
                    }
                    catch { }
                    if (info.DiskNumber >= 0) list.Add(info);
                } while (Native.FindNextVolumeW(find, sb, 260));
            }
            finally { Native.FindVolumeClose(find); }
            return list;
        }

        private static string[] GetMountPoints(string vol)
        {
            uint needed = 0;
            var buf = new char[4096];
            if (!Native.GetVolumePathNamesForVolumeNameW(vol, buf, (uint)buf.Length, out needed)) return Array.Empty<string>();
            var list = new List<string>();
            int i = 0;
            while (i < buf.Length && buf[i] != '\0')
            {
                int start = i;
                while (i < buf.Length && buf[i] != '\0') i++;
                list.Add(new string(buf, start, i - start));
                i++;
            }
            return list.ToArray();
        }

        private static void QueryExtents(string vol, VolumeInfo info)
        {
            uint access = Native.GENERIC_READ;
            var h = Native.CreateFileW(vol.TrimEnd('\\'), access, Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE, IntPtr.Zero,
                Native.OPEN_EXISTING, 0, IntPtr.Zero);
            if (h.IsInvalid) return;
            try
            {
                byte[] outBuf = new byte[1024];
                uint ret;
                if (!Native.DeviceIoControl(h, Native.IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, (byte[])null, 0, outBuf, (uint)outBuf.Length, out ret, IntPtr.Zero))
                    return;
                int count = BitConverter.ToInt32(outBuf, 0);
                if (count <= 0) return;
                // DISK_EXTENT: DiskNumber(4) + StartingOffset(8) + ExtentLength(8)
                info.DiskNumber = BitConverter.ToInt32(outBuf, 8);
                info.StartOffset = BitConverter.ToInt64(outBuf, 16);
                info.ExtentLength = BitConverter.ToInt64(outBuf, 24);
            }
            finally { h.Dispose(); }
        }

        public static Sas.OpenVolumeResult LockVolume(string vol, bool dismount)
        {
            uint access = Native.GENERIC_READ | Native.GENERIC_WRITE;
            var h = Native.CreateFileW(vol.TrimEnd('\\'), access, Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE, IntPtr.Zero,
                Native.OPEN_EXISTING, 0, IntPtr.Zero);
            if (h.IsInvalid) return new Sas.OpenVolumeResult { Handle = null, Ok = false, Error = "无法打开卷" };
            uint ret;
            bool locked = Native.DeviceIoControl(h, Native.FSCTL_LOCK_VOLUME, (byte[])null, 0, null, 0, out ret, IntPtr.Zero);
            if (!locked)
            {
                h.Dispose();
                return new Sas.OpenVolumeResult { Handle = null, Ok = false, Error = "卷被占用" };
            }
            if (dismount)
                Native.DeviceIoControl(h, Native.FSCTL_DISMOUNT_VOLUME, (byte[])null, 0, null, 0, out ret, IntPtr.Zero);
            return new Sas.OpenVolumeResult { Handle = h, Ok = true, Error = "" };
        }

        /// <summary>读取卷分配位图（FSCTL_GET_VOLUME_BITMAP）。返回 null 表示不支持。</summary>
        public static string LastError = "";
        public static byte[] TryGetBitmap(string vol, long expectedClusters, out long totalClusters)
        {
            totalClusters = 0;
            LastError = "";
            var h = Native.CreateFileW(vol.TrimEnd('\\'), Native.GENERIC_READ, Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE, IntPtr.Zero,
                Native.OPEN_EXISTING, 0, IntPtr.Zero);
            if (h.IsInvalid) { LastError = "open err=" + System.Runtime.InteropServices.Marshal.GetLastWin32Error(); return null; }
            try
            {
                byte[] inBuf = new byte[8];
                byte[] probe = new byte[64 * 1024];
                uint ret;
                bool ok = Native.DeviceIoControl(h, Native.FSCTL_GET_VOLUME_BITMAP, inBuf, 8, probe, (uint)probe.Length, out ret, IntPtr.Zero);
                int err = ok ? 0 : System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                // 结构头：StartingLcn(8B) + BitmapSize(8B)；实测该字段等于卷总簇数
                long clusters = BitConverter.ToInt64(probe, 8);
                if (clusters <= 0) { LastError = "bitmap header=0 err=" + err; return null; }
                long needBytes = (clusters + 7) / 8;
                long need = needBytes + 16;
                if (need > 512L * 1024 * 1024 || need > int.MaxValue - 64) { LastError = "bitmap too large " + need; return null; }
                byte[] buf = probe;
                long filled = ret;
                if (!ok || filled < need)
                {
                    if (err != 0 && err != 234) { LastError = "bitmap err=" + err; return null; }
                    buf = new byte[(int)need];
                    if (!Native.DeviceIoControl(h, Native.FSCTL_GET_VOLUME_BITMAP, inBuf, 8, buf, (uint)buf.Length, out ret, IntPtr.Zero))
                    { LastError = "bitmap2 err=" + System.Runtime.InteropServices.Marshal.GetLastWin32Error(); return null; }
                    filled = ret;
                }
                if (filled < need) { LastError = "bitmap short filled=" + filled + " need=" + need; return null; }
                totalClusters = clusters;
                byte[] bm = new byte[(int)needBytes];
                Buffer.BlockCopy(buf, 16, bm, 0, (int)needBytes);
                return bm;
            }
            finally { h.Dispose(); }
        }
        public static bool BitmapBit(byte[] bm, long cluster)
        {
            long idx = cluster / 8;
            if (idx < 0 || idx >= bm.Length) return true;
            return (bm[idx] & (1 << (int)(cluster % 8))) != 0;
        }
    }

    public static class Sas
    {
        public sealed class OpenVolumeResult
        {
            public SafeFileHandle Handle;
            public bool Ok;
            public string Error;
        }
    }
}
