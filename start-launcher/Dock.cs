using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

class DockForm : Form
{
    const int WidthDip = 40;
    const int AbmNew = 0;
    const int AbmRemove = 1;
    const int AbmQueryPos = 2;
    const int AbmSetPos = 3;
    const int AbeLeft = 0;
    const int AbnPosChanged = 1;
    const int AbnFullScreenApp = 2;
    const int WmDisplayChange = 0x7E;
    const int WmPowerBroadcast = 0x218;
    const int WmInputLangChangeRequest = 0x50;
    const int HshellWindowActivated = 4;
    const int HshellRudeAppActivated = 0x8004;
    const int HshellFlash = 0x8006;
    const int SwMinimize = 6;
    const int SwRestore = 9;
    const byte VkMenuMask = 0xE8;
    const byte VkN = 0x4E;
    const int DwmCloakedShell = 2;
    const uint WinEventSkipOwnProcess = 2;

    static readonly Dictionary<string, string> SettingsPages = new Dictionary<string, string>
    {
        { "network", "ms-settings:network" },
        { "wifi", "ms-availablenetworks:" },
        { "battery", "ms-settings:batterysaver" },
    };

    readonly string pagePath;
    readonly string pageFolderUri;
    readonly CoreWebView2Environment environment;
    readonly WebView2 webView = new WebView2();
    readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
    readonly DockNative.WinEventProc onWinEvent;
    readonly List<IntPtr> windowOrder = new List<IntPtr>();
    readonly List<IntPtr> attention = new List<IntPtr>();
    readonly Dictionary<IntPtr, string> iconKeys = new Dictionary<IntPtr, string>();
    readonly Dictionary<string, string> icons = new Dictionary<string, string>();
    readonly HashSet<string> sentIcons = new HashSet<string>();
    readonly Timer refreshTimer = new Timer { Interval = 50 };
    readonly Timer statusTimer = new Timer { Interval = 300 };
    readonly uint ownProcessId = (uint)Process.GetCurrentProcess().Id;

    SystemStatus status;
    PowerPanelForm powerPanel;
    uint appBarMessage;
    uint taskbarCreatedMessage;
    uint shellHookMessage;
    IntPtr lastActive;
    string lastWindowsPayload;
    string lastStatusPayload;
    bool isAnimationOff = Equals(Registry.GetValue(StartLauncher.SettingsKey, "DockAnimationOff", 0), 1);
    byte[] taskManagerIcon;
    byte[] devToolsIcon;

    public DockForm(string pagePath, CoreWebView2Environment environment)
    {
        this.pagePath = pagePath;
        this.environment = environment;
        pageFolderUri = new Uri(Path.GetDirectoryName(pagePath) + Path.DirectorySeparatorChar).AbsoluteUri;

        Text = "StartLauncherDock";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.Black;

        webView.Dock = DockStyle.Fill;
        webView.DefaultBackgroundColor = Color.Transparent;
        Controls.Add(webView);

        onWinEvent = OnWinEvent;
        refreshTimer.Tick += OnRefreshTimer;
        statusTimer.Tick += OnStatusTimer;
    }

