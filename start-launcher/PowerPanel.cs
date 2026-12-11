using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

class PowerPanelForm : Form
{
    const int WidthDip = 240;
    const int HeightDip = 176;
    const int EnergySaverRowDip = 52;
    const uint EnergySaverOnThreshold = 100;
    const int DefaultEnergySaverThreshold = 30;
    const int GapDip = 8;
    const int DwmWindowCornerPreference = 33;
    const int DwmCornerRound = 2;
    const int DwmTransitionsForceDisabled = 3;
    const byte VkMenuMask = 0xE8;

    static readonly Dictionary<string, Guid> Modes = new Dictionary<string, Guid>
    {
        { "efficiency", new Guid("961cc777-2547-4f9d-8174-7d86181b8a7a") },
        { "balanced", Guid.Empty },
        { "performance", new Guid("ded574b5-45a0-4f42-8737-46345c09c238") },
    };

    readonly string pagePath;
    readonly string pageFolderUri;
    readonly CoreWebView2Environment environment;
    readonly WebView2 webView = new WebView2();
    readonly JavaScriptSerializer json = new JavaScriptSerializer();

    public PowerPanelForm(string pagePath, CoreWebView2Environment environment)
    {
        this.pagePath = pagePath;
        this.environment = environment;
        pageFolderUri = new Uri(Path.GetDirectoryName(pagePath) + Path.DirectorySeparatorChar).AbsoluteUri;

        Text = "StartLauncherPowerPanel";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.Black;

        webView.Dock = DockStyle.Fill;
        webView.DefaultBackgroundColor = Color.Transparent;
        Controls.Add(webView);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams parameters = base.CreateParams;
            parameters.ExStyle |= 0x80;
            return parameters;
        }
    }

    // Loads the page while hidden so the first right click opens the panel without a blank frame
    public async void Initialize()
    {
        Native.SetAccent(Handle, 19, 3);
        int corner = DwmCornerRound;
        Native.DwmSetWindowAttribute(Handle, DwmWindowCornerPreference, ref corner, 4);
        int isDisabled = 1;
        Native.DwmSetWindowAttribute(Handle, DwmTransitionsForceDisabled, ref isDisabled, 4);

        // A hidden form does not create child handles, and WebView2 waits for its own handle
        IntPtr viewHandle = webView.Handle;

        await webView.EnsureCoreWebView2Async(environment);
        webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
        webView.CoreWebView2.WebMessageReceived += OnWebMessage;
        webView.CoreWebView2.Navigate(new Uri(pagePath).AbsoluteUri);
    }

    public void Open(Rectangle dockBounds, int anchorBottom, uint dpi, bool isEnergySaver)
    {
        if (webView.CoreWebView2 == null)
        {
            return;
        }

        int width = DockNative.MulDiv(WidthDip, (int)dpi, 96);
        int height = DockNative.MulDiv(IsOnAcPower() ? HeightDip : HeightDip + EnergySaverRowDip, (int)dpi, 96);
        int gap = DockNative.MulDiv(GapDip, (int)dpi, 96);
        Rectangle screen = Screen.FromRectangle(dockBounds).Bounds;
        int bottom = Math.Min(anchorBottom, screen.Bottom);
        Bounds = new Rectangle(dockBounds.Right + gap, Math.Max(screen.Top, bottom - height), width, height);

        PostState(isEnergySaver);
        Show();
        Native.SendMenuMaskKey(VkMenuMask);
        Native.SetForegroundWindow(Handle);
        webView.Focus();
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        Hide();
    }

    static bool IsOnAcPower()
    {
        return SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Online;
    }

    void PostState(bool isEnergySaver)
    {
        Guid mode;
        uint result = IsOnAcPower() ? PowerGetUserConfiguredACPowerMode(out mode) : PowerGetUserConfiguredDCPowerMode(out mode);

        string modeName = null;
        foreach (KeyValuePair<string, Guid> pair in Modes)
        {
            if (result == 0 && pair.Value == mode)
            {
                modeName = pair.Key;
            }
        }

        var state = new Dictionary<string, object>();
        state["event"] = "state";
        state["mode"] = modeName;
        state["isAc"] = IsOnAcPower();
        state["isEnergySaver"] = isEnergySaver;
        state["accent"] = LauncherForm.GetAccentColor();
        webView.CoreWebView2.PostWebMessageAsJson(json.Serialize(state));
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
        Guid mode;

        if (action == "setPowerMode" && message.ContainsKey("mode") && Modes.TryGetValue(message["mode"] as string ?? "", out mode))
        {
            if (IsOnAcPower())
            {
                PowerSetUserConfiguredACPowerMode(ref mode);
            }
            else
            {
                PowerSetUserConfiguredDCPowerMode(ref mode);
            }
        }

        if (action == "setEnergySaver" && message.ContainsKey("isOn"))
        {
            SetEnergySaver(Convert.ToBoolean(message["isOn"]));
        }

        if (action == "close")
        {
            Hide();
        }
    }

    // The user's own threshold is kept in the registry so turning Energy Saver off can restore it
    static void SetEnergySaver(bool isOn)
    {
        uint threshold = SystemStatus.GetEnergySaverThreshold();
        if (isOn && threshold < EnergySaverOnThreshold)
        {
            Registry.SetValue(StartLauncher.SettingsKey, "EnergySaverThreshold", (int)threshold, RegistryValueKind.DWord);
        }

        SystemStatus.SetEnergySaverThreshold(isOn
            ? EnergySaverOnThreshold
            : Convert.ToUInt32(Registry.GetValue(StartLauncher.SettingsKey, "EnergySaverThreshold", null) ?? DefaultEnergySaverThreshold));
    }

    [DllImport("powrprof.dll")] static extern uint PowerGetUserConfiguredACPowerMode(out Guid mode);
    [DllImport("powrprof.dll")] static extern uint PowerGetUserConfiguredDCPowerMode(out Guid mode);
    [DllImport("powrprof.dll")] static extern uint PowerSetUserConfiguredACPowerMode(ref Guid mode);
    [DllImport("powrprof.dll")] static extern uint PowerSetUserConfiguredDCPowerMode(ref Guid mode);}
