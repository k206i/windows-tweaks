using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Automation;
using System.Windows.Forms;
using Microsoft.Win32;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

static class StartLauncher
{
    const string DefaultPage = @"D:\Projects\windows-tweaks\start-page\index.html";
    public const string DockPage = @"D:\Projects\windows-tweaks\dock-page\index.html";
    public const string SettingsKey = @"HKEY_CURRENT_USER\Software\windows-tweaks";

    [STAThread]
    static void Main(string[] args)
    {
        bool isFirstInstance;
        using (new Mutex(true, "StartLauncher", out isFirstInstance))
        {
            if (!isFirstInstance)
            {
                return;
            }

            Native.SetProcessDpiAwarenessContext(new IntPtr(-4));
            Application.Run(new LauncherForm(args.Length > 0 ? args[0] : DefaultPage));
        }
    }
}

class LauncherForm : Form
{
    const int WhKeyboardLl = 13;
    const int WhMouseLl = 14;
    const int WmKeyDown = 0x100;
    const int WmKeyUp = 0x101;
    const int WmSysKeyDown = 0x104;
    const int WmSysKeyUp = 0x105;
    const int WmLButtonDown = 0x201;
    const int WmLButtonUp = 0x202;
    const int VkShift = 0x10;
    const int VkLWin = 0x5B;
    const int VkRWin = 0x5C;
    const byte VkMenuMask = 0xE8;
    const int PageReadyTimeoutMs = 500;
    const int HideTimeoutMs = 300;
    const int PinsChangeDelayMs = 1000;
    const int AllAppsRefreshMinutes = 10;
    const uint EffectivePowerModeV2 = 2;
    const string StartMenuStateFolder = @"Packages\Microsoft.Windows.StartMenuExperienceHost_cw5n1h2txyewy\LocalState";
    const int WcaAccentPolicy = 19;
    const int AccentEnableBlurBehind = 3;
    const int DwmTransitionsForceDisabled = 3;

    readonly string pagePath;
    readonly string pageFolderUri;
    readonly string dataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StartLauncher");
    readonly WebView2 webView = new WebView2();
    readonly JavaScriptSerializer json = new JavaScriptSerializer();
    readonly Native.HookProc keyboardProc;
    readonly Native.HookProc mouseProc;
    readonly System.Threading.Timer startButtonTimer;
    readonly System.Windows.Forms.Timer revealTimer = new System.Windows.Forms.Timer { Interval = 15 };
    readonly Stopwatch revealClock = new Stopwatch();
    readonly System.Windows.Forms.Timer hideTimer = new System.Windows.Forms.Timer { Interval = HideTimeoutMs };
    readonly System.Windows.Forms.Timer pinsChangeTimer = new System.Windows.Forms.Timer { Interval = PinsChangeDelayMs };
    readonly Dictionary<string, string> allAppsIcons = new Dictionary<string, string>();
    DateTime allAppsLoadedAt = DateTime.MinValue;

    FileSystemWatcher pinsWatcher;
    readonly Native.EffectivePowerModeCallback onPowerModeChanged;
    volatile int effectivePowerMode = int.MaxValue;
    IntPtr powerModeRegistration;

    Rectangle startButtonRect;
    bool isWinDown;
    bool isWinCombo;
    bool isShiftWin;
    bool isSwallowingClick;
    bool isLoadingPins;
    DockForm dock;
    bool isHiding;

