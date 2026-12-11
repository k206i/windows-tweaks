using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

static class TaskbarUngroup
{
    const string Mark = ".ug.";
    const string LegacyMark = ".ungrouped.";
    const uint EventObjectShow = 0x8002;
    const uint ProcessQueryLimitedInformation = 0x1000;

    [StructLayout(LayoutKind.Sequential)] struct PropertyKey { public Guid FmtId; public uint Pid; }
    [StructLayout(LayoutKind.Explicit, Size = 24)] struct PropVariant { [FieldOffset(0)] public ushort Vt; [FieldOffset(8)] public IntPtr Ptr; }
    [StructLayout(LayoutKind.Sequential)] struct Msg { public IntPtr Hwnd; public uint Message; public IntPtr WParam; public IntPtr LParam; public uint Time; public int X; public int Y; }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        int GetCount(out uint count);
        int GetAt(uint index, out PropertyKey key);
        int GetValue(ref PropertyKey key, out PropVariant value);
        int SetValue(ref PropertyKey key, ref PropVariant value);
        int Commit();
    }

    delegate bool EnumProc(IntPtr hwnd, IntPtr param);
    delegate void WinEventProc(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);
    delegate void TimerProc(IntPtr hwnd, uint message, UIntPtr id, uint time);

    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc callback, IntPtr param);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr hwnd);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr module, WinEventProc callback, uint pid, uint thread, uint flags);
    [DllImport("user32.dll")] static extern UIntPtr SetTimer(IntPtr hwnd, UIntPtr id, uint interval, TimerProc callback);
    [DllImport("user32.dll")] static extern int GetMessage(out Msg msg, IntPtr hwnd, uint filterMin, uint filterMax);
    [DllImport("user32.dll")] static extern IntPtr DispatchMessage(ref Msg msg);
    [DllImport("shell32.dll")] static extern int SHGetPropertyStoreForWindow(IntPtr hwnd, ref Guid riid, out IPropertyStore store);
    [DllImport("ole32.dll")] static extern int PropVariantClear(ref PropVariant value);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder path, ref uint size);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint PrivateExtractIcons(string file, int index, int width, int height, IntPtr[] icons, uint[] ids, uint count, uint flags);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr icon);

    static readonly string IconCacheFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TaskbarUngroup", "icons");

    static readonly Guid AppUserModelFormat = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
    static PropertyKey relaunchCommandKey = new PropertyKey { FmtId = AppUserModelFormat, Pid = 2 };
    static PropertyKey relaunchIconKey = new PropertyKey { FmtId = AppUserModelFormat, Pid = 3 };
    static PropertyKey relaunchNameKey = new PropertyKey { FmtId = AppUserModelFormat, Pid = 4 };
    static PropertyKey appIdKey = new PropertyKey { FmtId = AppUserModelFormat, Pid = 5 };
    static WinEventProc onWindowShown = OnWindowShown;
    static TimerProc onTimer = OnTimer;

    static void Main()
    {
        bool isFirstInstance;
        using (new Mutex(true, "TaskbarUngroup", out isFirstInstance))
        {
            if (!isFirstInstance)
            {
                return;
            }

            SetWinEventHook(EventObjectShow, EventObjectShow, IntPtr.Zero, onWindowShown, 0, 0, 0);
            SetTimer(IntPtr.Zero, UIntPtr.Zero, 1000, onTimer);
            EnumWindows(Ungroup, IntPtr.Zero);

            Msg msg;
            while (GetMessage(out msg, IntPtr.Zero, 0, 0) > 0)
            {
                DispatchMessage(ref msg);
            }
        }
    }

    static void OnWindowShown(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (idObject == 0 && idChild == 0)
        {
            Ungroup(hwnd, IntPtr.Zero);
        }
    }

    static void OnTimer(IntPtr hwnd, uint message, UIntPtr id, uint time)
    {
        EnumWindows(Ungroup, IntPtr.Zero);
    }

    static bool Ungroup(IntPtr hwnd, IntPtr param)
    {
        bool isTaskbarWindow = IsWindowVisible(hwnd)
            && GetWindow(hwnd, 4) == IntPtr.Zero
            && (GetWindowLong(hwnd, -20) & 0x80) == 0
            && GetWindowTextLength(hwnd) > 0;

        if (!isTaskbarWindow)
        {
            return true;
        }

        try
        {
            Guid iid = typeof(IPropertyStore).GUID;
            IPropertyStore store;
            if (SHGetPropertyStoreForWindow(hwnd, ref iid, out store) != 0)
            {
                return true;
            }

            string appId = GetString(store, appIdKey) ?? "app";
            bool isMarked = appId.Contains(Mark);
            string currentIcon = GetString(store, relaunchIconKey);

            // Without a relaunch icon the taskbar asks the window itself and leaves the button blank if the window is busy
            string exePath = GetProcessPath(hwnd);
            bool canSetIcon = exePath != null
                && (currentIcon == null || IsOwnIcon(currentIcon, exePath))
                && !string.Equals(Path.GetFileName(exePath), "ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase);
            string iconResource = canSetIcon ? GetIconResource(exePath) : null;
            bool isIconOutdated = canSetIcon && !string.Equals(currentIcon, iconResource, StringComparison.OrdinalIgnoreCase);

            if (!isMarked || isIconOutdated)
            {
                int markIndex = appId.IndexOf(isMarked ? Mark : LegacyMark, StringComparison.Ordinal);
                string baseId = markIndex >= 0 ? appId.Substring(0, markIndex) : appId;

                if (canSetIcon)
                {
                    SetString(store, relaunchCommandKey, "\"" + exePath + "\"");
                    SetString(store, relaunchNameKey, GetDisplayName(exePath));
                    SetString(store, relaunchIconKey, iconResource);
                }

                // The taskbar reads relaunch properties only when a button is created, so the id must actually change
                string newId = baseId + Mark + hwnd.ToInt64();
                SetString(store, appIdKey, newId == appId ? newId + ".r" : newId);
                store.Commit();
            }

            Marshal.ReleaseComObject(store);
        }
        catch (Exception)
        {
        }

        return true;
    }

    static string GetString(IPropertyStore store, PropertyKey key)
    {
        PropVariant value;
        if (store.GetValue(ref key, out value) != 0)
        {
            return null;
        }

        string result = value.Vt == 31 ? Marshal.PtrToStringUni(value.Ptr) : null;
        PropVariantClear(ref value);

        return string.IsNullOrEmpty(result) ? null : result;
    }

    static void SetString(IPropertyStore store, PropertyKey key, string text)
    {
        var value = new PropVariant { Vt = 31, Ptr = Marshal.StringToCoTaskMemUni(text) };
        store.SetValue(ref key, ref value);
        Marshal.FreeCoTaskMem(value.Ptr);
    }

    static string GetProcessPath(IntPtr hwnd)
    {
        uint pid;
        GetWindowThreadProcessId(hwnd, out pid);
        IntPtr process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (process == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var path = new StringBuilder(1024);
            uint size = (uint)path.Capacity;

            return QueryFullProcessImageName(process, 0, path, ref size) ? path.ToString() : null;
        }
        finally
        {
            CloseHandle(process);
        }
    }

    static bool IsOwnIcon(string icon, string exePath)
    {
        return string.Equals(icon, exePath + ",0", StringComparison.OrdinalIgnoreCase)
            || icon.StartsWith(IconCacheFolder, StringComparison.OrdinalIgnoreCase);
    }

    // Icons read straight from an exe get lost on some desktop switches, a cached .ico stays put
    static string GetIconResource(string exePath)
    {
        string hash = (exePath.ToLowerInvariant().GetHashCode() & 0x7FFFFFFF).ToString("x");
        string iconPath = Path.Combine(IconCacheFolder, Path.GetFileNameWithoutExtension(exePath) + "-" + hash + ".ico");

        return File.Exists(iconPath) || SaveIcon(exePath, iconPath) ? iconPath + ",0" : exePath + ",0";
    }

    // Writes a single 256x256 PNG-compressed entry, the format Windows uses for large icons
    static bool SaveIcon(string exePath, string iconPath)
    {
        var icons = new IntPtr[1];
        if (PrivateExtractIcons(exePath, 0, 256, 256, icons, null, 1, 0) == 0 || icons[0] == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            using (Bitmap bitmap = Icon.FromHandle(icons[0]).ToBitmap())
            using (var png = new MemoryStream())
            {
                bitmap.Save(png, ImageFormat.Png);
                byte[] data = png.ToArray();
                Directory.CreateDirectory(IconCacheFolder);

                using (var writer = new BinaryWriter(File.Create(iconPath)))
                {
                    writer.Write((ushort)0);
                    writer.Write((ushort)1);
                    writer.Write((ushort)1);
                    writer.Write((byte)0);
                    writer.Write((byte)0);
                    writer.Write((byte)0);
                    writer.Write((byte)0);
                    writer.Write((ushort)1);
                    writer.Write((ushort)32);
                    writer.Write((uint)data.Length);
                    writer.Write((uint)22);
                    writer.Write(data);
                }
            }

            return true;
        }
        finally
        {
            DestroyIcon(icons[0]);
        }
    }

    static string GetDisplayName(string exePath)
    {
        string description = FileVersionInfo.GetVersionInfo(exePath).FileDescription;

        return string.IsNullOrWhiteSpace(description) ? Path.GetFileNameWithoutExtension(exePath) : description.Trim();
    }
}
