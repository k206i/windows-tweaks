using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// Copy, move and delete through the shell, which brings its own progress, name conflict and Recycle Bin handling;
// the clipboard uses the same formats as Explorer, so files travel between the two windows both ways
static class FileOperations
{
    const uint MoveFunction = 1;
    const uint CopyFunction = 2;
    const uint DeleteFunction = 3;
    const ushort RenameOnCollision = 0x8;
    const ushort NoConfirmation = 0x10;
    const ushort AllowUndo = 0x40;
    const int CopyEffect = 1;
    const int MoveEffect = 2;
    const string DropEffectFormat = "Preferred DropEffect";
    const int ClipboardRetries = 5;
    const int ClipboardRetryDelayMs = 100;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct FileOperation
    {
        public IntPtr Owner;
        public uint Function;
        public string From;
        public string To;
        public ushort Flags;
        [MarshalAs(UnmanagedType.Bool)] public bool IsAborted;
        public IntPtr NameMappings;
        public string ProgressTitle;
    }

    public struct ClipboardFiles
    {
        public List<string> Paths;
        public bool IsCut;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHFileOperation(ref FileOperation operation);

    // Returns 0 on success or when the user cancelled; the shell has already shown its own error dialog otherwise
    public static int Delete(IntPtr owner, IList<string> paths)
    {
        return Run(owner, DeleteFunction, paths, null, (ushort)(AllowUndo | NoConfirmation));
    }

    public static int Paste(IntPtr owner, ClipboardFiles files, string target)
    {
        bool isSameFolder = files.Paths.TrueForAll(path => string.Equals(Path.GetDirectoryName(path), target, StringComparison.OrdinalIgnoreCase));

        if (files.IsCut)
        {
            return isSameFolder ? 0 : Run(owner, MoveFunction, files.Paths, target, AllowUndo);
        }

        // A copy into its own folder gets "- Copy" names instead of a conflict dialog, like in Explorer
        return Run(owner, CopyFunction, files.Paths, target, (ushort)(AllowUndo | (isSameFolder ? RenameOnCollision : 0)));
    }

    static int Run(IntPtr owner, uint function, IList<string> paths, string target, ushort flags)
    {
        var operation = new FileOperation
        {
            Owner = owner,
            Function = function,
            From = string.Join("\0", paths) + "\0",
            To = target != null ? target + "\0" : null,
            Flags = flags,
        };
        int result = SHFileOperation(ref operation);

        return operation.IsAborted ? 0 : result;
    }

    // Must run on the UI thread: the clipboard needs STA
    public static void SetClipboard(IList<string> paths, bool isCut)
    {
        var files = new StringCollection();
        foreach (string path in paths)
        {
            files.Add(path);
        }

        var data = new DataObject();
        data.SetFileDropList(files);
        data.SetData(DropEffectFormat, new MemoryStream(BitConverter.GetBytes(isCut ? MoveEffect : CopyEffect)));
        Clipboard.SetDataObject(data, true, ClipboardRetries, ClipboardRetryDelayMs);
    }

    public static ClipboardFiles ReadClipboard()
    {
        var files = new ClipboardFiles { Paths = new List<string>() };

        try
        {
            if (!Clipboard.ContainsFileDropList())
            {
                return files;
            }

            foreach (string path in Clipboard.GetFileDropList())
            {
                files.Paths.Add(path);
            }

            var effect = Clipboard.GetData(DropEffectFormat) as MemoryStream;
            var bytes = new byte[4];
            files.IsCut = effect != null && effect.Read(bytes, 0, 4) == 4 && (BitConverter.ToInt32(bytes, 0) & MoveEffect) != 0;
        }
        catch (ExternalException)
        {
        }

        return files;
    }
}
