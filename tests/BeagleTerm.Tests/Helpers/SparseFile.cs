using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace BeagleTerm.Tests.Helpers;

/// <summary>A file of any length that takes no disk space until something is written to it.</summary>
internal static partial class SparseFile
{
    public static FileStream Create(string path, long length)
    {
        var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite);
        // On Unix a longer length is a hole already; NTFS reserves the space unless the file is marked.
        if (OperatingSystem.IsWindows()
            && !DeviceIoControl(file.SafeFileHandle, SetSparse, 0, 0, 0, 0, out _, 0))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        file.SetLength(length);
        return file;
    }

    private const uint SetSparse = 0x000900C4;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, nint input, uint inputLength,
        nint output, uint outputLength, out uint returned, nint overlapped);
}
