using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

static class FileBrowser
{
    const string PagePath = @"D:\Projects\windows-tweaks\file-browser-page\index.html";

    [STAThread]
    static void Main(string[] args)
    {
        NativeMethods.SetProcessDpiAwarenessContext(new IntPtr(-4));
        Application.EnableVisualStyles();

        string startPath = args.Length > 0 && Directory.Exists(args[0]) ? Path.GetFullPath(args[0]) : ShellItems.DownloadsPath;
        Application.Run(new BrowserForm(PagePath, startPath));
    }
}

class BrowserForm : Form
{
    const int WidthDip = 1200;
    const int HeightDip = 800;
    const int DwmUseImmersiveDarkMode = 20;
    const int ChangeDelayMs = 300;
    const int CancelledByUser = 1223;
    const int WmClipboardUpdate = 0x031D;

    static readonly Color Background = Color.FromArgb(32, 32, 32);

    readonly string pagePath;
    readonly string pageFolderUri;
    readonly string startPath;
    readonly WebView2 webView = new WebView2();
    readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
    readonly IconWorker iconWorker;
    readonly System.Windows.Forms.Timer changeTimer = new System.Windows.Forms.Timer { Interval = ChangeDelayMs };

    FileSystemWatcher watcher;
    string watchedPath;

    public BrowserForm(string pagePath, string startPath)
    {
        this.pagePath = pagePath;
        this.startPath = startPath;
        pageFolderUri = new Uri(Path.GetDirectoryName(pagePath) + Path.DirectorySeparatorChar).AbsoluteUri;

        Text = "Файлы";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        StartPosition = FormStartPosition.WindowsDefaultLocation;
        BackColor = Background;

        webView.Dock = DockStyle.Fill;
        webView.DefaultBackgroundColor = Background;
        Controls.Add(webView);

        iconWorker = new IconWorker(delegate (int size, Dictionary<string, string> images)
        {
            BeginInvoke(new Action(delegate { Post("icons", new Dictionary<string, object> { { "size", size }, { "icons", images } }); }));
        });
        changeTimer.Tick += OnChangeTimer;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);

        int isDark = 1;
        NativeMethods.DwmSetWindowAttribute(Handle, DwmUseImmersiveDarkMode, ref isDark, 4);