    public LauncherForm(string pagePath)
    {
        this.pagePath = pagePath;
        pageFolderUri = new Uri(Path.GetDirectoryName(pagePath) + Path.DirectorySeparatorChar).AbsoluteUri;

        Text = "StartLauncher";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        Rectangle workingArea = Screen.PrimaryScreen.WorkingArea;
        Bounds = new Rectangle(-32000, -32000, workingArea.Width, workingArea.Height);
        BackColor = Color.Black;
        Opacity = 0;

        webView.Dock = DockStyle.Fill;
        webView.DefaultBackgroundColor = Color.Transparent;
        Controls.Add(webView);

        keyboardProc = OnKeyboard;
        mouseProc = OnMouse;
        onPowerModeChanged = OnPowerModeChanged;
        revealTimer.Tick += OnRevealTick;
        hideTimer.Tick += OnHideTimeout;
        pinsChangeTimer.Tick += OnPinsChangeTimer;
        startButtonTimer = new System.Threading.Timer(UpdateStartButtonRect, null, 0, 5000);
    }

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);

        try
        {
            // The hidden page must stay awake, otherwise the first open after a pause stutters
            var options = new CoreWebView2EnvironmentOptions("--disable-renderer-backgrounding --disable-background-timer-throttling --disable-backgrounding-occluded-windows");
            CoreWebView2Environment environment = await CoreWebView2Environment.CreateAsync(null, dataFolder, options);
            await webView.EnsureCoreWebView2Async(environment);
            await webView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(
                "document.addEventListener('keydown', e => { if (e.key === 'Escape') chrome.webview.postMessage({ action: 'hide' }); });");
            webView.CoreWebView2.WebMessageReceived += OnWebMessage;
            webView.CoreWebView2.Navigate(new Uri(pagePath).AbsoluteUri);

            dock = new DockForm(StartLauncher.DockPage, environment);
            dock.Show();
        }
        catch (Exception ex)
        {
            MessageBox.Show("StartLauncher: " + ex.Message, "StartLauncher", MessageBoxButtons.OK, MessageBoxIcon.Error);
            Application.Exit();
            return;
        }

        IntPtr module = Native.GetModuleHandle(null);
        Native.SetWindowsHookEx(WhKeyboardLl, keyboardProc, module, 0);
        Native.SetWindowsHookEx(WhMouseLl, mouseProc, module, 0);
        Native.PowerRegisterForEffectivePowerModeNotifications(EffectivePowerModeV2, onPowerModeChanged, IntPtr.Zero, out powerModeRegistration);
        WatchPins();

        Hide();
        Opacity = 1;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Native.SetAccent(Handle, WcaAccentPolicy, AccentEnableBlurBehind);

        int isDisabled = 1;
        Native.DwmSetWindowAttribute(Handle, DwmTransitionsForceDisabled, ref isDisabled, 4);
    }

    // Pins are refreshed while the menu is hidden, so the heavy reload never overlaps the show animation
    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!Visible && webView.CoreWebView2 != null)
        {
            LoadPins();
        }
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        BeginHide();
    }

    // The menu resets to its hidden state before the window hides, so the frame left over for the next show is empty
    void BeginHide()
    {
        if (!Visible || isHiding)
        {
            return;
        }

        isHiding = true;
        revealTimer.Stop();
        Opacity = 0;
        webView.CoreWebView2.PostWebMessageAsJson("{\"event\":\"hiding\"}");
        hideTimer.Start();
    }

    void FinishHide()
    {
        if (!isHiding)
        {
            return;
        }

        isHiding = false;
        hideTimer.Stop();
        Hide();
    }

    void OnHideTimeout(object sender, EventArgs e)
    {
        FinishHide();
    }

    void Toggle()
    {
        if (Visible && !isHiding)
        {
            BeginHide();
            return;
        }

        isHiding = false;
        hideTimer.Stop();

        Bounds = Screen.PrimaryScreen.WorkingArea;
        if (dock != null && Bounds.IntersectsWith(dock.Bounds))
        {
            DockForm.Log("start menu opened over the dock at " + Bounds + ", dock at " + dock.Bounds);
        }

        Opacity = 0;
        Show();
        Native.SendMenuMaskKey(VkMenuMask);
        Native.SetForegroundWindow(Handle);
        webView.Focus();
        var shown = new Dictionary<string, object>();
        shown["event"] = "shown";
        shown["accent"] = GetAccentColor();
        shown["blur"] = IsBlurAvailable();
        shown["wallpaper"] = GetWallpaperUrl();
        webView.CoreWebView2.PostWebMessageAsJson(json.Serialize(shown));

        revealClock.Restart();
        revealTimer.Start();
    }

    internal static string GetAccentColor()
    {
        var palette = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\Accent", "AccentPalette", null) as byte[];
        if (palette == null || palette.Length < 8)
        {
            return null;
        }

        // Palette runs from lightest to darkest; Windows draws accents on dark surfaces with the second-lightest shade
        return string.Format("#{0:x2}{1:x2}{2:x2}", palette[4], palette[5], palette[6]);
    }

    // Windows drops every blur when transparency effects are off or Energy Saver is on.
    // Only the effective power mode reports the Windows 11 Energy Saver; 0 and 1 are its high-savings and standard modes
    bool IsBlurAvailable()
    {
        object transparency = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency", 1);

        return !Equals(transparency, 0) && !SystemStatus.IsEnergySaver(effectivePowerMode);
    }

    void OnPowerModeChanged(int mode, IntPtr context)
    {
        effectivePowerMode = mode;
    }

    static string GetWallpaperUrl()
    {
        var path = new StringBuilder(520);
        if (!Native.SystemParametersInfo(Native.SpiGetDeskWallpaper, (uint)path.Capacity, path, 0) || !File.Exists(path.ToString()))
        {
            return null;
        }

        return new Uri(path.ToString()).AbsoluteUri;
    }

    void OnRevealTick(object sender, EventArgs e)
    {
        if (revealClock.ElapsedMilliseconds >= PageReadyTimeoutMs)
        {
            Reveal();
        }
    }

    // Shown only after the page painted its hidden state; no window fade, Windows drops the blur on semi-transparent windows
    void Reveal()
    {
        revealTimer.Stop();
        Opacity = 1;
    }

    void OpenWindowsStart()
    {
        BeginHide();
        ThreadPool.QueueUserWorkItem(delegate
        {
            try
            {
                AutomationElement button = AutomationElement.FromHandle(Native.FindWindow("Shell_TrayWnd", null)).FindFirst(
                    TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "StartButton"));
                ((TogglePattern)button.GetCurrentPattern(TogglePattern.Pattern)).Toggle();
            }
            catch (Exception)
            {
            }
        });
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

        if (action == "getPins")
        {
            LoadPins();
            return;
        }

        if (action == "hidden")
        {
            FinishHide();
            return;
        }

        if (action == "ready")
        {
            Reveal();
            return;
        }

        if (action == "shutdown" || action == "restart" || action == "hibernate")
        {
            BeginHide();
            string arguments = action == "shutdown" ? "/s /t 0" : action == "restart" ? "/r /t 0" : "/h";
            Process.Start(new ProcessStartInfo("shutdown.exe", arguments) { UseShellExecute = false, CreateNoWindow = true });
            return;
        }

        bool isLaunch = action == "launch" || action == "launchAsAdmin";

        if (isLaunch && message.ContainsKey("target"))
        {
            Launch(message["target"] as string, message.ContainsKey("args") ? message["args"] as string : null, action == "launchAsAdmin");
        }

        if (isLaunch || action == "hide")
        {
            BeginHide();
        }
    }

    // Windows rewrites start2.bin whenever Start pins change; its format is private, so it only serves as a change signal
    void WatchPins()
    {
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), StartMenuStateFolder);
        if (!Directory.Exists(folder))
        {
            return;
        }

        pinsWatcher = new FileSystemWatcher(folder, "start*.bin")
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
            SynchronizingObject = this
        };
        pinsWatcher.Changed += OnPinsFileChanged;
        pinsWatcher.Created += OnPinsFileChanged;
        pinsWatcher.Renamed += OnPinsFileChanged;
        pinsWatcher.EnableRaisingEvents = true;
    }

    void OnPinsFileChanged(object sender, FileSystemEventArgs e)
    {
        pinsChangeTimer.Stop();
        pinsChangeTimer.Start();
    }

    void OnPinsChangeTimer(object sender, EventArgs e)
    {
        pinsChangeTimer.Stop();
        LoadPins();
    }

    void LoadPins()
    {
        if (isLoadingPins)
        {
            return;
        }

        isLoadingPins = true;
        string layoutPath = Path.Combine(dataFolder, "pins.json");

        // Apps are installed rarely, and the first load with icons takes seconds, so the full list is refreshed sparingly
        bool isAllAppsDue = DateTime.Now - allAppsLoadedAt > TimeSpan.FromMinutes(AllAppsRefreshMinutes);
        if (isAllAppsDue)
        {
            allAppsLoadedAt = DateTime.Now;
        }

        var thread = new Thread(delegate ()
        {
            var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            string payload = null;
            try
            {
                var message = new Dictionary<string, object>();
                message["event"] = "pins";
                message["pins"] = Pins.Load(layoutPath);
                payload = serializer.Serialize(message);
            }
            catch (Exception)
            {
            }

            BeginInvoke(new Action(delegate
            {
                if (payload != null)
                {
                    webView.CoreWebView2.PostWebMessageAsJson(payload);
                }
            }));

            string allAppsPayload = null;
            if (isAllAppsDue)
            {
                try
                {
                    var message = new Dictionary<string, object>();
                    message["event"] = "allApps";
                    message["apps"] = Pins.LoadAllApps(allAppsIcons);
                    allAppsPayload = serializer.Serialize(message);
                }
                catch (Exception)
                {
                }
            }

            BeginInvoke(new Action(delegate
            {
                isLoadingPins = false;
                if (allAppsPayload != null)
                {
                    webView.CoreWebView2.PostWebMessageAsJson(allAppsPayload);
                }
            }));
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
    }

    static void Launch(string target, string arguments, bool isAdmin)
    {
        if (string.IsNullOrEmpty(target))
        {
            return;
        }

        // Elevating explorer.exe makes no sense: the app entry itself gets the runas verb, like Run as administrator in the native Start
        if (isAdmin && arguments != null && arguments.StartsWith(@"shell:AppsFolder\", StringComparison.OrdinalIgnoreCase))
        {
            target = arguments;
            arguments = null;
        }

        // Ids of desktop apps in shell:AppsFolder are paths and may contain spaces, which explorer.exe would split
        if (arguments != null && arguments.StartsWith(@"shell:AppsFolder\", StringComparison.OrdinalIgnoreCase) && arguments.Contains(" "))
        {
            arguments = "\"" + arguments + "\"";
        }

        string path = Environment.ExpandEnvironmentVariables(target);
        var startInfo = new ProcessStartInfo(path, arguments ?? "") { UseShellExecute = true };
        if (File.Exists(path))
        {
            startInfo.WorkingDirectory = Path.GetDirectoryName(path);
        }

        if (isAdmin)
        {
            startInfo.Verb = "runas";
        }

        try
        {
            Process.Start(startInfo);
        }
        catch (Win32Exception ex)
        {
            // 1223: the user declined the UAC prompt
            if (ex.NativeErrorCode != 1223)
            {
                MessageBox.Show("Не удалось запустить " + path + ": " + ex.Message, "StartLauncher", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show("Не удалось запустить " + path + ": " + ex.Message, "StartLauncher", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    void UpdateStartButtonRect(object state)
    {
        try
        {
            IntPtr tray = Native.FindWindow("Shell_TrayWnd", null);
            AutomationElement button = AutomationElement.FromHandle(tray).FindFirst(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, "StartButton"));
            if (button != null)
            {
                System.Windows.Rect r = button.Current.BoundingRectangle;
                startButtonRect = new Rectangle((int)r.X, (int)r.Y, (int)r.Width, (int)r.Height);
            }
        }
        catch (Exception)
        {
        }
    }

    IntPtr OnMouse(int code, IntPtr message, IntPtr data)
    {
        if (code >= 0)
        {
            var info = (Native.MouseInfo)Marshal.PtrToStructure(data, typeof(Native.MouseInfo));
            bool isInjected = (info.Flags & 1) != 0;
            int msg = message.ToInt32();

            if (!isInjected && msg == WmLButtonDown && startButtonRect.Contains(info.X, info.Y) && !Native.IsKeyDown(VkShift) && IsTaskbarAt(info.X, info.Y))
            {
                isSwallowingClick = true;
                BeginInvoke(new Action(Toggle));
                return new IntPtr(1);
            }

            if (msg == WmLButtonUp && isSwallowingClick)
            {
                isSwallowingClick = false;
                return new IntPtr(1);
            }
        }

        return Native.CallNextHookEx(IntPtr.Zero, code, message, data);
    }

    // The Start rect is refreshed every 5 s, so after an auto-hide taskbar slides away it can still cover the dock
    static bool IsTaskbarAt(int x, int y)
    {
        IntPtr hwnd = Native.WindowFromPoint(new Native.Point { X = x, Y = y });

        return DockNative.GetClassName(Native.GetAncestor(hwnd, 2)) == "Shell_TrayWnd";
    }

    IntPtr OnKeyboard(int code, IntPtr message, IntPtr data)
    {
        if (code >= 0)
        {
            var info = (Native.KeyInfo)Marshal.PtrToStructure(data, typeof(Native.KeyInfo));
            bool isInjected = (info.Flags & 0x10) != 0;
            bool isWin = info.VkCode == VkLWin || info.VkCode == VkRWin;
            int msg = message.ToInt32();
            bool isDown = msg == WmKeyDown || msg == WmSysKeyDown;
            bool isUp = msg == WmKeyUp || msg == WmSysKeyUp;

            if (!isInjected && isWin && isDown && !isWinDown)
            {
                isWinDown = true;
                isWinCombo = false;
                isShiftWin = Native.IsKeyDown(VkShift);
            }
            else if (!isInjected && !isWin && isDown && isWinDown)
            {
                isWinCombo = true;
            }
            else if (!isInjected && isWin && isUp && isWinDown)
            {
                isWinDown = false;
                if (!isWinCombo)
                {
                    // An extra key between Win down and up stops Windows from opening its own Start
                    Native.SendMenuMaskKey(VkMenuMask);
                    BeginInvoke(new Action(isShiftWin ? (Action)OpenWindowsStart : Toggle));
                }
            }
        }

        return Native.CallNextHookEx(IntPtr.Zero, code, message, data);
    }
}

static class Native
{
    public delegate IntPtr HookProc(int code, IntPtr message, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    public struct KeyInfo { public int VkCode; public int ScanCode; public int Flags; public int Time; public IntPtr Extra; }

    [StructLayout(LayoutKind.Sequential)]
    public struct MouseInfo { public int X; public int Y; public int MouseData; public int Flags; public int Time; public IntPtr Extra; }

    [StructLayout(LayoutKind.Sequential)]
    public struct Point { public int X; public int Y; }

    [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    public delegate void EffectivePowerModeCallback(int mode, IntPtr context);

    public const uint SpiGetDeskWallpaper = 0x73;

    [DllImport("powrprof.dll")] public static extern int PowerRegisterForEffectivePowerModeNotifications(uint version, EffectivePowerModeCallback callback, IntPtr context, out IntPtr handle);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool SystemParametersInfo(uint action, uint size, StringBuilder value, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    struct AccentPolicy { public int AccentState; public int AccentFlags; public int GradientColor; public int AnimationId; }

    [StructLayout(LayoutKind.Sequential)]
    struct WindowCompositionAttributeData { public int Attribute; public IntPtr Data; public int SizeOfData; }

    [DllImport("user32.dll")] static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);
    [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    // Undocumented but long-stable API; the only way to get a plain blur without the Acrylic tint
    public static void SetAccent(IntPtr hwnd, int attribute, int accentState)
    {
        var accent = new AccentPolicy { AccentState = accentState };
        int size = Marshal.SizeOf(accent);
        IntPtr pointer = Marshal.AllocHGlobal(size);

        try
        {
            Marshal.StructureToPtr(accent, pointer, false);
            var data = new WindowCompositionAttributeData { Attribute = attribute, Data = pointer, SizeOfData = size };
            SetWindowCompositionAttribute(hwnd, ref data);
        }
        finally
        {
            Marshal.FreeHGlobal(pointer);
        }
    }

    [DllImport("user32.dll")] public static extern IntPtr SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] public static extern IntPtr SetWindowsHookEx(int hook, HookProc proc, IntPtr module, uint thread);
    [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string className, string title);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);

    public static bool IsKeyDown(int key)
    {
        return (GetAsyncKeyState(key) & 0x8000) != 0;
    }

    public static void SendMenuMaskKey(byte key)
    {
        keybd_event(key, 0, 0, UIntPtr.Zero);
        keybd_event(key, 0, 2, UIntPtr.Zero);
    }

    public static void SendWinKey(byte key)
    {
        const byte VkLWin = 0x5B;
        keybd_event(VkLWin, 0, 0, UIntPtr.Zero);
        keybd_event(key, 0, 0, UIntPtr.Zero);
        keybd_event(key, 0, 2, UIntPtr.Zero);
        keybd_event(VkLWin, 0, 2, UIntPtr.Zero);
    }
}
