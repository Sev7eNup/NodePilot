using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace NodePilot.Scheduler.Sources;

/// <summary>
/// Identifies a file independently of its name and content, so a renamed file is recognized. The
/// creation time is part of it because some file servers reuse the index of a deleted file.
/// </summary>
internal readonly record struct FileIdentity(uint Volume, ulong Index, long CreationTime)
{
    private const uint FileReadAttributes = 0x80;
    private const uint ShareReadWriteDelete = 0x7;
    private const uint OpenExisting = 3;
    private const uint OpenReparsePoint = 0x00200000;

    /// <summary>
    /// Returns null when the file is gone or the file system has no index. The handle only reads
    /// attributes and shares everything, so it does not get in the way of other programs.
    /// </summary>
    public static FileIdentity? TryRead(string path)
    {
        using var handle = CreateFileW(
            path, FileReadAttributes, ShareReadWriteDelete, IntPtr.Zero, OpenExisting, OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info)) return null;
        var index = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
        return index == 0
            ? null
            : new FileIdentity(
                info.VolumeSerialNumber, index, ((long)info.CreationTimeHigh << 32) | info.CreationTimeLow);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation information);
}