        int dpi = (int)NativeMethods.GetDpiForWindow(Handle);
        Size = new Size(WidthDip * dpi / 96, HeightDip * dpi / 96);
        NativeMethods.AddClipboardFormatListener(Handle);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmClipboardUpdate)
        {
            PostClipboard();
        }

        base.WndProc(ref m);
    }

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);

        string dataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FileBrowser");
        CoreWebView2Environment environment = await CoreWebView2Environment.CreateAsync(null, dataFolder);
        await webView.EnsureCoreWebView2Async(environment);
        webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
        webView.CoreWebView2.WebMessageReceived += OnWebMessage;
        webView.CoreWebView2.Navigate(new Uri(pagePath).AbsoluteUri);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        NativeMethods.RemoveClipboardFormatListener(Handle);
        StopWatching();
        base.OnFormClosed(e);
    }

    void Post(string eventName, Dictionary<string, object> message)
    {
        if (webView.CoreWebView2 == null)
        {
            return;
        }

        message["event"] = eventName;
        webView.CoreWebView2.PostWebMessageAsJson(json.Serialize(message));
    }

    void OnWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!e.Source.StartsWith(pageFolderUri, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Dictionary<string, object> message;
        try
        {
            message = json.Deserialize<Dictionary<string, object>>(e.WebMessageAsJson);
        }
        catch (Exception)
        {
            return;
        }

        string action = message.ContainsKey("action") ? message["action"] as string : null;
        string path = message.ContainsKey("path") ? message["path"] as string : null;

        if (action == "ready")
        {
            var init = new Dictionary<string, object>();
            init["startPath"] = startPath;
            init["roots"] = ShellItems.GetRoots();
            init["accent"] = GetAccentColor();
            Post("init", init);
            PostClipboard();
        }

        if (action == "folders" && path != null)
        {
            RunInBackground("folders", path, delegate (Dictionary<string, object> result) { result["folders"] = ShellItems.ListFolders(path); });
        }

        if (action == "list" && path != null)
        {
            RunInBackground("list", path, delegate (Dictionary<string, object> result) { result["items"] = ShellItems.ListFolder(path); });
        }

        if (action == "icons" && message.ContainsKey("items"))
        {
            iconWorker.Enqueue(Convert.ToInt32(message["size"]), (System.Collections.ArrayList)message["items"]);
        }

        if (action == "open" && path != null)
        {
            Open(path);
        }

        if (action == "chooseBackground")
        {
            ChooseBackground();
        }

        List<string> paths = GetPaths(message);

        if ((action == "copy" || action == "cut") && paths.Count > 0)
        {
            try
            {
                FileOperations.SetClipboard(paths, action == "cut");
            }
            catch (ExternalException)
            {
                Post("error", new Dictionary<string, object> { { "message", "Буфер обмена занят другой программой" } });
            }
        }

        if (action == "paste" && path != null)
        {
            FileOperations.ClipboardFiles files = FileOperations.ReadClipboard();
            if (files.Paths.Count > 0)
            {
                RunFileOperation(owner => FileOperations.Paste(owner, files, path), files.IsCut);
            }
        }

        if (action == "delete" && paths.Count > 0)
        {
            RunFileOperation(owner => FileOperations.Delete(owner, paths), false);
        }
    }

    static List<string> GetPaths(Dictionary<string, object> message)
    {
        var paths = new List<string>();
        var values = message.ContainsKey("paths") ? message["paths"] as System.Collections.ArrayList : null;

        if (values != null)
        {
            foreach (object value in values)
            {
                var path = value as string;
                if (path != null)
                {
                    paths.Add(path);
                }
            }
        }

        return paths;
    }

    // A copy can take minutes, so it runs on its own thread while the shell shows the progress;
    // the thread is not a background one, so closing the window does not cut a copy short
    void RunFileOperation(Func<IntPtr, int> operation, bool isMove)
    {
        IntPtr owner = Handle;
        var thread = new Thread(delegate ()
        {
            int result = operation(owner);

            try
            {
                BeginInvoke(new Action(delegate { OnFileOperationDone(result, isMove); }));
            }
            catch (InvalidOperationException)
            {
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    // Explorer empties the clipboard after a cut is pasted, so the moved files are not pasted twice
    void OnFileOperationDone(int result, bool isMove)
    {
        if (result != 0)
        {
            Post("error", new Dictionary<string, object> { { "message", "Операция не выполнена, код 0x" + result.ToString("x") } });
            return;
        }

        if (isMove)
        {
            try
            {
                Clipboard.Clear();
            }
            catch (ExternalException)
            {
            }
        }
    }

    void PostClipboard()
    {
        FileOperations.ClipboardFiles files = FileOperations.ReadClipboard();
        var state = new Dictionary<string, object>();
        state["hasFiles"] = files.Paths.Count > 0;
        state["cutPaths"] = files.IsCut ? files.Paths : new List<string>();
        Post("clipboard", state);
    }

    // Listing a big or slow folder must not freeze the window, so it runs on the thread pool
    void RunInBackground(string eventName, string path, Action<Dictionary<string, object>> fill)
    {
        ThreadPool.QueueUserWorkItem(delegate
        {
            var result = new Dictionary<string, object>();
            result["path"] = path;

            try
            {
                fill(result);
            }
            catch (UnauthorizedAccessException)
            {
                result["error"] = "Нет доступа к этой папке";
            }
            catch (DirectoryNotFoundException)
            {
                result["error"] = "Папка не найдена";
            }
            catch (Exception ex)
            {
                result["error"] = "Папка недоступна: " + ex.Message;
            }

            BeginInvoke(new Action(delegate
            {
                if (eventName == "list" && !result.ContainsKey("error"))
                {
                    Text = GetFolderName(path);
                    Watch(path);
                }

                Post(eventName, result);
            }));
        });
    }

    static string GetFolderName(string path)
    {
        string name = Path.GetFileName(path.TrimEnd('\\'));

        return string.IsNullOrEmpty(name) ? path : name;
    }

    void Open(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(path) ?? "" });
        }
        catch (Win32Exception ex)
        {
            if (ex.NativeErrorCode != CancelledByUser)
            {
                Post("error", new Dictionary<string, object> { { "message", "Не удалось открыть " + Path.GetFileName(path) + ": " + ex.Message } });
            }
        }
    }

    void ChooseBackground()
    {
        using (var dialog = new OpenFileDialog { Title = "Фон", Filter = "Изображения|*.jpg;*.jpeg;*.png;*.webp;*.gif;*.bmp" })
        {
            if (dialog.ShowDialog(this) == DialogResult.OK)
            {
                Post("background", new Dictionary<string, object> { { "url", new Uri(dialog.FileName).AbsoluteUri } });
            }
        }
    }

    void Watch(string path)
    {
        if (string.Equals(path, watchedPath, StringComparison.OrdinalIgnoreCase) && watcher != null)
        {
            return;
        }

        StopWatching();

        try
        {
            watcher = new FileSystemWatcher(path)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite | NotifyFilters.Attributes,
            };
            FileSystemEventHandler onChanged = delegate { BeginInvoke(new Action(RestartChangeTimer)); };
            watcher.Created += onChanged;
            watcher.Deleted += onChanged;
            watcher.Changed += onChanged;
            watcher.Renamed += delegate { BeginInvoke(new Action(RestartChangeTimer)); };
            watcher.EnableRaisingEvents = true;
            watchedPath = path;
        }
        catch (Exception)
        {
            StopWatching();
        }
    }

    void StopWatching()
    {
        if (watcher != null)
        {
            watcher.Dispose();
            watcher = null;
        }

        watchedPath = null;
    }

    // A copy or an unpacked archive fires hundreds of events, the page reloads the folder once they settle
    void RestartChangeTimer()
    {
        changeTimer.Stop();
        changeTimer.Start();
    }

    void OnChangeTimer(object sender, EventArgs e)
    {
        changeTimer.Stop();

        if (watchedPath != null)
        {
            Post("changed", new Dictionary<string, object> { { "path", watchedPath } });
        }
    }

    static string GetAccentColor()
    {
        var palette = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\Accent", "AccentPalette", null) as byte[];
        if (palette == null || palette.Length < 8)
        {
            return null;
        }

        // Palette runs from lightest to darkest; Windows draws accents on dark surfaces with the second-lightest shade
        return string.Format("#{0:x2}{1:x2}{2:x2}", palette[4], palette[5], palette[6]);
    }
}

