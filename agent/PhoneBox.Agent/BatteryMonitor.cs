using System.Runtime.InteropServices;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <param name="Kind">headphones, mouse, keyboard, controller, laptop or other (for the icon).</param>
/// <param name="Id">Stable id the widget options can select ("bt_<mac>", "razer_<pid>", "upower_<sysfs name>", "hid_<vid>_<pid>"); empty when unknown.</param>
/// <param name="Detail">Model / VID:PID / source, shown when the widget asks for details.</param>
/// <param name="Status">"ok" when a level was read, "off" when the device is off, "sleep" when it is asleep, "na" when the maker does not report a level (e.g. a 2.4 GHz dongle without telemetry).</param>
public sealed record DeviceBattery(string Name, int Level, string Kind, bool? Charging, string Id = "", string Detail = "", string Status = "ok");

/// <summary>
/// Battery levels of wireless devices: headphones, mice, keyboards, controllers (and a laptop's own battery on Linux).
///  - Windows: Bluetooth battery property, Compx/Areson and HyperX USB HID devices, and Razer USB HID devices.
///  - Linux: UPower (BlueZ devices, Logitech receivers, the laptop battery).
///  - macOS: ioreg (Magic Mouse / Keyboard / Trackpad) and system_profiler (AirPods and other headphones).
/// Read every 20 seconds (a minute on macOS, where system_profiler is slow), only while a phone shows the widget.
/// </summary>
public sealed partial class BatteryMonitor(ILogger<BatteryMonitor> log) : BackgroundService
{
    private const long NoRequest = long.MinValue;
    internal const long ActiveRefreshIntervalMs = 20_000;
    /// <summary>macOS reads headphones with system_profiler, which takes seconds of CPU: keep it at once a minute.</summary>
    internal const long MacRefreshIntervalMs = 60_000;
    internal static long RefreshIntervalMs(bool macOS) => macOS ? MacRefreshIntervalMs : ActiveRefreshIntervalMs;
    private volatile IReadOnlyList<DeviceBattery> _devices = [];
#if WINDOWS
    private readonly object _publishLock = new();
    private IReadOnlyList<DeviceBattery> _btDevices = [];
    private IReadOnlyList<DeviceBattery> _razerDevices = [];
    private Task? _razerTask;
#endif
    private long _lastRequest = NoRequest;
    private long? _readAt;

    public IReadOnlyList<DeviceBattery> Snapshot()
    {
        Interlocked.Exchange(ref _lastRequest, Environment.TickCount64);
        return _devices;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var lastRequest = Interlocked.Read(ref _lastRequest);
            var now = Environment.TickCount64;
            var wanted = lastRequest != NoRequest && now - lastRequest < 120_000;
            if (wanted && (_readAt is null || now - _readAt.Value > RefreshIntervalMs(OperatingSystem.IsMacOS())))
            {
                _readAt = now;
#if WINDOWS
                try
                {
                    var bt = await Task.Run(Windows, ct);
                    lock (_publishLock)
                    {
                        _btDevices = bt;
                        _devices = SortDevices(WithUnsupportedDongles(MergeRazerIntoBluetooth(_btDevices, _razerDevices)));
                    }
                }
                catch (Exception ex) { log.LogDebug("batteries: {Msg}", ex.Message); }

                if (_razerTask is null || _razerTask.IsCompleted)
                {
                    _razerTask = Task.Run(() =>
                    {
                        var (razer, error) = WindowsRazer();
                        if (error is not null) log.LogDebug("batteries (razer): {Msg}", error);
                        lock (_publishLock)
                        {
                            _razerDevices = razer;
                            _devices = SortDevices(WithUnsupportedDongles(MergeRazerIntoBluetooth(_btDevices, _razerDevices)));
                        }
                    }, ct);
                }
#else
                try { _devices = await Task.Run(Read, ct); }
                catch (Exception ex) { log.LogDebug("batteries: {Msg}", ex.Message); }
#endif
            }
            await Task.Delay(1000, ct);
        }
    }

    private static List<DeviceBattery> SortDevices(IEnumerable<DeviceBattery> list)
        => list.OrderBy(d => d.Kind == "laptop" ? 1 : 0).ThenBy(d => d.Name).ToList();

#if WINDOWS
    /// <summary>Adds connected 2.4 GHz dongles without battery telemetry (status "na").</summary>
    private List<DeviceBattery> WithUnsupportedDongles(IReadOnlyList<DeviceBattery> devices)
    {
        try
        {
            var extra = WindowsUnsupportedDongles();
            return extra.Count == 0 ? devices.ToList() : devices.Concat(extra).ToList();
        }
        catch (Exception ex)
        {
            log.LogDebug("batteries (unsupported dongles): {Msg}", ex.Message);
            return devices.ToList();
        }
    }
