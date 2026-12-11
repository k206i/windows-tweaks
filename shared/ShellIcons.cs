using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

// Shell items and their pictures, shared by StartLauncher and FileBrowser; the shell wants an STA thread for them
public static class ShellIcons
{
    public const int IconOnly = 0x4;
    public const int ThumbnailOrIcon = 0x0;

    [StructLayout(LayoutKind.Sequential)] struct NativeSize { public int Width; public int Height; }
    [StructLayout(LayoutKind.Sequential)] struct NativeBitmap { public int Type; public int Width; public int Height; public int WidthBytes; public ushort Planes; public ushort BitsPixel; public IntPtr Bits; }
    [StructLayout(LayoutKind.Sequential)] struct BitmapInfoHeader { public uint Size; public int Width; public int Height; public ushort Planes; public ushort BitCount; public uint Compression; public uint SizeImage; public int XPelsPerMeter; public int YPelsPerMeter; public uint ClrUsed; public uint ClrImportant; }
    [StructLayout(LayoutKind.Sequential)] struct DibSection { public NativeBitmap Bm; public BitmapInfoHeader Bmih; public uint Bitfield0; public uint Bitfield1; public uint Bitfield2; public IntPtr Section; public uint Offset; }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IShellItem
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

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    static extern void SHCreateItemFromParsingName(string path, IntPtr bindContext, [MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IShellItem item);
    [StructLayout(LayoutKind.Sequential)] struct BitmapInfo { public BitmapInfoHeader Header; public uint Colors; }

    [DllImport("gdi32.dll")] static extern int GetObject(IntPtr handle, int size, out DibSection section);
    [DllImport("gdi32.dll")] static extern int GetDIBits(IntPtr dc, IntPtr hbitmap, uint start, uint lines, [Out] byte[] bits, ref BitmapInfo info, uint usage);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr handle);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);

    public static IShellItem CreateItem(string parsingName)
    {
        IShellItem item;
        SHCreateItemFromParsingName(parsingName, IntPtr.Zero, typeof(IShellItem).GUID, out item);

        return item;
    }

    public static string GetDisplayName(IShellItem item, uint form)
    {
        IntPtr name;
        item.GetDisplayName(form, out name);
        string result = Marshal.PtrToStringUni(name);
        Marshal.FreeCoTaskMem(name);

        return result;
    }

    // A PNG data URL of the icon or thumbnail of any path or shell: item, or null when the shell has none
    public static string GetImage(string parsingName, int size, int flags)
    {
        try
        {
            IShellItem item = CreateItem(parsingName);

            try
            {
                return GetImage(item, size, flags);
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

    public static string GetImage(IShellItem item, int size, int flags)
    {
        IntPtr hbitmap;
        if (((IShellItemImageFactory)item).GetImage(new NativeSize { Width = size, Height = size }, flags, out hbitmap) != 0)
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

    // Image.FromHbitmap drops the alpha channel, so the pixels are read with GetDIBits as top-down 32-bit rows:
    // GDI knows the real row order, while the header of thumbnail bitmaps reports it wrong.
    // Photo thumbnails often come with an empty alpha channel and are then drawn opaque
    static Bitmap ToBitmap(IntPtr hbitmap)
    {
        DibSection dib;
        GetObject(hbitmap, Marshal.SizeOf(typeof(DibSection)), out dib);

        int width = dib.Bm.Width;
        int height = Math.Abs(dib.Bm.Height);
        var info = new BitmapInfo { Header = new BitmapInfoHeader { Size = (uint)Marshal.SizeOf(typeof(BitmapInfoHeader)), Width = width, Height = -height, Planes = 1, BitCount = 32 } };
        var pixels = new byte[width * 4 * height];
        bool hasAlpha = false;

        IntPtr dc = GetDC(IntPtr.Zero);
        try
        {
            if (GetDIBits(dc, hbitmap, 0, (uint)height, pixels, ref info, 0) == 0)
            {
                return Image.FromHbitmap(hbitmap);
            }
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, dc);
        }

        for (int i = 3; i < pixels.Length && !hasAlpha; i += 4)
        {
            hasAlpha = pixels[i] != 0;
        }

        var bitmap = new Bitmap(width, height, hasAlpha ? PixelFormat.Format32bppPArgb : PixelFormat.Format32bppRgb);
        BitmapData data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, bitmap.PixelFormat);

        for (int y = 0; y < height; y++)
        {
            Marshal.Copy(pixels, y * width * 4, data.Scan0 + y * data.Stride, width * 4);
        }

        bitmap.UnlockBits(data);

        return bitmap;
    }
}