    // Tool window: no taskbar button and visible on every virtual desktop; no-activate: clicks keep focus in the user's app
    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams parameters = base.CreateParams;
            parameters.ExStyle |= 0x80 | 0x08000000;
            return parameters;
        }
    }

    protected override bool ShowWithoutActivation
    {
        get { return true; }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Native.SetAccent(Handle, 19, 3);
        int isDisabled = 1;
        Native.DwmSetWindowAttribute(Handle, 3, ref isDisabled, 4);

        appBarMessage = DockNative.RegisterWindowMessage("StartLauncherDockAppBar");
        taskbarCreatedMessage = DockNative.RegisterWindowMessage("TaskbarCreated");
        RegisterAppBar();

        shellHookMessage = DockNative.RegisterWindowMessage("SHELLHOOK");
        DockNative.RegisterShellHookWindow(Handle);
    }

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        status = new SystemStatus();

        await webView.EnsureCoreWebView2Async(environment);
        webView.CoreWebView2.ContextMenuRequested += OnContextMenuRequested;
        webView.CoreWebView2.WebMessageReceived += OnWebMessage;
        webView.CoreWebView2.NavigationCompleted += OnNavigationCompleted;
        webView.CoreWebView2.Navigate(new Uri(pagePath).AbsoluteUri);

        powerPanel = new PowerPanelForm(Path.Combine(Path.GetDirectoryName(pagePath), "power.html"), environment);
        powerPanel.Initialize();

        uint[][] eventRanges =
        {
            new uint[] { 0x0003, 0x0003 },
            new uint[] { 0x0016, 0x0017 },
            new uint[] { 0x8001, 0x8003 },
            new uint[] { 0x800C, 0x800C },
            new uint[] { 0x8017, 0x8018 },
        };
        foreach (uint[] range in eventRanges)
        {
            DockNative.SetWinEventHook(range[0], range[1], IntPtr.Zero, onWinEvent, 0, 0, WinEventSkipOwnProcess);
        }

        statusTimer.Start();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        DockNative.AppBarData data = NewAppBarData();
        DockNative.SHAppBarMessage(AbmRemove, ref data);
        base.OnFormClosed(e);
    }

    protected override void WndProc(ref Message m)
    {
        if (appBarMessage != 0 && m.Msg == appBarMessage)
        {
            OnAppBarNotification(m.WParam.ToInt32(), m.LParam);
        }
        else if (shellHookMessage != 0 && m.Msg == shellHookMessage)
        {
            OnShellHook(m.WParam.ToInt32(), m.LParam);
        }
        else if (m.Msg == WmDisplayChange)
        {
            Log("display changed");
            PlaceAppBar();
        }
        else if (taskbarCreatedMessage != 0 && m.Msg == taskbarCreatedMessage)
        {
            Log("taskbar recreated, registering again");
            RegisterAppBar();
        }
        else if (m.Msg == WmPowerBroadcast)
        {
            SendStatus();
        }

        base.WndProc(ref m);
    }

    DockNative.AppBarData NewAppBarData()
    {
        return new DockNative.AppBarData { Size = Marshal.SizeOf(typeof(DockNative.AppBarData)), Hwnd = Handle };
    }

    // A restarted Explorer forgets app bars, so the dock registers again when the new taskbar appears
    void RegisterAppBar()
    {
        DockNative.AppBarData data = NewAppBarData();
        data.CallbackMessage = appBarMessage;
        DockNative.SHAppBarMessage(AbmNew, ref data);
        PlaceAppBar();
    }

    void PlaceAppBar()
    {
        Rectangle screen = Screen.PrimaryScreen.Bounds;
        int width = DockNative.MulDiv(WidthDip, (int)DockNative.GetDpiForWindow(Handle), 96);

        DockNative.AppBarData data = NewAppBarData();
        data.Edge = AbeLeft;
        data.Rect = new DockNative.Rect { Left = screen.Left, Top = screen.Top, Right = screen.Left + width, Bottom = screen.Bottom };
        DockNative.SHAppBarMessage(AbmQueryPos, ref data);
        data.Rect.Right = data.Rect.Left + width;
        DockNative.SHAppBarMessage(AbmSetPos, ref data);

        Bounds = Rectangle.FromLTRB(data.Rect.Left, data.Rect.Top, data.Rect.Right, data.Rect.Bottom);
        Log("placed at " + Bounds + ", work area " + Screen.PrimaryScreen.WorkingArea);
    }

    void OnAppBarNotification(int code, IntPtr parameter)
    {
        if (code == AbnPosChanged)
        {
            Log("taskbar asked to reposition");
            PlaceAppBar();
        }

        if (code == AbnFullScreenApp)
        {
            Log("fullscreen " + (parameter == IntPtr.Zero ? "ended" : "started") + ", foreground " + DescribeForeground());

            // The shell sometimes takes the Start menu, which fills the work area, for a fullscreen app
            if (parameter != IntPtr.Zero && IsOwnWindow(DockNative.GetForegroundWindow()))
            {
                return;
            }

            Visible = parameter == IntPtr.Zero;
        }
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        Log("dock " + (Visible ? "shown" : "hidden"));
    }

    static readonly string LogPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StartLauncher", "dock.log");
    const long MaxLogBytes = 1024 * 1024;

    // Rare events only, to find out what hides the dock when it disappears now and then
    internal static void Log(string text)
    {
        try
        {
            var file = new FileInfo(LogPath);
            if (file.Exists && file.Length > MaxLogBytes)
            {
                file.Delete();
            }

            File.AppendAllText(LogPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + text + Environment.NewLine);
        }
        catch (Exception)
        {
        }
    }

    static string DescribeForeground()
    {
        IntPtr hwnd = DockNative.GetForegroundWindow();
        uint pid;
        DockNative.GetWindowThreadProcessId(hwnd, out pid);
        string name = "?";
        try
        {
            name = Process.GetProcessById((int)pid).ProcessName;
        }
        catch (Exception)
        {
        }

        return "'" + DockNative.GetTitle(hwnd) + "' (" + name + ")";
    }

    void OnShellHook(int code, IntPtr hwnd)
    {
        if (code == HshellFlash)
        {
            if (!attention.Contains(hwnd))
            {
                attention.Add(hwnd);
            }
        }

        if (code == HshellWindowActivated || code == HshellRudeAppActivated)
        {
            attention.Remove(hwnd);
        }

        ScheduleRefresh();
    }

    void OnWinEvent(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (idObject == 0 && idChild == 0)
        {
            ScheduleRefresh();
        }
    }

    void ScheduleRefresh()
    {
        if (!refreshTimer.Enabled)
        {
            refreshTimer.Start();
        }
    }

    void OnRefreshTimer(object sender, EventArgs e)
    {
        refreshTimer.Stop();
        SendWindows();
    }

    void OnStatusTimer(object sender, EventArgs e)
    {
        SendStatus();
    }

    // Buttons cancel the menu on the page, so only a right click on empty space gets here
    void OnContextMenuRequested(object sender, CoreWebView2ContextMenuRequestedEventArgs e)
    {
        taskManagerIcon = taskManagerIcon ?? DrawIcon(DrawTaskManager);
        devToolsIcon = devToolsIcon ?? DrawIcon(DrawCode);

        CoreWebView2ContextMenuItem taskManager = environment.CreateContextMenuItem("Task manager", ToStream(taskManagerIcon), CoreWebView2ContextMenuItemKind.Command);
        taskManager.CustomItemSelected += delegate { OpenTaskManager(); };
        CoreWebView2ContextMenuItem devTools = environment.CreateContextMenuItem("Dev tools", ToStream(devToolsIcon), CoreWebView2ContextMenuItemKind.Command);
        devTools.CustomItemSelected += delegate { webView.CoreWebView2.OpenDevToolsWindow(); };
        CoreWebView2ContextMenuItem separator = environment.CreateContextMenuItem(null, null, CoreWebView2ContextMenuItemKind.Separator);
        CoreWebView2ContextMenuItem animation = environment.CreateContextMenuItem("Animation", null, CoreWebView2ContextMenuItemKind.CheckBox);
        animation.IsChecked = !isAnimationOff;
        animation.CustomItemSelected += delegate { SetAnimationOff(!isAnimationOff); };
        e.MenuItems.Clear();
        e.MenuItems.Add(taskManager);
        e.MenuItems.Add(devTools);
        e.MenuItems.Add(separator);
        e.MenuItems.Add(animation);
    }

    // WebView2 reads the stream when the menu opens, so every menu gets a fresh one
    static Stream ToStream(byte[] png)
    {
        return png != null ? new MemoryStream(png) : null;
    }

    // Monochrome line icons like the native Windows 11 menus, in the light text color of the dark menu
    static byte[] DrawIcon(Action<Graphics, Pen> draw)
    {
        using (var bitmap = new Bitmap(32, 32))
        using (var graphics = Graphics.FromImage(bitmap))
        using (var pen = new Pen(Color.FromArgb(242, 242, 242), 2) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
        using (var stream = new MemoryStream())
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            draw(graphics, pen);
            bitmap.Save(stream, ImageFormat.Png);

            return stream.ToArray();
        }
    }

    static void DrawTaskManager(Graphics graphics, Pen pen)
    {
        using (GraphicsPath frame = GetRoundedRectangle(new RectangleF(4, 7, 24, 18), 4))
        {
            graphics.DrawPath(pen, frame);
        }

        graphics.DrawLines(pen, new[] { new PointF(8, 17), new PointF(12, 17), new PointF(14, 11), new PointF(17, 21), new PointF(19, 15), new PointF(20, 17), new PointF(24, 17) });
    }

    static void DrawCode(Graphics graphics, Pen pen)
    {
        graphics.DrawLines(pen, new[] { new PointF(10, 10), new PointF(5, 16), new PointF(10, 22) });
        graphics.DrawLines(pen, new[] { new PointF(22, 10), new PointF(27, 16), new PointF(22, 22) });
        graphics.DrawLine(pen, 18, 8, 14, 24);
    }

    static GraphicsPath GetRoundedRectangle(RectangleF rect, float radius)
    {
        float diameter = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(rect.Left, rect.Top, diameter, diameter, 180, 90);
        path.AddArc(rect.Right - diameter, rect.Top, diameter, diameter, 270, 90);
        path.AddArc(rect.Right - diameter, rect.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(rect.Left, rect.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();

        return path;
    }

    // Task Manager asks for elevation in its manifest, so only ShellExecute can start it
    static void OpenTaskManager()
    {
        try
        {
            Process.Start(new ProcessStartInfo("taskmgr.exe") { UseShellExecute = true });
        }
        catch (Win32Exception)
        {
        }
    }

    void SetAnimationOff(bool isOff)
    {
        isAnimationOff = isOff;
        Registry.SetValue(StartLauncher.SettingsKey, "DockAnimationOff", isOff ? 1 : 0, RegistryValueKind.DWord);
        PostAnimationState();
    }

    void PostAnimationState()
    {
        Post(new Dictionary<string, object> { { "event", "animation" }, { "isOn", !isAnimationOff } });
    }

    void OnNavigationCompleted(object sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        lastWindowsPayload = null;
        lastStatusPayload = null;
        sentIcons.Clear();
        SendWindows();
        SendStatus();
        PostAnimationState();
    }

    void SendWindows()
    {
        if (webView.CoreWebView2 == null)
        {
            return;
        }

        var existing = new List<IntPtr>();
        DockNative.EnumWindows(delegate (IntPtr hwnd, IntPtr param)
        {
            if (IsDockWindow(hwnd))
            {
                existing.Add(hwnd);
            }

            return true;
        }, IntPtr.Zero);

        // The order covers all desktops so it survives switching; windows found at once on start go by process start time
        windowOrder.RemoveAll(hwnd => !existing.Contains(hwnd));
        windowOrder.AddRange(existing.FindAll(hwnd => !windowOrder.Contains(hwnd)).OrderBy(DockNative.GetProcessStartTime));
        attention.RemoveAll(hwnd => !existing.Contains(hwnd));

        // This desktop's windows, then flashing windows from other virtual desktops
        var shown = windowOrder.FindAll(IsOnCurrentDesktop);
        shown.AddRange(attention.FindAll(hwnd => !shown.Contains(hwnd)));
        foreach (IntPtr gone in new List<IntPtr>(iconKeys.Keys).FindAll(hwnd => !existing.Contains(hwnd)))
        {
            iconKeys.Remove(gone);
        }

        IntPtr foreground = DockNative.GetForegroundWindow();
        if (!IsOwnWindow(foreground))
        {
            lastActive = windowOrder.Contains(foreground) ? foreground : IntPtr.Zero;
        }

        var items = new List<Dictionary<string, object>>();
        var newIcons = new Dictionary<string, string>();
        foreach (IntPtr hwnd in shown)
        {
            string iconKey = GetIconKey(hwnd);
            if (iconKey != null && !sentIcons.Contains(iconKey))
            {
                newIcons[iconKey] = icons[iconKey];
                sentIcons.Add(iconKey);
            }

            var item = new Dictionary<string, object>();
            item["id"] = hwnd.ToInt64().ToString();
            item["title"] = DockNative.GetTitle(hwnd);
            item["icon"] = iconKey;
            item["isActive"] = hwnd == lastActive;
            item["isMinimized"] = DockNative.IsIconic(hwnd);
            item["isAttention"] = attention.Contains(hwnd);
            items.Add(item);
        }

        if (newIcons.Count > 0)
        {
            Post(new Dictionary<string, object> { { "event", "icons" }, { "icons", newIcons } });
        }

        string payload = json.Serialize(new Dictionary<string, object> { { "event", "windows" }, { "windows", items } });
        if (payload != lastWindowsPayload)
        {
            lastWindowsPayload = payload;
            webView.CoreWebView2.PostWebMessageAsJson(payload);
        }
    }

    void SendStatus()
    {
        if (webView.CoreWebView2 == null || status == null)
        {
            return;
        }

        Dictionary<string, object> message = status.Read(lastActive != IntPtr.Zero ? lastActive : DockNative.GetForegroundWindow());
        message["event"] = "status";
        message["accent"] = LauncherForm.GetAccentColor();

        string payload = json.Serialize(message);
        if (payload != lastStatusPayload)
        {
            lastStatusPayload = payload;
            webView.CoreWebView2.PostWebMessageAsJson(payload);
        }
    }

    void Post(Dictionary<string, object> message)
    {
        webView.CoreWebView2.PostWebMessageAsJson(json.Serialize(message));
    }

    // The windows the taskbar would show on any desktop: visible, unowned, titled, not a tool window; the shell cloaks windows of other desktops
    bool IsDockWindow(IntPtr hwnd)
    {
        if (!DockNative.IsWindowVisible(hwnd) || DockNative.GetWindow(hwnd, 4) != IntPtr.Zero || DockNative.GetWindowTextLength(hwnd) == 0)
        {
            return false;
        }

        int exStyle = DockNative.GetWindowLong(hwnd, -20);
        int cloaked;
        DockNative.DwmGetWindowAttribute(hwnd, 14, out cloaked, 4);

        return (exStyle & 0x80) == 0
            && (cloaked == 0 || cloaked == DwmCloakedShell)
            && !IsOwnWindow(hwnd)
            && DockNative.GetClassName(hwnd) != "Progman";
    }

    static bool IsOnCurrentDesktop(IntPtr hwnd)
    {
        int cloaked;
        DockNative.DwmGetWindowAttribute(hwnd, 14, out cloaked, 4);

        return cloaked == 0;
    }

    bool IsOwnWindow(IntPtr hwnd)
    {
        uint pid;
        DockNative.GetWindowThreadProcessId(hwnd, out pid);

        return pid == ownProcessId;
    }

    // UWP apps live inside ApplicationFrameHost, so their icon comes from the app id instead of the host exe
    string GetIconKey(IntPtr hwnd)
    {
        string key;
        if (iconKeys.TryGetValue(hwnd, out key))
        {
            return key;
        }

        string exePath = DockNative.GetProcessPath(hwnd);
        string parsingName = exePath;
        if (exePath != null && string.Equals(Path.GetFileName(exePath), "ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
        {
            string appId = DockNative.GetAppUserModelId(hwnd);
            parsingName = appId != null ? @"shell:AppsFolder\" + appId : null;
        }

        if (parsingName != null && !icons.ContainsKey(parsingName))
        {
            icons[parsingName] = Pins.GetIcon(parsingName);
        }

        key = parsingName != null && icons[parsingName] != null ? parsingName : null;
        iconKeys[hwnd] = key;

        return key;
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

        if (action == "activate" && message.ContainsKey("id"))
        {
            long id;
            if (long.TryParse(message["id"] as string, out id))
            {
                Activate(new IntPtr(id));
            }
        }

        if (action == "switchLanguage" && lastActive != IntPtr.Zero)
        {
            DockNative.PostMessage(lastActive, WmInputLangChangeRequest, IntPtr.Zero, new IntPtr(1));
        }

        if (action == "toggleMute")
        {
            status.ToggleMute();
        }

        if (action == "changeVolume" && message.ContainsKey("delta"))
        {
            status.ChangeVolume(Convert.ToInt32(message["delta"]));
        }

        // Win+N toggles the flyout, while ms-actioncenter: can only open it
        if (action == "toggleNotifications")
        {
            Native.SendWinKey(VkN);
        }

        if (action == "openPowerPanel" && message.ContainsKey("bottom"))
        {
            uint dpi = DockNative.GetDpiForWindow(Handle);
            int anchorBottom = Top + DockNative.MulDiv((int)Math.Round(Convert.ToDouble(message["bottom"])), (int)dpi, 96);
            powerPanel.Open(Bounds, anchorBottom, dpi, status.IsEnergySaverOn);
        }

        // The dock never takes focus, so a click on it does not deactivate the panel by itself
        if (action == "closePowerPanel" && powerPanel.Visible)
        {
            powerPanel.Hide();
        }

        string settingsPage;
        if (action == "openSettings" && message.ContainsKey("page") && SettingsPages.TryGetValue(message["page"] as string ?? "", out settingsPage))
        {
            Process.Start(new ProcessStartInfo(settingsPage) { UseShellExecute = true });
        }

        SendStatus();
    }

    void Activate(IntPtr hwnd)
    {
        if (!windowOrder.Contains(hwnd))
        {
            return;
        }

        if (hwnd == lastActive && !DockNative.IsIconic(hwnd))
        {
            DockNative.ShowWindow(hwnd, SwMinimize);
            return;
        }

        if (DockNative.IsIconic(hwnd))
        {
            DockNative.ShowWindow(hwnd, SwRestore);
        }

        // The click landed in the WebView2 process, so an injected key gives this process the right to switch focus
        Native.SendMenuMaskKey(VkMenuMask);
        DockNative.SetForegroundWindow(hwnd);
    }
}

static class DockNative
{
    public delegate bool EnumProc(IntPtr hwnd, IntPtr param);
    public delegate void WinEventProc(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

    [StructLayout(LayoutKind.Sequential)]
    public struct Rect { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    public struct AppBarData { public int Size; public IntPtr Hwnd; public uint CallbackMessage; public uint Edge; public Rect Rect; public IntPtr Param; }

    [StructLayout(LayoutKind.Sequential)] public struct PropertyKey { public Guid FmtId; public uint Pid; }
    [StructLayout(LayoutKind.Explicit, Size = 24)] public struct PropVariant { [FieldOffset(0)] public ushort Vt; [FieldOffset(8)] public IntPtr Ptr; }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IPropertyStore
    {
        int GetCount(out uint count);
        int GetAt(uint index, out PropertyKey key);
        int GetValue(ref PropertyKey key, out PropVariant value);
    }

    [DllImport("shell32.dll")] public static extern UIntPtr SHAppBarMessage(int message, ref AppBarData data);
    [DllImport("shell32.dll")] static extern int SHGetPropertyStoreForWindow(IntPtr hwnd, ref Guid riid, out IPropertyStore store);
    [DllImport("ole32.dll")] public static extern int PropVariantClear(ref PropVariant value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll")] public static extern bool RegisterShellHookWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr module, WinEventProc callback, uint pid, uint thread, uint flags);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc callback, IntPtr param);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
    [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] public static extern int GetWindowTextLength(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd, StringBuilder name, int size);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hwnd, int command);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("kernel32.dll")] public static extern int MulDiv(int number, int numerator, int denominator);
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder path, ref uint size);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")] static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);

    public static string GetTitle(IntPtr hwnd)
    {
        var text = new StringBuilder(256);
        GetWindowText(hwnd, text, text.Capacity);

        return text.ToString();
    }

    public static string GetClassName(IntPtr hwnd)
    {
        var name = new StringBuilder(256);
        GetClassName(hwnd, name, name.Capacity);

        return name.ToString();
    }

    public static string GetProcessPath(IntPtr hwnd)
    {
        uint pid;
        GetWindowThreadProcessId(hwnd, out pid);
        IntPtr process = OpenProcess(0x1000, false, pid);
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

    public static long GetProcessStartTime(IntPtr hwnd)
    {
        uint pid;
        GetWindowThreadProcessId(hwnd, out pid);
        IntPtr process = OpenProcess(0x1000, false, pid);
        if (process == IntPtr.Zero)
        {
            return long.MaxValue;
        }

        try
        {
            long creation, exit, kernel, user;

            return GetProcessTimes(process, out creation, out exit, out kernel, out user) ? creation : long.MaxValue;
        }
        finally
        {
            CloseHandle(process);
        }
    }

    public static string GetAppUserModelId(IntPtr hwnd)
    {
        Guid iid = typeof(IPropertyStore).GUID;
        IPropertyStore store;
        if (SHGetPropertyStoreForWindow(hwnd, ref iid, out store) != 0)
        {
            return null;
        }

        try
        {
            var key = new PropertyKey { FmtId = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), Pid = 5 };
            PropVariant value;
            if (store.GetValue(ref key, out value) != 0)
            {
                return null;
            }

            string result = value.Vt == 31 ? Marshal.PtrToStringUni(value.Ptr) : null;
            PropVariantClear(ref value);

            return string.IsNullOrEmpty(result) ? null : result;
        }
        finally
        {
            Marshal.ReleaseComObject(store);
        }
    }
}