// One STA thread renders icons and thumbnails in request order, so a big folder never blocks the window
class IconWorker
{
    const int BatchSize = 12;
    const int MaxCachedImages = 3000;

    readonly BlockingCollection<KeyValuePair<int, System.Collections.ArrayList>> queue = new BlockingCollection<KeyValuePair<int, System.Collections.ArrayList>>();
    readonly Dictionary<string, string> cache = new Dictionary<string, string>();
    readonly Action<int, Dictionary<string, string>> onReady;

    public IconWorker(Action<int, Dictionary<string, string>> onReady)
    {
        this.onReady = onReady;

        var thread = new Thread(Run);
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
    }

    public void Enqueue(int size, System.Collections.ArrayList items)
    {
        queue.Add(new KeyValuePair<int, System.Collections.ArrayList>(size, items));
    }

    void Run()
    {
        foreach (KeyValuePair<int, System.Collections.ArrayList> request in queue.GetConsumingEnumerable())
        {
            var batch = new Dictionary<string, string>();

            foreach (object value in request.Value)
            {
                var item = value as Dictionary<string, object>;
                string key = item != null ? item["key"] as string : null;
                string path = item != null ? item["path"] as string : null;
                if (key == null || path == null)
                {
                    continue;
                }

                batch[key] = GetImage(request.Key, key, path, Equals(item["isThumbnail"], true));

                if (batch.Count == BatchSize)
                {
                    onReady(request.Key, batch);
                    batch = new Dictionary<string, string>();
                }
            }

            if (batch.Count > 0)
            {
                onReady(request.Key, batch);
            }
        }
    }

    string GetImage(int size, string key, string path, bool isThumbnail)
    {
        string cacheKey = size + "|" + key;
        string image;
        if (cache.TryGetValue(cacheKey, out image))
        {
            return image;
        }

        if (cache.Count > MaxCachedImages)
        {
            cache.Clear();
        }

        image = ShellIcons.GetImage(path, size, isThumbnail ? ShellIcons.ThumbnailOrIcon : ShellIcons.IconOnly);
        cache[cacheKey] = image;

        return image;
    }
}

static class NativeMethods
{
    [DllImport("user32.dll")] public static extern IntPtr SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    [DllImport("user32.dll")] public static extern bool AddClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
}
