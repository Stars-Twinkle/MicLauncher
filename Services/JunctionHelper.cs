using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace MicLauncher.Services;

/// <summary>
/// 通过 Win32 DeviceIoControl(FSCTL_SET_REPARSE_POINT) 创建 NTFS junction 目录链接。
/// 不经过 cmd.exe / mklink，避免版本名或路径中的 shell 元字符被解释为命令（命令注入）。
/// </summary>
internal static class JunctionHelper
{
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x1;
    private const uint FILE_SHARE_WRITE = 0x2;
    private const uint FILE_SHARE_DELETE = 0x4;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
    private const uint FSCTL_SET_REPARSE_POINT = 0x000900A4;
    private const uint IO_REPARSE_TAG_MOUNT_POINT = 0xA0000003;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes,
        uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice, uint dwIoControlCode, byte[] lpInBuffer, int nInBufferSize,
        IntPtr lpOutBuffer, int nOutBufferSize, out int lpBytesReturned, IntPtr lpOverlapped);

    /// <summary>在 linkPath 创建指向 targetPath（绝对目录）的 junction。成功返回 true。</summary>
    public static bool TryCreate(string linkPath, string targetPath)
    {
        try
        {
            var fullTarget = Path.GetFullPath(targetPath);
            if (!Directory.Exists(fullTarget)) return false;
            if (Directory.Exists(linkPath)) return true;
            var parent = Path.GetDirectoryName(linkPath);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            Directory.CreateDirectory(linkPath);

            using var handle = CreateFileW(
                linkPath, GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                IntPtr.Zero, OPEN_EXISTING,
                FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                TryDeleteEmptyDir(linkPath);
                return false;
            }

            var substitute = @"\??\" + fullTarget;
            var substituteBytes = Encoding.Unicode.GetBytes(substitute);
            var printBytes = Encoding.Unicode.GetBytes(fullTarget);
            // REPARSE_DATA_BUFFER: 8 字节头 + MountPointReparseBuffer（8 字节头 + SubstituteName + NUL + PrintName + NUL）
            var dataLen = 8 + substituteBytes.Length + 2 + printBytes.Length + 2;
            var buf = new byte[8 + dataLen];
            BitConverter.GetBytes(IO_REPARSE_TAG_MOUNT_POINT).CopyTo(buf, 0);
            BitConverter.GetBytes((ushort)dataLen).CopyTo(buf, 4);
            BitConverter.GetBytes((ushort)0).CopyTo(buf, 6);
            BitConverter.GetBytes((ushort)0).CopyTo(buf, 8);                                   // SubstituteNameOffset
            BitConverter.GetBytes((ushort)substituteBytes.Length).CopyTo(buf, 10);             // SubstituteNameLength
            BitConverter.GetBytes((ushort)(substituteBytes.Length + 2)).CopyTo(buf, 12);       // PrintNameOffset
            BitConverter.GetBytes((ushort)printBytes.Length).CopyTo(buf, 14);                  // PrintNameLength
            substituteBytes.CopyTo(buf, 16);
            printBytes.CopyTo(buf, 16 + substituteBytes.Length + 2);

            var ok = DeviceIoControl(handle, FSCTL_SET_REPARSE_POINT, buf, buf.Length, IntPtr.Zero, 0, out _, IntPtr.Zero);
            if (!ok)
            {
                TryDeleteEmptyDir(linkPath);
                return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteEmptyDir(string path)
    {
        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
                Directory.Delete(path);
        }
        catch
        {
        }
    }
}
