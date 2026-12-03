using System.Runtime.InteropServices;

namespace ComfySearch.Core;

public static class FileAvailability
{
    private const uint WindowsRecallOnOpen = 0x00040000;
    private const uint WindowsRecallOnDataAccess = 0x00400000;

    public static bool IsOnlineOnly(string path, FileAttributes attributes) =>
        (attributes & FileAttributes.Offline) != 0 ||
        (OperatingSystem.IsWindows() && ((uint)attributes & (WindowsRecallOnOpen | WindowsRecallOnDataAccess)) != 0) ||
        IsMacPlaceholder(path);

    public static bool CanReadContent(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            return !IsOnlineOnly(path, attributes) && (attributes & FileAttributes.ReparsePoint) == 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Darwin's getattrlist reads file metadata without opening the file or downloading a cloud placeholder.
    public static bool IsMacPlaceholder(string path)
    {
        if (!OperatingSystem.IsMacOS())
            return false;

        var requested = new AttributeList { BitmapCount = 5, Common = 0x00040000 }; // ATTR_CMN_FLAGS
        return GetAttributes(path, ref requested, out var result, (nuint)Marshal.SizeOf<FileFlags>(), 0) == 0 &&
            (result.Flags & 0x40000000) != 0; // SF_DATALESS
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeList
    {
        public ushort BitmapCount, Reserved;
        public uint Common, Volume, Directory, File, Fork;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileFlags
    {
        public uint Length, Flags;
    }

    [DllImport("libSystem.B.dylib", EntryPoint = "getattrlist")]
    private static extern int GetAttributes([MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        ref AttributeList requested, out FileFlags result, nuint size, nuint options);
}
