using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Runtime.InteropServices;

class SystemStatus
{
    const int NetworkRecheckMs = 3000;
    const int RenderFlow = 0;
    const int MultimediaRole = 1;
    const int AllContexts = 23;
    const int EnergySaverStandardMode = 1;

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class MMDeviceEnumerator
    {
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        int Activate(ref Guid iid, int context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object endpoint);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolume
    {
        int RegisterControlChangeNotify(IntPtr notify);
        int UnregisterControlChangeNotify(IntPtr notify);
        int GetChannelCount(out uint count);
        int SetMasterVolumeLevel(float level, ref Guid context);
        int SetMasterVolumeLevelScalar(float level, ref Guid context);
        int GetMasterVolumeLevel(out float level);
        int GetMasterVolumeLevelScalar(out float level);
        int SetChannelVolumeLevel(uint channel, float level, ref Guid context);
        int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid context);
        int GetChannelVolumeLevel(uint channel, out float level);
        int GetChannelVolumeLevelScalar(uint channel, out float level);
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool isMuted, ref Guid context);
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool isMuted);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PowerStatus { public byte AcLineStatus; public byte BatteryFlag; public byte BatteryLifePercent; public byte SystemStatusFlag; public int BatteryLifeTime; public int BatteryFullLifeTime; }

    [DllImport("kernel32.dll")] static extern bool GetSystemPowerStatus(out PowerStatus status);
    [DllImport("powrprof.dll")] static extern uint PowerGetUserConfiguredACPowerMode(out Guid mode);
    [DllImport("powrprof.dll")] static extern uint PowerGetUserConfiguredDCPowerMode(out Guid mode);
    [DllImport("powrprof.dll")] static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr scheme);
    [DllImport("powrprof.dll")] static extern uint PowerSetActiveScheme(IntPtr root, ref Guid scheme);
    [DllImport("powrprof.dll")] static extern uint PowerReadDCValueIndex(IntPtr root, ref Guid scheme, ref Guid subgroup, ref Guid setting, out uint value);
    [DllImport("powrprof.dll")] static extern uint PowerWriteDCValueIndex(IntPtr root, ref Guid scheme, ref Guid subgroup, ref Guid setting, uint value);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr memory);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] static extern IntPtr GetKeyboardLayout(uint thread);

    readonly IMMDeviceEnumerator audioDevices = (IMMDeviceEnumerator)new MMDeviceEnumerator();
    readonly object networkManager = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B")));
    readonly Native.EffectivePowerModeCallback onPowerModeChanged;

    volatile int effectivePowerMode = int.MaxValue;
    volatile bool isNetworkDirty = true;
    int networkCheckedAt;
    string network;
    IntPtr powerModeRegistration;

    static readonly Guid EfficiencyPowerMode = new Guid("961cc777-2547-4f9d-8174-7d86181b8a7a");
    static Guid energySaverSubgroup = new Guid("de830923-a562-41af-a086-e3a2c6bad2da");
    static Guid energySaverThreshold = new Guid("e69653ca-cf7f-4f05-aa73-cb833fa90ad4");

    // "Best power efficiency" reports the same effective mode as standard Energy Saver, so a chosen efficiency mode explains it
    public static bool IsEnergySaver(int effectivePowerMode)
    {
        PowerStatus power;
        bool hasPower = GetSystemPowerStatus(out power);
        bool isAc = hasPower && power.AcLineStatus == 1;

        // On battery Windows turns Energy Saver on at or below the charge threshold
        if (hasPower && !isAc && power.BatteryLifePercent <= GetEnergySaverThreshold())
        {
            return true;
        }

        if (effectivePowerMode != EnergySaverStandardMode)
        {
            return effectivePowerMode < EnergySaverStandardMode;
        }

        Guid mode;
        uint result = isAc ? PowerGetUserConfiguredACPowerMode(out mode) : PowerGetUserConfiguredDCPowerMode(out mode);

        return result != 0 || mode != EfficiencyPowerMode;
    }

    public static uint GetEnergySaverThreshold()
    {
        Guid scheme;
        uint threshold;
        if (!TryGetActiveScheme(out scheme) || PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref energySaverSubgroup, ref energySaverThreshold, out threshold) != 0)
        {
            return 0;
        }

        return threshold;
    }

    // Windows has no public Energy Saver switch, but a 100% battery threshold turns it on at once
    public static void SetEnergySaverThreshold(uint threshold)
    {
        Guid scheme;
        if (!TryGetActiveScheme(out scheme))
        {
            return;
        }

        PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref energySaverSubgroup, ref energySaverThreshold, threshold);
        PowerSetActiveScheme(IntPtr.Zero, ref scheme);
    }

    static bool TryGetActiveScheme(out Guid scheme)
    {
        IntPtr pointer;
        if (PowerGetActiveScheme(IntPtr.Zero, out pointer) != 0)
        {
            scheme = Guid.Empty;
            return false;
        }

        scheme = (Guid)Marshal.PtrToStructure(pointer, typeof(Guid));
        LocalFree(pointer);

        return true;
    }

    public bool IsEnergySaverOn
    {
        get { return IsEnergySaver(effectivePowerMode); }
    }

    public SystemStatus()
    {
        onPowerModeChanged = delegate (int mode, IntPtr context) { effectivePowerMode = mode; };
        Native.PowerRegisterForEffectivePowerModeNotifications(2, onPowerModeChanged, IntPtr.Zero, out powerModeRegistration);
        NetworkChange.NetworkAddressChanged += delegate { isNetworkDirty = true; };
        NetworkChange.NetworkAvailabilityChanged += delegate { isNetworkDirty = true; };
    }

    // The keyboard layout belongs to a thread, so it is read from the window the user is working in
    public Dictionary<string, object> Read(IntPtr targetWindow)
    {
        var status = new Dictionary<string, object>();
        status["language"] = GetLanguage(targetWindow);
        status["network"] = GetNetwork();
        status["battery"] = GetBattery();
        ReadVolume(status);

        return status;
    }

    public void ToggleMute()
    {
        WithVolume(delegate (IAudioEndpointVolume volume)
        {
            bool isMuted;
            volume.GetMute(out isMuted);
            Guid context = Guid.Empty;
            volume.SetMute(!isMuted, ref context);
        });
    }

    public void ChangeVolume(int deltaPercent)
    {
        WithVolume(delegate (IAudioEndpointVolume volume)
        {
            float level;
            volume.GetMasterVolumeLevelScalar(out level);
            Guid context = Guid.Empty;
            volume.SetMasterVolumeLevelScalar(Math.Max(0f, Math.Min(1f, level + deltaPercent / 100f)), ref context);
        });
    }

    static string GetLanguage(IntPtr window)
    {
        uint pid;
        IntPtr layout = GetKeyboardLayout(GetWindowThreadProcessId(window, out pid));

        try
        {
            var culture = new CultureInfo((int)(layout.ToInt64() & 0xFFFF));
            string language = culture.TwoLetterISOLanguageName;

            return language == "ru" ? "РУС" : language == "en" ? "ENG" : culture.ThreeLetterISOLanguageName.ToUpperInvariant();
        }
        catch (Exception)
        {
            return "?";
        }
    }

    string GetNetwork()
    {
        if (!isNetworkDirty && Environment.TickCount - networkCheckedAt < NetworkRecheckMs)
        {
            return network;
        }

        isNetworkDirty = false;
        networkCheckedAt = Environment.TickCount;

        try
        {
            bool isOnline = (bool)networkManager.GetType().InvokeMember("IsConnectedToInternet", BindingFlags.GetProperty, null, networkManager, null);
            bool isWireless = NetworkInterface.GetAllNetworkInterfaces().Any(delegate (NetworkInterface adapter)
            {
                return adapter.OperationalStatus == OperationalStatus.Up
                    && adapter.NetworkInterfaceType == NetworkInterfaceType.Wireless80211
                    && adapter.GetIPProperties().GatewayAddresses.Count > 0;
            });

            network = !isOnline ? null : isWireless ? "wifi" : "ethernet";
        }
        catch (Exception)
        {
            network = null;
        }

        return network;
    }

    object GetBattery()
    {
        PowerStatus power;
        bool hasBattery = GetSystemPowerStatus(out power) && (power.BatteryFlag & 128) == 0 && power.BatteryLifePercent <= 100;
        if (!hasBattery)
        {
            return null;
        }

        var battery = new Dictionary<string, object>();
        battery["percent"] = (int)power.BatteryLifePercent;
        battery["isCharging"] = power.AcLineStatus == 1;
        battery["isEnergySaver"] = IsEnergySaver(effectivePowerMode);

        return battery;
    }

    void ReadVolume(Dictionary<string, object> status)
    {
        status["volume"] = null;
        status["isMuted"] = false;

        WithVolume(delegate (IAudioEndpointVolume volume)
        {
            float level;
            bool isMuted;
            volume.GetMasterVolumeLevelScalar(out level);
            volume.GetMute(out isMuted);
            status["volume"] = (int)Math.Round(level * 100);
            status["isMuted"] = isMuted;
        });
    }

    // The default output device can change at any time (headphones, HDMI), so it is looked up on every call
    void WithVolume(Action<IAudioEndpointVolume> action)
    {
        IMMDevice device;
        if (audioDevices.GetDefaultAudioEndpoint(RenderFlow, MultimediaRole, out device) != 0 || device == null)
        {
            return;
        }

        try
        {
            Guid iid = typeof(IAudioEndpointVolume).GUID;
            object endpoint;
            if (device.Activate(ref iid, AllContexts, IntPtr.Zero, out endpoint) != 0)
            {
                return;
            }

            try
            {
                action((IAudioEndpointVolume)endpoint);
            }
            finally
            {
                Marshal.ReleaseComObject(endpoint);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(device);
        }
    }
}