#endif

#if !WINDOWS
    private static IReadOnlyList<DeviceBattery> Read()
        => SortDevices(OperatingSystem.IsMacOS() ? MacOs() : Linux());
#endif

    /// <summary>Guesses the kind of device from its name.</summary>
    public static string KindOf(string name)
    {
        var n = name.ToLowerInvariant();
        if (System.Text.RegularExpressions.Regex.IsMatch(n, @"buds|airpods|headphone|headset|earbud|earphone|\bwh-|\bwf-|jabra|bose|beats|sennheiser|soundcore|\bqc\d|xm\d|arctis|hyperx cloud|blackshark|barracuda|kraken|nari|kaira|opus")) return "headphones";
        if (System.Text.RegularExpressions.Regex.IsMatch(n, @"mouse|mx master|mx anywhere|pebble|trackball|trackpad|\bm\d{3}\b|g\d{3} |basilisk|viper|deathadder|naga|orochi|cobra|lancehead|mamba")) return "mouse";
        if (System.Text.RegularExpressions.Regex.IsMatch(n, @"keyboard|keys|\bk\d{3}\b|slim|craft|magic keyboard|blackwidow|huntsman|deathstalker|ornata|tartarus")) return "keyboard";
        if (System.Text.RegularExpressions.Regex.IsMatch(n, @"controller|gamepad|xbox|dualsense|dualshock|joy-con|8bitdo")) return "controller";
        if (System.Text.RegularExpressions.Regex.IsMatch(n, @"pencil|stylus|pen\b")) return "pen";
        return "other";
    }

    internal static bool IncludeWindowsBatteryDevice(bool hasConnectedProperty, ReadOnlySpan<byte> value)
        => !hasConnectedProperty || value.Length == 0 || value[0] != 0;

