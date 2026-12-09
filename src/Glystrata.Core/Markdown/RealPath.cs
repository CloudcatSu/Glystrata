using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Glystrata.Core.Markdown;

/// <summary>
/// Resolves a path to the real location Windows ends up at, following symbolic links and junctions
/// on every component (File/FileSystemInfo.ResolveLinkTarget only follows the last one).
/// The kernel does the walking: open the path and ask the handle for its final path.
/// </summary>
internal static class RealPath
{
    private const uint FileFlagBackupSemantics = 0x02000000; // required to open directories
    private const uint FileShareAll = 0x7; // read | write | delete: never block other programs
    private const uint OpenExisting = 3;

    /// <returns>False when the path is missing, inaccessible or cannot be resolved; never throws.</returns>
    public static bool TryResolve(string path, out string realPath)
    {
        realPath = string.Empty;
        try
        {
            using var handle = CreateFileW(path, 0, FileShareAll, IntPtr.Zero, OpenExisting, FileFlagBackupSemantics, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                return false;
            }

            var buffer = new StringBuilder(512);
            var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
            if (length >= buffer.Capacity)
            {
                buffer.EnsureCapacity((int)length + 1);
                length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
            }

            if (length == 0 || length >= buffer.Capacity)
            {
                return false;
            }

            realPath = StripExtendedPrefix(buffer.ToString());
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    private static string StripExtendedPrefix(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal))
        {
            return @"\\" + path[8..];
        }

        return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle file, StringBuilder filePath, uint filePathLength, uint flags);
}
