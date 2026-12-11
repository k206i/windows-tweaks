using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

// Folder contents for the browser, filtered the way Explorer is set up
static class ShellItems
{
    const string ExplorerAdvancedKey = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
    const uint TypeNameFlag = 0x400;
    const uint UseFileAttributesFlag = 0x10;
    const uint NormalFileAttribute = 0x80;
    const uint DirectoryAttribute = 0x10;
    static readonly Guid DownloadsFolderId = new Guid("374DE290-123F-4565-9164-39C4925E467B");
    static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    // Files whose icon or thumbnail belongs to the file itself rather than to its extension
    static readonly HashSet<string> OwnIconExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".exe", ".lnk", ".ico", ".url", ".cur", ".ani", ".scr", ".msc", ".appref-ms" };
    static readonly HashSet<string> ThumbnailExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".tif", ".tiff", ".heic", ".avif",
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".webm", ".m4v",
    };

    // Explorer never shows these extensions, whatever the setting says
    static readonly HashSet<string> NeverShownExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".lnk", ".url", ".appref-ms" };

    static readonly Dictionary<string, string> typeNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct FileInfoData
    {
        public IntPtr Icon;
        public int IconIndex;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SHGetFileInfo(string path, uint attributes, ref FileInfoData info, uint size, uint flags);
    [DllImport("shell32.dll")] static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, out IntPtr path);

    public static string DownloadsPath
    {
        get
        {
            IntPtr pointer;
            if (SHGetKnownFolderPath(DownloadsFolderId, 0, IntPtr.Zero, out pointer) != 0)
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            }

            string path = Marshal.PtrToStringUni(pointer);
            Marshal.FreeCoTaskMem(pointer);

            return path;
        }
    }

    static string[][] Favorites
    {
        get
        {
            return new[]
            {
                new[] { "Загрузки", DownloadsPath },
                new[] { "Projects", @"D:\Projects" },
                new[] { "Job", @"D:\job\repo" },
            };
        }
    }

    // Drive names come from the shell ("Local Disk (C:)"), so this must run on an STA thread
    public static Dictionary<string, object> GetRoots()
    {
        var favorites = new List<Dictionary<string, object>>();
        foreach (string[] favorite in Favorites)
        {
            if (Directory.Exists(favorite[1]))
            {
                favorites.Add(NewFolder(favorite[0], favorite[1]));
            }
        }

        var drives = new List<Dictionary<string, object>>();
        foreach (DriveInfo drive in DriveInfo.GetDrives())
        {
            if (drive.IsReady)
            {
                drives.Add(NewFolder(GetShellName(drive.Name), drive.Name));
            }
        }

        var roots = new Dictionary<string, object>();
        roots["favorites"] = favorites;
        roots["drives"] = drives;

        return roots;
    }

    public static List<Dictionary<string, object>> ListFolders(string path)
    {
        ExplorerSettings settings = ExplorerSettings.Read();
        var folders = new List<Dictionary<string, object>>();

        foreach (DirectoryInfo folder in new DirectoryInfo(path).EnumerateDirectories())
        {
            if (settings.IsVisible(folder.Attributes))
            {
                folders.Add(NewFolder(folder.Name, folder.FullName));
            }
        }

        return folders;
    }

    public static List<Dictionary<string, object>> ListFolder(string path)
    {
        ExplorerSettings settings = ExplorerSettings.Read();
        var items = new List<Dictionary<string, object>>();

        foreach (FileSystemInfo entry in new DirectoryInfo(path).EnumerateFileSystemInfos())
        {
            if (!settings.IsVisible(entry.Attributes))
            {
                continue;
            }

            bool isFolder = (entry.Attributes & FileAttributes.Directory) != 0;
            string extension = isFolder ? "" : entry.Extension;
            bool isNameWithoutExtension = !isFolder && (settings.IsExtensionHidden || NeverShownExtensions.Contains(extension));

            var item = new Dictionary<string, object>();
            item["name"] = isNameWithoutExtension ? Path.GetFileNameWithoutExtension(entry.Name) : entry.Name;
            item["path"] = entry.FullName;
            item["isFolder"] = isFolder;
            item["isHidden"] = (entry.Attributes & FileAttributes.Hidden) != 0;
            item["size"] = isFolder ? (object)null : ((FileInfo)entry).Length;
            item["modified"] = (entry.LastWriteTimeUtc - Epoch).TotalMilliseconds;
            item["type"] = GetTypeName(extension, isFolder);
            item["iconKey"] = GetIconKey(entry, extension, isFolder);
            item["hasThumbnail"] = ThumbnailExtensions.Contains(extension);
            items.Add(item);
        }

        return items;
    }

    static Dictionary<string, object> NewFolder(string name, string path)
    {
        var folder = new Dictionary<string, object>();
        folder["name"] = name;
        folder["path"] = path;

        return folder;
    }

    static string GetShellName(string path)
    {
        try
        {
            ShellIcons.IShellItem item = ShellIcons.CreateItem(path);

            try
            {
                return ShellIcons.GetDisplayName(item, 0);
            }
            finally
            {
                Marshal.ReleaseComObject(item);
            }
        }
        catch (Exception)
        {
            return path;
        }
    }

    // Plain files share one icon per extension; folders with desktop.ini and some file types draw their own
    static string GetIconKey(FileSystemInfo entry, string extension, bool isFolder)
    {
        if (isFolder)
        {
            return File.Exists(Path.Combine(entry.FullName, "desktop.ini")) ? entry.FullName : "folder";
        }

        return OwnIconExtensions.Contains(extension) ? entry.FullName : "ext:" + extension.ToLowerInvariant();
    }

    static string GetTypeName(string extension, bool isFolder)
    {
        string key = isFolder ? "\\folder" : extension;

        lock (typeNames)
        {
            string name;
            if (typeNames.TryGetValue(key, out name))
            {
                return name;
            }

            var info = new FileInfoData();
            SHGetFileInfo(isFolder ? "folder" : "file" + extension, isFolder ? DirectoryAttribute : NormalFileAttribute, ref info, (uint)Marshal.SizeOf(info), TypeNameFlag | UseFileAttributesFlag);
            name = info.TypeName ?? "";
            typeNames[key] = name;

            return name;
        }
    }

    struct ExplorerSettings
    {
        public bool IsHiddenShown;
        public bool IsProtectedShown;
        public bool IsExtensionHidden;

        public static ExplorerSettings Read()
        {
            return new ExplorerSettings
            {
                IsHiddenShown = Equals(Registry.GetValue(ExplorerAdvancedKey, "Hidden", 2), 1),
                IsProtectedShown = Equals(Registry.GetValue(ExplorerAdvancedKey, "ShowSuperHidden", 0), 1),
                IsExtensionHidden = !Equals(Registry.GetValue(ExplorerAdvancedKey, "HideFileExt", 1), 0),
            };
        }

        // Hidden files follow "Show hidden files"; hidden system files are the protected ones Explorer keeps out of sight
        public bool IsVisible(FileAttributes attributes)
        {
            bool isHidden = (attributes & FileAttributes.Hidden) != 0;
            bool isProtected = isHidden && (attributes & FileAttributes.System) != 0;

            return (!isHidden || IsHiddenShown) && (!isProtected || IsProtectedShown);
        }
    }
}
