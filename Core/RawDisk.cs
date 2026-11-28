using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace UsbClone.Core
{
    public interface IDiskDevice : IDisposable
    {
        long Length { get; }
        int SectorSize { get; }
        bool CanWrite { get; }
        string DisplayName { get; }
        void Read(long offset, IntPtr buffer, int count);
        void Write(long offset, IntPtr buffer, int count);
        void Flush();
    }

    /// <summary>物理磁盘原始读写，走 unbuffered I/O（需要扇区对齐的缓冲区与长度）。</summary>
    public sealed class RawDisk : IDiskDevice
    {
        public int DiskNumber { get; }
        public long Length { get; private set; }
        public int SectorSize { get; private set; }
        public bool CanWrite { get; }
        public string DisplayName => $@"PhysicalDrive{DiskNumber}";
        public SafeFileHandle Handle { get; }

        private RawDisk(int number, SafeFileHandle handle, long length, int sectorSize, bool write)
        {
            DiskNumber = number; Handle = handle; Length = length; SectorSize = sectorSize; CanWrite = write;
        }

        public static RawDisk Open(int diskNumber, bool write)
        {
            string path = $@"\\.\PhysicalDrive{diskNumber}";
            uint access = Native.GENERIC_READ | (write ? Native.GENERIC_WRITE : 0);
            uint share = Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE;
            var handle = Native.CreateFileW(path, access, share, IntPtr.Zero, Native.OPEN_EXISTING,
                Native.FILE_FLAG_NO_BUFFERING | Native.FILE_FLAG_SEQUENTIAL_SCAN, IntPtr.Zero);
            if (handle.IsInvalid) Native.Throw("打开 " + path);

            long size; int sector;
            QueryGeometry(handle, out size, out sector);
            if (size <= 0 || sector <= 0) throw new IOException("无法读取磁盘几何信息");
            return new RawDisk(diskNumber, handle, size, sector, write);
        }

        private static void QueryGeometry(SafeFileHandle h, out long size, out int sector)
        {
            byte[] outBuf = new byte[256];
            uint ret;
            if (!Native.DeviceIoControl(h, Native.IOCTL_DISK_GET_DRIVE_GEOMETRY_EX, (byte[])null, 0, outBuf, (uint)outBuf.Length, out ret, IntPtr.Zero))
                Native.Throw("IOCTL_DISK_GET_DRIVE_GEOMETRY_EX");
            sector = BitConverter.ToInt32(outBuf, 20);
            size = BitConverter.ToInt64(outBuf, 24);
        }

        public void Read(long offset, IntPtr buffer, int count)
        {
            if (count <= 0) return;
            if (count % SectorSize != 0) throw new ArgumentException("读取长度必须扇区对齐");
            long newPos;
            if (!Native.SetFilePointerEx(Handle, offset, out newPos, Native.FILE_BEGIN))
                Native.Throw($"定位读取偏移 {offset}");
            uint read;
            if (!Native.ReadFile(Handle, buffer, (uint)count, out read, IntPtr.Zero))
                Native.Throw($"读取扇区 {offset}");
            if ((int)read != count) throw new IOException("读取长度不足：期望 " + count + " 实际 " + read);
        }

        public void Write(long offset, IntPtr buffer, int count)
        {
            if (!CanWrite) throw new InvalidOperationException("设备以只读方式打开");
            if (count <= 0) return;
            if (count % SectorSize != 0) throw new ArgumentException("写入长度必须扇区对齐");
            long newPos;
            if (!Native.SetFilePointerEx(Handle, offset, out newPos, Native.FILE_BEGIN))
                Native.Throw($"定位写入偏移 {offset}");
            uint written;
            if (!Native.WriteFile(Handle, buffer, (uint)count, out written, IntPtr.Zero))
                Native.Throw($"写入扇区 {offset}");
            if ((int)written != count) throw new IOException("写入长度不足：期望 " + count + " 实际 " + written);
        }

        public void Flush()
        {
            if (!Native.FlushFileBuffers(Handle)) Native.Throw("FlushFileBuffers");
        }

        public void LockVolume()
        {
            uint ret;
            if (!Native.DeviceIoControl(Handle, Native.FSCTL_ALLOW_EXTENDED_DASD_IO, (byte[])null, 0, null, 0, out ret, IntPtr.Zero))
            {
                // 非致命
            }
        }

        public void UpdateProperties()
        {
            uint ret;
            Native.DeviceIoControl(Handle, Native.IOCTL_DISK_UPDATE_PROPERTIES, (byte[])null, 0, null, 0, out ret, IntPtr.Zero);
        }

        public void PreventRemoval(bool prevent)
        {
            byte[] inBuf = new byte[1];
            inBuf[0] = prevent ? (byte)1 : (byte)0;
            uint ret;
            Native.DeviceIoControl(Handle, Native.IOCTL_DISK_MEDIA_REMOVAL, inBuf, 1, null, 0, out ret, IntPtr.Zero);
        }

        public void Dispose() { Handle?.Dispose(); }
    }

    /// <summary>文件模拟的磁盘，用于自检与离线镜像回放。</summary>
    public sealed class FileDisk : IDiskDevice
    {
        private readonly Object _lock = new Object();
        private readonly FileStream _fs;
        public long Length { get; private set; }
        public int SectorSize { get; private set; }
        public bool CanWrite { get; private set; }
        public string DisplayName { get; }

        public FileDisk(string path, int sectorSize, bool create, long length, bool write)
        {
            SectorSize = sectorSize;
            CanWrite = write;
            DisplayName = Path.GetFileName(path);
            if (create)
            {
                _fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite);
                _fs.SetLength(length);
                Length = length;
            }
            else
            {
                _fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
                Length = _fs.Length;
            }
        }

        public void Read(long offset, IntPtr buffer, int count)
        {
            var tmp = new byte[count];
            lock (_lock)
            {
                _fs.Position = offset;
                int total = 0;
                while (total < count)
                {
                    int n = _fs.Read(tmp, total, count - total);
                    if (n <= 0) break;
                    total += n;
                }
                if (total < count) throw new IOException("读取越界");
            }
            Marshal.Copy(tmp, 0, buffer, count);
        }

        public void Write(long offset, IntPtr buffer, int count)
        {
            if (!CanWrite) throw new InvalidOperationException("只读设备");
            var tmp = new byte[count];
            Marshal.Copy(buffer, tmp, 0, count);
            lock (_lock)
            {
                _fs.Position = offset;
                _fs.Write(tmp, 0, count);
            }
        }

        public void Flush() { lock (_lock) { _fs.Flush(true); } }
        public void Dispose() { _fs.Dispose(); }
    }
}
