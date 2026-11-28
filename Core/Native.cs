using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace UsbClone.Core
{
    internal static class Native
    {
        public const uint GENERIC_READ = 0x80000000;
        public const uint GENERIC_WRITE = 0x40000000;
        public const uint FILE_SHARE_READ = 0x00000001;
        public const uint FILE_SHARE_WRITE = 0x00000002;
        public const uint OPEN_EXISTING = 3;
        public const uint FILE_FLAG_NO_BUFFERING = 0x20000000;
        public const uint FILE_FLAG_SEQUENTIAL_SCAN = 0x08000000;
        public const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;

        public const uint IOCTL_DISK_GET_DRIVE_GEOMETRY_EX = 0x000700A0;
        public const uint IOCTL_DISK_GET_DRIVE_LAYOUT_EX = 0x00070050;
        public const uint IOCTL_DISK_UPDATE_PROPERTIES = 0x00070100;
        public const uint IOCTL_DISK_MEDIA_REMOVAL = 0x00070000;
        public const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
        public const uint IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS = 0x00560000;
        public const uint FSCTL_LOCK_VOLUME = 0x00090018;
        public const uint FSCTL_UNLOCK_VOLUME = 0x0009001C;
        public const uint FSCTL_DISMOUNT_VOLUME = 0x00090020;
        public const uint FSCTL_ALLOW_EXTENDED_DASD_IO = 0x00090083;
        public const uint FSCTL_GET_VOLUME_BITMAP = 0x0009006F;

        public const uint MEM_COMMIT = 0x1000;
        public const uint MEM_RESERVE = 0x2000;
        public const uint MEM_RELEASE = 0x8000;
        public const uint PAGE_READWRITE = 0x04;

        public const uint STORAGE_DEVICE_PROPERTY = 0;
        public const uint PropertyStandardQuery = 0;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern SafeFileHandle CreateFileW(
            string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes,
            uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool ReadFile(SafeFileHandle hFile, IntPtr lpBuffer, uint nNumberOfBytesToRead,
            out uint lpNumberOfBytesRead, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool WriteFile(SafeFileHandle hFile, IntPtr lpBuffer, uint nNumberOfBytesToWrite,
            out uint lpNumberOfBytesWritten, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool DeviceIoControl(SafeFileHandle hDevice, uint dwIoControlCode,
            IntPtr lpInBuffer, uint nInBufferSize, IntPtr lpOutBuffer, uint nOutBufferSize,
            out uint lpBytesReturned, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool DeviceIoControl(SafeFileHandle hDevice, uint dwIoControlCode,
            byte[] lpInBuffer, uint nInBufferSize, byte[] lpOutBuffer, uint nOutBufferSize,
            out uint lpBytesReturned, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool FlushFileBuffers(SafeFileHandle hFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetFilePointerEx(SafeFileHandle hFile, long liDistanceToMove, out long lpNewFilePointer, uint dwMoveMethod);

        public const uint FILE_BEGIN = 0;

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr VirtualAlloc(IntPtr lpAddress, UIntPtr dwSize, uint flAllocationType, uint flProtect);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool VirtualFree(IntPtr lpAddress, UIntPtr dwSize, uint dwFreeType);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern IntPtr FindFirstVolumeW(System.Text.StringBuilder lpszVolumeName, uint cchBufferLength);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool FindNextVolumeW(IntPtr hFindVolume, System.Text.StringBuilder lpszVolumeName, uint cchBufferLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool FindVolumeClose(IntPtr hFindVolume);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool GetVolumePathNamesForVolumeNameW(string lpszVolumeName,
            char[] lpszVolumePathNames, uint cchBufferLength, out uint lpcchReturnLength);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool GetVolumeInformationW(string lpRootPathName, System.Text.StringBuilder lpVolumeNameBuffer,
            uint nVolumeNameSize, out uint lpVolumeSerialNumber, out uint lpMaximumComponentLength,
            out uint lpFileSystemFlags, System.Text.StringBuilder lpFileSystemNameBuffer, uint nFileSystemNameSize);

        public static string GetErrorText(int code)
        {
            try { return new Win32Exception(code).Message; } catch { return "error " + code; }
        }

        public static void Throw(string what)
        {
            int err = Marshal.GetLastWin32Error();
            throw new IOException($"{what} 失败 (Win32 {err}: {GetErrorText(err)})");
        }
    }

    internal sealed class NativeBuffer : IDisposable
    {
        public IntPtr Pointer { get; private set; }
        public int Size { get; private set; }
        private bool _disposed;

        private NativeBuffer(IntPtr ptr, int size) { Pointer = ptr; Size = size; }

        public static NativeBuffer Allocate(int bytes)
        {
            IntPtr p = Native.VirtualAlloc(IntPtr.Zero, (UIntPtr)bytes, Native.MEM_COMMIT | Native.MEM_RESERVE, Native.PAGE_READWRITE);
            if (p == IntPtr.Zero) Native.Throw("VirtualAlloc");
            return new NativeBuffer(p, bytes);
        }

        public byte[] ToManaged(int length)
        {
            var arr = new byte[length];
            Marshal.Copy(Pointer, arr, 0, length);
            return arr;
        }

        public void FromManaged(byte[] src, int length)
        {
            Marshal.Copy(src, 0, Pointer, length);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (Pointer != IntPtr.Zero) Native.VirtualFree(Pointer, UIntPtr.Zero, Native.MEM_RELEASE);
            Pointer = IntPtr.Zero;
        }
    }

    internal sealed class BufferPool : IDisposable
    {
        private readonly NativeBuffer[] _buffers;
        private readonly System.Collections.Concurrent.ConcurrentBag<NativeBuffer> _free;
        private bool _disposed;

        public BufferPool(int count, int size)
        {
            _buffers = new NativeBuffer[count];
            _free = new System.Collections.Concurrent.ConcurrentBag<NativeBuffer>();
            for (int i = 0; i < count; i++) { _buffers[i] = NativeBuffer.Allocate(size); _free.Add(_buffers[i]); }
        }

        public NativeBuffer Rent() => _free.TryTake(out var b) ? b : throw new InvalidOperationException("buffer pool exhausted");
        public void Return(NativeBuffer b) { if (!_disposed) _free.Add(b); }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var b in _buffers) b.Dispose();
        }
    }
}
