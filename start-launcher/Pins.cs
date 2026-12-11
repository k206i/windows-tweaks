using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Web.Script.Serialization;

public static class Pins
{
    const int IconSize = 96;
    const int IconOnly = 0x4;

    [StructLayout(LayoutKind.Sequential)] struct NativeSize { public int Width; public int Height; }
    [StructLayout(LayoutKind.Sequential)] struct NativeBitmap { public int Type; public int Width; public int Height; public int WidthBytes; public ushort Planes; public ushort BitsPixel; public IntPtr Bits; }
    [StructLayout(LayoutKind.Sequential)] struct BitmapInfoHeader { public uint Size; public int Width; public int Height; public ushort Planes; public ushort BitCount; public uint Compression; public uint SizeImage; public int XPelsPerMeter; public int YPelsPerMeter; public uint ClrUsed; public uint ClrImportant; }
    [StructLayout(LayoutKind.Sequential)] struct DibSection { public NativeBitmap Bm; public BitmapInfoHeader Bmih; public uint Bitfield0; public uint Bitfield1; public uint Bitfield2; public IntPtr Section; public uint Offset; }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItem
    {
        void BindToHandler(IntPtr bindContext, ref Guid handler, ref Guid riid, out IntPtr result);
        void GetParent(out IShellItem parent);
        void GetDisplayName(uint form, out IntPtr name);
        void GetAttributes(uint mask, out uint attributes);
        void Compare(IShellItem other, uint hint, out int order);
    }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(NativeSize size, int flags, out IntPtr hbitmap);
    }

    [ComImport, Guid("70629033-e363-4a28-a567-0db78006e6d7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IEnumShellItems
    {
        [PreserveSig] int Next(uint count, out IShellItem item, out uint fetched);
        void Skip(uint count);
        void Reset();
        void Clone(out IEnumShellItems copy);
    }

    static readonly Guid EnumItemsHandler = new Guid("94f60519-2850-4924-aa5a-d15e84868039");
    static readonly Guid PropertyStoreHandler = new Guid("0384e1a4-1523-439c-a4c8-ab911052f586");
    static DockNative.PropertyKey linkTargetKey = new DockNative.PropertyKey { FmtId = new Guid("B9B4B3FC-2B51-4A42-B5D8-324146AFCF25"), Pid = 2 };
    const uint ParentRelativeParsing = 0x80018001;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    static extern void SHCreateItemFromParsingName(string path, IntPtr bindContext, [MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IShellItem item);
    [DllImport("gdi32.dll")] static extern int GetObject(IntPtr handle, int size, out DibSection section);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr handle);

    // Must be called on an STA thread: some shell folders (AppsFolder) refuse MTA callers
    public static List<Dictionary<string, object>> Load(string layoutPath)
    {
        var startInfo = new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"Export-StartLayout -Path '" + layoutPath + "'\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using (Process process = Process.Start(startInfo))
        {
            process.WaitForExit(15000);
        }

        var layout = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(layoutPath));
        var pins = new List<Dictionary<string, object>>();

        foreach (object value in (IEnumerable)layout["pinnedList"])
        {
            var entry = (Dictionary<string, object>)value;
            string link = entry.ContainsKey("desktopAppLink") ? Environment.ExpandEnvironmentVariables((string)entry["desktopAppLink"]) : null;
            string appId = entry.ContainsKey("packagedAppId") ? (string)entry["packagedAppId"] : entry.ContainsKey("desktopAppId") ? (string)entry["desktopAppId"] : null;
            string parsingName = link ?? (appId != null ? @"shell:AppsFolder\" + appId : null);

            if (parsingName == null)
            {
                continue;
            }

            try
            {
                IShellItem item;
                SHCreateItemFromParsingName(parsingName, IntPtr.Zero, typeof(IShellItem).GUID, out item);

                var pin = new Dictionary<string, object>();
                pin["name"] = GetName(item);
                pin["icon"] = GetIcon(item);
                pin["target"] = link ?? "explorer.exe";
                pin["args"] = link != null ? null : parsingName;
                pins.Add(pin);

                Marshal.ReleaseComObject(item);
            }
            catch (Exception)
            {
            }
        }

        return pins;
    }

    // Same icon source as the pinned tiles, for any file path or shell:AppsFolder item; must run on an STA thread
    public static string GetIcon(string parsingName)
    {
        try
        {
            IShellItem item;
            SHCreateItemFromParsingName(parsingName, IntPtr.Zero, typeof(IShellItem).GUID, out item);

            try
            {
                return GetIcon(item);
            }
            finally
            {
                Marshal.ReleaseComObject(item);
            }
        }
        catch (Exception)
        {
            return null;
        }
    }

    // The same list as All apps in the native Start; icons are cached by app id between loads. Must run on an STA thread
    public static List<Dictionary<string, object>> LoadAllApps(Dictionary<string, string> iconCache)
    {
        var apps = new List<Dictionary<string, object>>();
        IShellItem folder;
        SHCreateItemFromParsingName("shell:AppsFolder", IntPtr.Zero, typeof(IShellItem).GUID, out folder);

        Guid handler = EnumItemsHandler;
        Guid enumId = typeof(IEnumShellItems).GUID;
        IntPtr enumPointer;
        folder.BindToHandler(IntPtr.Zero, ref handler, ref enumId, out enumPointer);
        var items = (IEnumShellItems)Marshal.GetObjectForIUnknown(enumPointer);
        Marshal.Release(enumPointer);

        try
        {
            IShellItem item;
            uint fetched;
            while (items.Next(1, out item, out fetched) == 0 && fetched == 1)
            {
                try
                {
                    string parsingName = @"shell:AppsFolder\" + GetDisplayName(item, ParentRelativeParsing);
                    string icon;
                    if (!iconCache.TryGetValue(parsingName, out icon))
                    {
                        icon = GetIcon(item);
                        iconCache[parsingName] = icon;
                    }

                    var app = new Dictionary<string, object>();
                    app["name"] = GetName(item);
                    app["icon"] = icon;
                    app["target"] = "explorer.exe";
                    app["args"] = parsingName;
                    app["canRunAsAdmin"] = IsDesktopApp(item);
                    apps.Add(app);
                }
                catch (Exception)
                {
                }
                finally
                {
                    Marshal.ReleaseComObject(item);
                }
            }
        }
        finally
        {
            Marshal.ReleaseComObject(items);
            Marshal.ReleaseComObject(folder);
        }

        return apps;
    }

    // Entries that point at an exe are desktop apps and offer Run as administrator; Store apps and documents do not
    static bool IsDesktopApp(IShellItem item)
    {
        try
        {
            Guid handler = PropertyStoreHandler;
            Guid storeId = typeof(DockNative.IPropertyStore).GUID;
            IntPtr storePointer;
            item.BindToHandler(IntPtr.Zero, ref handler, ref storeId, out storePointer);
            var store = (DockNative.IPropertyStore)Marshal.GetObjectForIUnknown(storePointer);
            Marshal.Release(storePointer);

            try
            {
                DockNative.PropVariant value;
                store.GetValue(ref linkTargetKey, out value);
                string target = value.Vt == 31 ? Marshal.PtrToStringUni(value.Ptr) : null;
                DockNative.PropVariantClear(ref value);

                return target != null && target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                Marshal.ReleaseComObject(store);
            }
        }
        catch (Exception)
        {
            return false;
        }
    }

    static string GetName(IShellItem item)
    {
        return GetDisplayName(item, 0);
    }

    static string GetDisplayName(IShellItem item, uint form)
    {
        IntPtr name;
        item.GetDisplayName(form, out name);
        string result = Marshal.PtrToStringUni(name);
        Marshal.FreeCoTaskMem(name);

        return result;
    }

    static string GetIcon(IShellItem item)
    {
        IntPtr hbitmap;
        if (((IShellItemImageFactory)item).GetImage(new NativeSize { Width = IconSize, Height = IconSize }, IconOnly, out hbitmap) != 0)
        {
            return null;
        }

        try
        {
            using (Bitmap bitmap = ToBitmap(hbitmap))
            using (var stream = new MemoryStream())
            {
                bitmap.Save(stream, ImageFormat.Png);
                return "data:image/png;base64," + Convert.ToBase64String(stream.ToArray());
            }
        }
        finally
        {
            DeleteObject(hbitmap);
        }
    }

    // Image.FromHbitmap drops the alpha channel, so 32-bit DIB pixels are copied by hand
    static Bitmap ToBitmap(IntPtr hbitmap)
    {
        DibSection dib;
        GetObject(hbitmap, Marshal.SizeOf(typeof(DibSection)), out dib);

        if (dib.Bm.Bits == IntPtr.Zero || dib.Bm.BitsPixel != 32)
        {
            return Image.FromHbitmap(hbitmap);
        }

        int width = dib.Bm.Width;
        int height = dib.Bm.Height;
        bool isTopDown = dib.Bmih.Height < 0;
        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
        BitmapData data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
        var row = new byte[width * 4];

        for (int y = 0; y < height; y++)
        {
            int sourceRow = isTopDown ? y : height - 1 - y;
            Marshal.Copy(dib.Bm.Bits + sourceRow * dib.Bm.WidthBytes, row, 0, row.Length);
            Marshal.Copy(row, 0, data.Scan0 + y * data.Stride, row.Length);
        }

        bitmap.UnlockBits(data);

        return bitmap;
    }
}
