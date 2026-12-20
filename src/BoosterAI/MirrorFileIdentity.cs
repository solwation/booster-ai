using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace BoosterAI;

/// <summary>
/// A reader keeps its screen handle across polls (#689). A rename or unlink leaves that handle readable even
/// when the path points to a new stream. Neither lengths nor timestamps reliably distinguish such replacements.
/// </summary>
internal static partial class MirrorFileIdentity
{
    // Linux x64/arm64 and Darwin with 64-bit inodes put st_dev first and st_ino at offset 8.
    // Darwin x64 selects the 64-bit layout with the $INODE64 symbols. Darwin arm64 uses it by default.
    [LibraryImport("libc", EntryPoint = "stat", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Stat(string path, Span<byte> buffer);

    [LibraryImport("libc", EntryPoint = "fstat")]
    private static partial int FStat(SafeFileHandle file, Span<byte> buffer);

    [LibraryImport("/usr/lib/libSystem.B.dylib", EntryPoint = "stat$INODE64", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int MacStat(string path, Span<byte> buffer);

    [LibraryImport("/usr/lib/libSystem.B.dylib", EntryPoint = "fstat$INODE64")]
    private static partial int MacFStat(SafeFileHandle file, Span<byte> buffer);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW")]
    private static partial uint FinalPath(SafeFileHandle file, Span<ushort> buffer, uint size, uint flags);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    private static partial int FileInfo(SafeFileHandle file, int kind, Span<byte> buffer, uint size);

    // A missing API or a file system without identity support falls back to opening by name on the next poll.
    internal static ReadOnlySpan<byte> Read(SafeFileHandle handle, string? path, Span<byte> buffer)
    {
        try { return ReadNative(handle, path, buffer); }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return []; }
    }

    private static ReadOnlySpan<byte> ReadNative(SafeFileHandle handle, string? path, Span<byte> buffer)
    {
        if (OperatingSystem.IsWindows())
        {
            // FILE_STANDARD_INFO.DeletePending follows two LARGE_INTEGERs and NumberOfLinks.
            Span<byte> info = stackalloc byte[24];
            if (FileInfo(handle, 1, info, (uint)info.Length) == 0 || info[20] != 0) return [];
            var chars = MemoryMarshal.Cast<byte, ushort>(buffer);
            // The current name follows renames. No drive mapping is needed, even for UNC paths.
            const uint volumeNameNone = 4;
            var length = FinalPath(handle, chars, (uint)chars.Length, volumeNameNone);
            return length < chars.Length ? buffer[..((int)length * 2)] : [];
        }
        if (RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64)) return [];
        var macX64 = OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.X64;
        var result = path is null
            ? macX64 ? MacFStat(handle, buffer) : FStat(handle, buffer)
            : macX64 ? MacStat(path, buffer) : Stat(path, buffer);
        if (result != 0) return [];
        // st_dev is 32 bits on Darwin. The next four bytes are mode and link count.
        if (OperatingSystem.IsMacOS()) buffer[4..8].Clear();
        return buffer[..16];
    }
}