#if WINDOWS
    // ---------------------------------------------------------------- Windows
    // 2.4 GHz receivers whose firmware never reports a battery level to the PC (the maker does not expose it).
    // Shown as connected with status "na" so the panel can say why there is no percentage.
    private static readonly (ushort Vid, ushort Pid)[] UnsupportedDongleIds =
    [
        (0x062A, 0x38B3), (0x062A, 0x8519), // Redragon / MosArt 2.4G keyboard receivers
        (0x258A, 0x010C),                    // Sinowealth 2.4G receiver
    ];

    /// <summary>2.4 GHz dongles known not to expose battery telemetry to the PC.</summary>
    internal static List<DeviceBattery> WindowsUnsupportedDongles()
    {
        var guid = new Guid("4D1E55B2-F16F-11CF-88CB-001111000030"); // HID interface class
        var set = SetupDiGetClassDevsW(ref guid, null, IntPtr.Zero, 0x02 | 0x10); // DIGCF_PRESENT | DIGCF_DEVICEINTERFACE
        if (set == IntPtr.Zero || set == new IntPtr(-1)) return [];
        try
        {
            var ifData = new SP_DEVICE_INTERFACE_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
            var devData = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
            var out_ = new List<DeviceBattery>();
            for (uint i = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref guid, i, ref ifData); i++)
            {
                SetupDiGetDeviceInterfaceDetailW(set, ref ifData, IntPtr.Zero, 0, out var req, IntPtr.Zero);
                if (req == 0) continue;
                var mem = Marshal.AllocHGlobal((int)req);
                try
                {
                    Marshal.WriteInt32(mem, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetailW(set, ref ifData, mem, req, out _, ref devData)) continue;
                    var path = Marshal.PtrToStringUni(IntPtr.Add(mem, 4));
                    if (string.IsNullOrEmpty(path)) continue;
                    using var handle = CreateFileW(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
                    if (handle.IsInvalid) continue;
                    var attrs = new HIDD_ATTRIBUTES { Size = (uint)Marshal.SizeOf<HIDD_ATTRIBUTES>() };
                    if (!HidD_GetAttributes(handle, ref attrs)) continue;
                    if (!UnsupportedDongleIds.Contains((attrs.VendorID, attrs.ProductID))) continue;
                    var sb = new System.Text.StringBuilder(256);
                    var prod = HidD_GetProductString(handle, sb, (uint)(sb.Capacity * 2)) && sb.Length > 0 ? sb.ToString().Trim() : "";
                    var physicalId = GetPhysicalDeviceId(path, devData.DevInst);
                    var suffix = physicalId.Length > 4 ? physicalId[^4..] : physicalId;
                    var id = $"hid_{attrs.VendorID:x4}_{attrs.ProductID:x4}_{physicalId}";
                    if (out_.Any(d => d.Id == id)) continue;
                    out_.Add(new DeviceBattery($"Keyboard · {suffix}", -1, "keyboard", null, id,
                        $"2.4 GHz keyboard ({attrs.VendorID:X4}:{attrs.ProductID:X4}{(prod.Length > 0 ? " — " + prod : "")}; receiver does not report %)", "na"));
                }
                finally { Marshal.FreeHGlobal(mem); }
            }
            return out_;
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    private List<DeviceBattery> Windows()
    {
        var found = new List<(string Name, int Level, string Id)>();
        var battery = new DEVPROPKEY { fmtid = new Guid("104EA319-6EE2-4701-BD47-8DDBF425BBE5"), pid = 2 };
        var friendly = new DEVPROPKEY { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 14 };
        var connected = new DEVPROPKEY { fmtid = new Guid("83DA6326-97A6-4088-9453-A1923F573B29"), pid = 15 };
        var set = SetupDiGetClassDevsW(IntPtr.Zero, null, IntPtr.Zero, 0x2 | 0x4); // DIGCF_PRESENT | DIGCF_ALLCLASSES
        if (set == IntPtr.Zero || set == new IntPtr(-1)) return [];
        try
        {
            var data = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
            var buf = new byte[1024];
            var idBuf = new char[512];
            for (uint i = 0; SetupDiEnumDeviceInfo(set, i, ref data); i++)
            {
                if (!SetupDiGetDeviceInstanceIdW(set, ref data, idBuf, idBuf.Length, out _)) continue;
                var id = new string(idBuf).TrimEnd('\0');
                if (!id.StartsWith("BTH", StringComparison.OrdinalIgnoreCase)) continue;
                var hasConnected = SetupDiGetDevicePropertyW(set, ref data, ref connected, out _, buf, (uint)buf.Length, out var connectedSize, 0);
                if (!IncludeWindowsBatteryDevice(hasConnected, buf.AsSpan(0, (int)Math.Min(connectedSize, (uint)buf.Length)))) continue;
                if (!SetupDiGetDevicePropertyW(set, ref data, ref battery, out _, buf, (uint)buf.Length, out var size, 0) || size < 1) continue;
                int level = buf[0];
                if (level > 100) continue;
                var name = SetupDiGetDevicePropertyW(set, ref data, ref friendly, out _, buf, (uint)buf.Length, out size, 0)
                    ? System.Text.Encoding.Unicode.GetString(buf, 0, (int)size).TrimEnd('\0') : "Bluetooth device";
                found.Add((name, level, id));
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }

        found = found.GroupBy(f =>
        {
            var addr = System.Text.RegularExpressions.Regex.Match(f.Id, @"DEV_([0-9A-F]{12})", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return addr.Success
                ? addr.Groups[1].Value
                : System.Text.RegularExpressions.Regex.Replace(f.Id.ToLowerInvariant(), @"[^a-z0-9]+", "_").Trim('_');
        }, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();

        // the same model paired twice (e.g. a mouse on two Easy-Switch channels): tell them apart by the address
        var bluetooth = found.Select(f =>
        {
            var dupes = found.Count(x => string.Equals(x.Name, f.Name, StringComparison.OrdinalIgnoreCase)) > 1;
            var addr = System.Text.RegularExpressions.Regex.Match(f.Id, @"DEV_([0-9A-F]{12})", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            var name = dupes && addr.Success ? $"{f.Name} ({addr.Groups[1].Value[^4..]})" : f.Name;
            var fallbackId = System.Text.RegularExpressions.Regex.Replace(f.Id.ToLowerInvariant(), @"[^a-z0-9]+", "_").Trim('_');
            var id = addr.Success ? $"bt_{addr.Groups[1].Value.ToLowerInvariant()}" : $"bt_{fallbackId}";
            return new DeviceBattery(name, f.Level, KindOf(f.Name), null, id, $"{f.Name} (Bluetooth)");
        }).ToList();
        return bluetooth.Concat(WindowsHidBatteries()).ToList();
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SetupDiGetClassDevsW(IntPtr guid, string? enumerator, IntPtr parent, uint flags);
    [DllImport("setupapi.dll")] private static extern IntPtr SetupDiGetClassDevsW(ref Guid guid, string? enumerator, IntPtr parent, uint flags);
    [DllImport("setupapi.dll")] private static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref SP_DEVINFO_DATA data);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] private static extern bool SetupDiGetDeviceInstanceIdW(IntPtr set, ref SP_DEVINFO_DATA data, char[] id, int size, out int required);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] private static extern bool SetupDiGetDevicePropertyW(IntPtr set, ref SP_DEVINFO_DATA data, ref DEVPROPKEY key, out uint type, byte[] buffer, uint size, out uint required, uint flags);
    [DllImport("setupapi.dll")] private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [StructLayout(LayoutKind.Sequential)] private struct SP_DEVINFO_DATA { public uint cbSize; public Guid ClassGuid; public uint DevInst; public IntPtr Reserved; }
    [StructLayout(LayoutKind.Sequential)] private struct DEVPROPKEY { public Guid fmtid; public uint pid; }

#else
    // ---------------------------------------------------------------- Linux
    private static List<DeviceBattery> Linux()
    {
        var list = new List<DeviceBattery>();
        foreach (var path in (Sh.Run("upower", "-e") ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (path.EndsWith("DisplayDevice") || path.Contains("line_power")) continue;
            var info = Sh.Run("upower", "-i", path) ?? "";
            string? Field(string key) => info.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith(key + ":"))?[(key.Length + 1)..].Trim();
            if (!int.TryParse(Field("percentage")?.TrimEnd('%').Split(',', '.')[0], out var level)) continue;
            if (Field("present") == "no") continue;
            var file = Path.GetFileName(path);
            var kind = file.StartsWith("battery_") ? "laptop" : file.StartsWith("mouse_") ? "mouse" : file.StartsWith("keyboard_") ? "keyboard"
                : file.StartsWith("headset_") || file.StartsWith("headphones_") ? "headphones" : file.StartsWith("gaming_input_") ? "controller" : null;
            var name = Field("model") is { Length: > 0 } m ? m : kind == "laptop" ? "Laptop" : file;
            if (kind == "laptop") name = "This laptop";
            var state = Field("state");
            var status = state is "discharging" or "fully-charged" or "charging" or "pending-charge" ? "ok" : "off";
            list.Add(new DeviceBattery(name, Math.Clamp(level, 0, 100), kind ?? KindOf(name), state is null ? null : state is "charging" or "fully-charged",
                $"upower_{file}", $"{name} (UPower)", status));
        }
        return list;
    }

    // ---------------------------------------------------------------- macOS
    private static List<DeviceBattery> MacOs()
    {
        var list = new List<DeviceBattery>();
        // Magic Mouse / Keyboard / Trackpad and other HID devices that report BatteryPercent
        var io = Sh.Run("ioreg", "-r", "-l", "-k", "BatteryPercent") ?? "";
        string? product = null;
        foreach (var raw in io.Split('\n'))
        {
            var line = raw.Trim();
            var p = System.Text.RegularExpressions.Regex.Match(line, "\"Product\" = \"(.+)\"");
            if (p.Success) product = p.Groups[1].Value;
            var b = System.Text.RegularExpressions.Regex.Match(line, "\"BatteryPercent\" = (\\d+)");
            if (b.Success && product is not null)
            {
                var id = System.Text.RegularExpressions.Regex.Replace(product.ToLowerInvariant(), @"[^a-z0-9]+", "_").Trim('_');
                list.Add(new DeviceBattery(product, int.Parse(b.Groups[1].Value), KindOf(product), null, $"hid_{id}", $"{product} (ioreg)"));
                product = null;
            }
        }
        // AirPods and other headphones: system_profiler lists their battery levels
        try
        {
            var json = Sh.RunWithTimeout(8000, "system_profiler", "SPBluetoothDataType", "-json");
            if (json is not null)
            {
                using var doc = JsonDocument.Parse(json);
                AddMacBluetoothBatteries(doc.RootElement, list);
            }
        }
        catch { }
        return list;
    }

    internal static void AddMacBluetoothBatteries(JsonElement root, List<DeviceBattery> list)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("SPBluetoothDataType", out var sections) || sections.ValueKind != JsonValueKind.Array) return;

        foreach (var section in sections.EnumerateArray())
        {
            if (section.ValueKind != JsonValueKind.Object ||
                !section.TryGetProperty("device_connected", out var connected) || connected.ValueKind != JsonValueKind.Array) continue;

            foreach (var device in connected.EnumerateArray())
            {
                if (device.ValueKind != JsonValueKind.Object) continue;
                foreach (var prop in device.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                    int? Level(string key) => prop.Value.TryGetProperty(key, out var value) &&
                        value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString()?.TrimEnd('%'), out var level) ? level : null;

                    var levels = new[] { Level("device_batteryLevelLeft"), Level("device_batteryLevelRight"), Level("device_batteryLevelMain") }.Where(x => x is not null).ToList();
                    if (levels.Count == 0 || list.Any(d => d.Name == prop.Name)) continue;
                    var kind = KindOf(prop.Name);
                    var id = System.Text.RegularExpressions.Regex.Replace(prop.Name.ToLowerInvariant(), @"[^a-z0-9]+", "_").Trim('_');
                    list.Add(new DeviceBattery(prop.Name, levels.Min()!.Value, kind is "other" ? "headphones" : kind, null, $"bt_{id}", $"{prop.Name} (Bluetooth)"));
                }
            }
        }
    }
#endif
}
