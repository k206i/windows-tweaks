using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Web.Script.Serialization;

public static class Pins
{
    const int IconSize = 96;

    [ComImport, Guid("70629033-e363-4a28-a567-0db78006e6d7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IEnumShellItems
    {
        [PreserveSig] int Next(uint count, out ShellIcons.IShellItem item, out uint fetched);
        void Skip(uint count);
        void Reset();
        void Clone(out IEnumShellItems copy);
    }

    static readonly Guid EnumItemsHandler = new Guid("94f60519-2850-4924-aa5a-d15e84868039");
    static readonly Guid PropertyStoreHandler = new Guid("0384e1a4-1523-439c-a4c8-ab911052f586");
    static DockNative.PropertyKey linkTargetKey = new DockNative.PropertyKey { FmtId = new Guid("B9B4B3FC-2B51-4A42-B5D8-324146AFCF25"), Pid = 2 };
    const uint ParentRelativeParsing = 0x80018001;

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
                ShellIcons.IShellItem item = ShellIcons.CreateItem(parsingName);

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
        return ShellIcons.GetImage(parsingName, IconSize, ShellIcons.IconOnly);
    }

    // The same list as All apps in the native Start; icons are cached by app id between loads. Must run on an STA thread
    public static List<Dictionary<string, object>> LoadAllApps(Dictionary<string, string> iconCache)
    {
        var apps = new List<Dictionary<string, object>>();
        ShellIcons.IShellItem folder = ShellIcons.CreateItem("shell:AppsFolder");

        Guid handler = EnumItemsHandler;
        Guid enumId = typeof(IEnumShellItems).GUID;
        IntPtr enumPointer;
        folder.BindToHandler(IntPtr.Zero, ref handler, ref enumId, out enumPointer);
        var items = (IEnumShellItems)Marshal.GetObjectForIUnknown(enumPointer);
        Marshal.Release(enumPointer);

        try
        {
            ShellIcons.IShellItem item;
            uint fetched;
            while (items.Next(1, out item, out fetched) == 0 && fetched == 1)
            {
                try
                {
                    string parsingName = @"shell:AppsFolder\" + ShellIcons.GetDisplayName(item, ParentRelativeParsing);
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
    static bool IsDesktopApp(ShellIcons.IShellItem item)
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

    static string GetName(ShellIcons.IShellItem item)
    {
        return ShellIcons.GetDisplayName(item, 0);
    }

    static string GetIcon(ShellIcons.IShellItem item)
    {
        return ShellIcons.GetImage(item, IconSize, ShellIcons.IconOnly);
    }
}
