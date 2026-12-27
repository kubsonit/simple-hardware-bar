// Simple Hardware Bar: CPU/GPU temperature, load and power, RAM, VRAM, system disk and network speed on the Windows taskbar. Build with build.ps1.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Simple Hardware Bar")] // the name Windows shows on notifications

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        // SimpleHardwareBar.exe --dump file.txt: self-check, then one reading written to the file
        if (args.Length == 2 && args[0] == "--dump")
        {
            if (Sensors.DecodeCpuTemp(0x00690000, 0x88320000) != 55) return 1; // TjMax 105, 50 degrees below it
            if (Sensors.ShortName("Intel(R) Core(TM) i7-9700K CPU @ 3.60GHz") != "Core i7-9700K") return 1;
            if (Sensors.ShortName("AMD Ryzen 7 7800X3D 8-Core Processor") != "Ryzen 7 7800X3D") return 1;
            if (Sensors.ShortName("NVIDIA GeForce RTX 4080 SUPER") != "RTX 4080 SUPER") return 1;
            if (Sensors.FormatRate(1023 * 1024) != "1023 KB/s" || Sensors.FormatRate(1.5 * 1024 * 1024) != 1.5.ToString("0.0") + " MB/s") return 1;
            if (Bar.Level(60, 60, 80) != 0 || Bar.Level(61, 60, 80) != 1 || Bar.Level(80, 60, 80) != 1 || Bar.Level(81, 60, 80) != 2) return 1;
            if (!OverheatWatch.SelfCheck() || !Bar.SelfCheck()) return 1;
            if (Sensors.FormatDisk(1.21e12, 2.0003e12) != 1.21.ToString("0.00") + " / 2 TB" || Sensors.FormatDisk(3e11, 5.12e11) != "300 / 512 GB") return 1;
            if (Sensors.Watts(0xFFFFC000, 0x4000, 14ul << 8, 1) != 2) return 1; // the energy counter wraps around
            using (var s = new Sensors())
            {
                s.Read();
                Thread.Sleep(1000);
                s.Read();
                File.WriteAllLines(args[1], new[]
                {
                    "CPU " + s.CpuName + " " + s.CpuTemp + " " + s.CpuLoad + " " + s.CpuPower,
                    "GPU " + s.GpuName + " " + s.GpuTemp + " " + s.GpuLoad + " " + s.GpuPower,
                    "RAM " + s.Ram + " " + s.RamLoad,
                    "VRAM " + s.Vram + " " + s.VramLoad,
                    "DISK used " + s.DiskUsed + " active " + s.DiskLoad,
                    "NET up " + s.Upload + " down " + s.Download,
                    "CPU sensor: " + s.CpuTempStatus,
                });
            }
            return 0;
        }

        bool first;
        using (new Mutex(true, "SimpleHardwareBar", out first))
        {
            if (!first) return 0;
            Native.SetProcessDpiAwarenessContext((IntPtr)(-4));
            using (var sensors = new Sensors())
            {
                // Restarting Explorer replaces the taskbar, so create the window again on the new one.
                while (!Bar.Quit)
                {
                    if (Native.FindWindow("Shell_TrayWnd", null) == IntPtr.Zero) { Thread.Sleep(1000); continue; }
                    using (var bar = new Bar(sensors)) Application.Run(bar);
                }
            }
        }
        return 0;
    }
}

sealed class Sensors : IDisposable
{
    const string None = "–";
    public string CpuName = "", GpuName = "", CpuTemp = None, CpuLoad = None, GpuTemp = None, GpuLoad = None, Ram = None, RamLoad = None, Vram = None, VramLoad = None, CpuPower = None, GpuPower = None, DiskUsed = None, DiskLoad = None, Upload = None, Download = None, CpuTempStatus = "";

    public int CpuDegrees, GpuDegrees, RamPercent, VramPercent, DiskPercent; // 0 when unknown
    public string Peaks = "";

    int cpuPeak, gpuPeak;
    DateTime cpuPeakTime, gpuPeakTime;
    PerformanceCounter cpu, disk;
    readonly DriveInfo drive = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory));
    uint energy;
    readonly Stopwatch energyClock = new Stopwatch();
    bool nvml;
    IntPtr gpu, pawn;
    NetworkInterface net;
    uint netIndex;
    long sent, received;
    readonly Stopwatch netClock = new Stopwatch();

    public Sensors()
    {
        // The same counter Task Manager uses.
        try { cpu = new PerformanceCounter("Processor Information", "% Processor Utility", "_Total"); }
        catch (Exception) { }
        try { disk = new PerformanceCounter("LogicalDisk", "% Idle Time", drive.Name.TrimEnd('\\')); }
        catch (Exception) { }
        CpuName = ShortName(Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", "") as string ?? "");
        OpenPawn();
    }

    // "Intel(R) Core(TM) Ultra 7 270K Plus" -> "Core Ultra 7 270K Plus"
    public static string ShortName(string name)
    {
        name = Regex.Replace(name, @"\((R|TM)\)|\b(Intel|AMD|NVIDIA|GeForce)\b|\bCPU\b.*|\b\d+-Core Processor.*|\bwith Radeon.*", "", RegexOptions.IgnoreCase);
        return Regex.Replace(name, @"\s+", " ").Trim();
    }

    void OpenPawn()
    {
        string dll = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"PawnIO\PawnIOLib.dll");
        string blob = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "IntelMSR.bin");
        if (!File.Exists(dll)) { CpuTempStatus = "PawnIO driver not installed"; return; }
        if (!File.Exists(blob)) { CpuTempStatus = "IntelMSR.bin is missing"; return; }
        if (Native.LoadLibrary(dll) == IntPtr.Zero) { CpuTempStatus = "cannot load PawnIOLib.dll"; return; }

        int hr = Native.pawnio_open(out pawn);
        if (hr < 0) { pawn = IntPtr.Zero; CpuTempStatus = "PawnIO open 0x" + hr.ToString("X8") + " (needs administrator)"; return; }
        byte[] code = File.ReadAllBytes(blob);
        hr = Native.pawnio_load(pawn, code, (UIntPtr)code.Length);
        if (hr < 0) { ClosePawn(); CpuTempStatus = "PawnIO load 0x" + hr.ToString("X8"); return; }
        CpuTempStatus = "OK";
    }

    void ClosePawn()
    {
        if (pawn != IntPtr.Zero) Native.pawnio_close(pawn);
        pawn = IntPtr.Zero;
    }

    public void Read()
    {
        try { CpuLoad = cpu == null ? None : Math.Min(100, Math.Round(cpu.NextValue())) + "%"; }
        catch (Exception) { CpuLoad = None; }

        ulong target, status;
        CpuDegrees = ReadMsr(0x1A2, out target) && ReadMsr(0x1B1, out status) ? DecodeCpuTemp(target, status) : 0;
        CpuTemp = CpuDegrees > 0 ? CpuDegrees + "°C" : None;

        CpuPower = None;
        ulong unit, joules;
        if (ReadMsr(0x606, out unit) && ReadMsr(0x611, out joules))
        {
            if (energyClock.IsRunning) CpuPower = Watts(energy, (uint)joules, unit, energyClock.Elapsed.TotalSeconds) + " W";
            energy = (uint)joules;
            energyClock.Restart();
        }

        ReadGpu();
        UpdatePeaks();
        ReadDisk();

        var m = new Native.MemoryStatus();
        m.Length = (uint)Marshal.SizeOf(m);
        bool ok = Native.GlobalMemoryStatusEx(ref m);
        Ram = ok ? FormatMemory(m.TotalPhys - m.AvailPhys, m.TotalPhys) : None;
        RamPercent = ok ? (int)m.Load : 0;
        RamLoad = ok ? m.Load + "%" : None;

        ReadNet();
    }

    static string FormatMemory(ulong used, ulong total)
    {
        const double GB = 1024.0 * 1024 * 1024;
        return string.Format(CultureInfo.CurrentCulture, "{0:0.0} / {1:0.0} GB", used / GB, total / GB);
    }

    // Measures the connection Windows uses to reach the internet (Wi-Fi, cable or VPN).
    void ReadNet()
    {
        Upload = Download = None;
        try
        {
            uint index;
            if (Native.GetBestInterface(0x08080808, out index) != 0) { net = null; return; } // route lookup only, nothing is sent
            bool changed = net == null || index != netIndex;
            if (changed) { net = FindInterface(index); netIndex = index; }
            if (net == null) return;

            var stats = net.GetIPStatistics();
            double seconds = netClock.Elapsed.TotalSeconds;
            long up = stats.BytesSent - sent, down = stats.BytesReceived - received;
            sent = stats.BytesSent;
            received = stats.BytesReceived;
            netClock.Restart();
            if (changed || seconds <= 0 || up < 0 || down < 0) return; // no earlier reading to compare with
            Upload = FormatRate(up / seconds);
            Download = FormatRate(down / seconds);
        }
        catch (NetworkInformationException) { net = null; }
    }

    static NetworkInterface FindInterface(uint index)
    {
        foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (!n.Supports(NetworkInterfaceComponent.IPv4)) continue;
            var ip = n.GetIPProperties().GetIPv4Properties();
            if (ip != null && ip.Index == index) return n;
        }
        return null;
    }

    public static string FormatRate(double bytesPerSecond)
    {
        double kb = Math.Round(bytesPerSecond / 1024);
        return kb < 1024 ? kb + " KB/s" : (bytesPerSecond / 1024 / 1024).ToString("0.0", CultureInfo.CurrentCulture) + " MB/s";
    }

    // Intel SDM: IA32_TEMPERATURE_TARGET[23:16] = TjMax, IA32_PACKAGE_THERM_STATUS[22:16] = degrees below TjMax.
    public static int DecodeCpuTemp(ulong target, ulong status)
    {
        return (int)((target >> 16) & 0xFF) - (int)((status >> 16) & 0x7F);
    }

    // Intel SDM: MSR_RAPL_POWER_UNIT[12:8] = energy unit (1/2^n J), MSR_PKG_ENERGY_STATUS[31:0] = energy used so far.
    public static double Watts(uint before, uint after, ulong unit, double seconds)
    {
        return Math.Round(unchecked(after - before) / Math.Pow(2, (unit >> 8) & 0x1F) / seconds);
    }

    void UpdatePeaks()
    {
        if (CpuDegrees > cpuPeak) { cpuPeak = CpuDegrees; cpuPeakTime = DateTime.Now; }
        if (GpuDegrees > gpuPeak) { gpuPeak = GpuDegrees; gpuPeakTime = DateTime.Now; }
        Peaks = "Highest temperatures"
            + "\nCPU  " + (cpuPeak > 0 ? cpuPeak + "°C  at " + cpuPeakTime.ToString("t") : None)
            + "\nGPU  " + (gpuPeak > 0 ? gpuPeak + "°C  at " + gpuPeakTime.ToString("t") : None);
    }

    public void ResetPeaks()
    {
        cpuPeak = gpuPeak = 0;
        UpdatePeaks();
    }

    // Decimal units, as printed on the drive: a 2 TB disk shows as 2 TB.
    public static string FormatDisk(double used, double total)
    {
        return total >= 1e12
            ? string.Format(CultureInfo.CurrentCulture, "{0:0.00} / {1:0.##} TB", used / 1e12, total / 1e12)
            : string.Format(CultureInfo.CurrentCulture, "{0:0} / {1:0} GB", used / 1e9, total / 1e9);
    }

    void ReadDisk()
    {
        try
        {
            double total = drive.TotalSize, used = total - drive.TotalFreeSpace;
            DiskUsed = FormatDisk(used, total);
            DiskPercent = (int)Math.Round(100 * used / total);
        }
        catch (IOException) { DiskUsed = None; DiskPercent = 0; }
        try { DiskLoad = disk == null ? None : Math.Round(Math.Max(0, 100 - disk.NextValue())) + "%"; }
        catch (Exception) { DiskLoad = None; }
    }

    bool ReadMsr(ulong msr, out ulong value)
    {
        var output = new ulong[1];
        UIntPtr n = UIntPtr.Zero;
        bool ok = pawn != IntPtr.Zero && Native.pawnio_execute(pawn, "ioctl_read_msr", new[] { msr }, (UIntPtr)1, output, (UIntPtr)1, out n) >= 0;
        value = output[0];
        return ok && n == (UIntPtr)1;
    }

    void ReadGpu()
    {
        GpuTemp = GpuLoad = GpuPower = Vram = VramLoad = None;
        GpuDegrees = VramPercent = 0;
        try
        {
            if (!nvml)
            {
                if (Native.nvmlInit_v2() != 0) return;
                nvml = true;
                if (Native.nvmlDeviceGetHandleByIndex_v2(0, out gpu) != 0) { CloseNvml(); return; }
                var name = new StringBuilder(96);
                if (Native.nvmlDeviceGetName(gpu, name, (uint)name.Capacity) == 0) GpuName = ShortName(name.ToString());
            }
            uint t;
            Native.Utilization u;
            bool okT = Native.nvmlDeviceGetTemperature(gpu, 0, out t) == 0;
            bool okU = Native.nvmlDeviceGetUtilizationRates(gpu, out u) == 0;
            if (okT) { GpuDegrees = (int)t; GpuTemp = t + "°C"; }
            if (okU) GpuLoad = u.Gpu + "%";
            uint milliwatts;
            if (Native.nvmlDeviceGetPowerUsage(gpu, out milliwatts) == 0) GpuPower = Math.Round(milliwatts / 1000.0) + " W";
            var mem = new Native.GpuMemory();
            mem.Version = (uint)Marshal.SizeOf(mem) | 2 << 24;
            if (Native.nvmlDeviceGetMemoryInfo_v2(gpu, ref mem) == 0 && mem.Total > 0)
            {
                Vram = FormatMemory(mem.Used, mem.Total);
                VramPercent = (int)Math.Round(100.0 * mem.Used / mem.Total);
                VramLoad = VramPercent + "%";
            }
            if (!okT && !okU) CloseNvml(); // e.g. after a driver update; the next reading reconnects
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    void CloseNvml()
    {
        if (nvml) Native.nvmlShutdown();
        nvml = false;
    }

    public void Dispose()
    {
        ClosePawn();
        CloseNvml();
        if (cpu != null) cpu.Dispose();
        if (disk != null) disk.Dispose();
    }
}

// Reports overheating once per episode: above the limit for 30 readings (seconds) in a row,
// then again only after the temperature has dropped 5 degrees below the limit.
sealed class OverheatWatch
{
    int hot;
    bool reported;

    public bool Update(int degrees, int limit)
    {
        if (degrees > limit) hot++;
        else
        {
            hot = 0;
            if (degrees <= limit - 5) reported = false;
        }
        if (hot < 30 || reported) return false;
        reported = true;
        return true;
    }

    public static bool SelfCheck()
    {
        var watch = new OverheatWatch();
        int alerts = 0;
        Action<int, int> run = (degrees, seconds) => { for (int i = 0; i < seconds; i++) if (watch.Update(degrees, 80)) alerts++; };
        run(81, 29); run(80, 1); run(81, 29); // interrupted: no alert
        if (alerts != 0) return false;
        run(81, 100); run(78, 5); run(85, 100); // one episode: one alert
        if (alerts != 1) return false;
        run(75, 1); run(85, 30); // cooled down first: a new alert
        return alerts == 2;
    }
}

sealed class Bar : Form
{
    public static bool Quit;
    const string Settings = @"HKEY_CURRENT_USER\Software\SimpleHardwareBar";
    static readonly string[] Labels = { "CPU", "GPU", "RAM", "VRAM", "DISK", "NET" };
    static readonly string[] DefaultColors = { "Blue", "Green", "Violet", "Pink", "Yellow", "Teal" };
    const int Cpu = 0, Gpu = 1, Ram = 2, Vram = 3, Disk = 4, Net = 5, Names = 6, Power = 7, Camera = 8; // indexes into shown; the first six also into Labels
    readonly bool[] shown = new bool[9]; // this and the other settings are shared by the bars on all monitors
    static readonly string[] LimitNames = { "CPU orange above", "CPU red above", "GPU orange above", "GPU red above" };
    static readonly string[] LimitKeys = { "CpuOrange", "CpuRed", "GpuOrange", "GpuRed" };
    readonly int[] limits = { 60, 80, 60, 80 };
    readonly OverheatWatch cpuWatch = new OverheatWatch(), gpuWatch = new OverheatWatch();
    readonly NotifyIcon alert = new NotifyIcon { Icon = SystemIcons.Warning }; // visible only after an alert
    bool alertsOn;
    readonly ToolTip tip = new ToolTip { ShowAlways = true, AutoPopDelay = 15000, BackColor = Color.FromArgb(44, 44, 44), ForeColor = Color.White };
    static readonly string[] ColorNames = { "White", "Gray", "Red", "Orange", "Yellow", "Lime", "Green", "Teal", "Cyan", "Blue", "Violet", "Pink" };
    static readonly int[] ColorValues = { 0xFFFFFF, 0xB0B0B0, 0xF87171, 0xFB923C, 0xFACC15, 0xA3E635, 0x4ADE80, 0x2DD4BF, 0x22D3EE, 0x60A5FA, 0xA78BFA, 0xF472B6 };
    readonly int[] labelColors = new int[Labels.Length]; // index into ColorNames
    readonly Graphics measure = Graphics.FromImage(new Bitmap(1, 1));
    Font font, bold, icons;
    readonly ContextMenuStrip shotMenu = new ContextMenuStrip { Renderer = new DarkRenderer() };
    int cameraLeft = int.MaxValue; // x where the camera icon starts
    bool overCamera;
    DateTime shotTime; // when the last screenshot was taken; the icon shows a check mark for a moment
    IntPtr lastWindow;
    float fontScale;
    static readonly int[] HideOrder = { Names, Net, Disk, Power, Vram, Ram, Camera }; // least important first; CPU and GPU always stay
    string hidden = ""; // what did not fit, for the tooltip
    volatile int iconsLeft = int.MaxValue, iconsRight = int.MinValue; // edges of the taskbar icons; these values mean unknown
    volatile int widgetsRight = int.MinValue; // where the widgets button ends, when there is one
    volatile bool scanning;
    int ticks;
    string drawn; // what is on screen now; an unchanged reading is not drawn again
    readonly Sensors sensors;
    readonly IntPtr taskbar;
    readonly Bar main; // the bar on the main taskbar: it reads the sensors, owns the menu and drives the others
    readonly List<Bar> others = new List<Bar>(); // on the taskbars of the other monitors; only the main bar has them
    IntPtr fullScreen; // the last full-screen window on this monitor
    volatile int secondTrayLeft = int.MinValue; // where the clock begins on a second taskbar in Windows 11
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 1000 };

    public Bar(Sensors s) : this(s, null, Native.FindWindow("Shell_TrayWnd", null)) { }

    Bar(Sensors s, Bar mainBar, IntPtr taskbarWindow)
    {
        sensors = s;
        main = mainBar ?? this;
        taskbar = taskbarWindow;
        Text = "Simple Hardware Bar";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        measure.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        AddMouse();
        if (main != this)
        {
            ContextMenuStrip = main.ContextMenuStrip;
            shown = main.shown;
            limits = main.limits;
            labelColors = main.labelColors;
            return;
        }
        ContextMenuStrip = new ContextMenuStrip { Renderer = new DarkRenderer() };
        ContextMenuStrip.Items.Add(ShowMenu());
        ContextMenuStrip.Items.Add(ColorMenu());
        ContextMenuStrip.Items.Add(LimitMenu());
        alertsOn = !0.Equals(Registry.GetValue(Settings, "Alert", 1));
        var alertItem = new ToolStripMenuItem("Overheating alert") { Checked = alertsOn, ToolTipText = "Notifies when a temperature stays in the red for 30 seconds" };
        alertItem.Click += delegate
        {
            alertsOn = alertItem.Checked = !alertsOn;
            Registry.SetValue(Settings, "Alert", alertsOn ? 1 : 0);
        };
        ContextMenuStrip.Items.Add(alertItem);
        alert.BalloonTipClosed += delegate { alert.Visible = false; };
        alert.BalloonTipClicked += delegate { alert.Visible = false; };
        alert.MouseClick += delegate { alert.Visible = false; };
        ContextMenuStrip.Items.Add("Reset highest temperatures", null, delegate { sensors.ResetPeaks(); });
        ContextMenuStrip.Items.Add(new ToolStripSeparator());
        var left = new ToolStripMenuItem("Far left", null, delegate { SetPosition("Left"); });
        var right = new ToolStripMenuItem("Next to the tray icons", null, delegate { SetPosition("Right"); });
        ContextMenuStrip.Items.AddRange(new ToolStripItem[] { left, right, new ToolStripSeparator() });
        ContextMenuStrip.Opening += delegate
        {
            Native.SetForegroundWindow((ContextMenuStrip.SourceControl ?? this).Handle); // otherwise clicking elsewhere does not close the menu
            left.Enabled = CenteredTaskbar();
            left.ToolTipText = left.Enabled ? null : "Available when the taskbar icons are centered";
            left.Checked = OnLeft();
            right.Checked = !left.Checked;
        };
        ContextMenuStrip.Items.Add("Exit", null, delegate { Quit = true; Close(); });
        timer.Tick += delegate { Tick(); };
    }

    void AddMouse()
    {
        MouseClick += (o, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            if (e.X < cameraLeft) { OpenTaskManager(); return; }
            main.TrackWindow(); // clicking the bar does not activate it, so the user's window is still the active one
            Native.SetForegroundWindow(Handle);
            shotMenu.Show(this, new Point(cameraLeft, 0), ToolStripDropDownDirection.AboveRight);
        };
        MouseMove += (o, e) =>
        {
            overCamera = e.X >= cameraLeft;
            Cursor = overCamera ? Cursors.Hand : Cursors.Default;
            UpdateTip();
        };
        shotMenu.Items.Add("Full screen", null, delegate { TakeScreenshot(() => Screenshot.Capture(Screen.FromHandle(taskbar).Bounds)); });
        shotMenu.Items.Add("Last active window", null, delegate { TakeScreenshot(() => Screenshot.CaptureWindow(main.lastWindow)); });
        shotMenu.Items.Add("Select area", null, delegate { TakeScreenshot(Screenshot.CaptureSelection); });
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x80000 | 0x8000000 | 0x80 | 0x8; // LAYERED | NOACTIVATE | TOOLWINDOW | TOPMOST
            return cp;
        }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        // Owned by the taskbar, so the window always stays above it. WinForms overrides an owner set in CreateParams.
        Native.SetWindowLongPtr(Handle, -8, taskbar);
        if (main != this) return;
        Tick();
        timer.Start();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.WindowsShutDown) Quit = true;
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            foreach (var bar in others) bar.Dispose();
            others.Clear();
            timer.Dispose();
            tip.Dispose();
            alert.Dispose();
            shotMenu.Dispose();
            measure.Dispose();
            if (font != null) { font.Dispose(); bold.Dispose(); icons.Dispose(); }
        }
        base.Dispose(disposing);
    }

    void Tick()
    {
        if (!Native.IsWindow(taskbar)) { Close(); return; } // Explorer restarted; Main opens a new window. After Application.ExitThread every new window would close at once
        sensors.Read();
        TrackWindow();
        // Both watches must see every reading, so do not short-circuit.
        bool cpuHot = cpuWatch.Update(sensors.CpuDegrees, limits[1]), gpuHot = gpuWatch.Update(sensors.GpuDegrees, limits[3]);
        if (alertsOn && (cpuHot || gpuHot)) Alert(cpuHot, gpuHot);
        FindTaskbars();
        Step();
        foreach (var bar in others) bar.Step();
    }

    // Opens a bar on every new taskbar and closes the ones whose taskbar is gone, e.g. after unplugging a monitor.
    void FindTaskbars()
    {
        others.RemoveAll(bar =>
        {
            if (!bar.IsDisposed && Native.IsWindow(bar.taskbar)) return false;
            bar.Dispose();
            return true;
        });
        for (IntPtr w = IntPtr.Zero; (w = Native.FindWindowEx(IntPtr.Zero, w, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero; )
        {
            if (others.Any(bar => bar.taskbar == w)) continue;
            var added = new Bar(sensors, this, w);
            others.Add(added);
            added.Show();
        }
    }

    // One second of work for one bar.
    void Step()
    {
        UpdateTip();
        bool show = !FullScreenApp();
        if (Visible != show) Visible = show;
        if (!show) return;
        if (ticks++ % 2 == 0 && !scanning)
        {
            scanning = true;
            ThreadPool.QueueUserWorkItem(delegate { try { FindIcons(); } finally { scanning = false; } });
        }
        Render();
    }

    // Finds where the Start button and the program icons begin and end. Runs in the background, because Explorer can answer slowly.
    void FindIcons()
    {
        try
        {
            var request = new CacheRequest();
            request.Add(AutomationElement.BoundingRectangleProperty);
            request.Add(AutomationElement.AutomationIdProperty);
            request.Add(AutomationElement.ClassNameProperty);
            int left = int.MaxValue, right = int.MinValue, widgets = int.MinValue;
            using (request.Activate())
            {
                var buttons = AutomationElement.FromHandle(taskbar).FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button)).Cast<AutomationElement>().ToList();
                if (main != this && Windows11)
                {
                    Native.Rect bar;
                    if (!Native.GetWindowRect(taskbar, out bar)) return;
                    secondTrayLeft = buttons.Where(x => x.Cached.ClassName.StartsWith("SystemTray.") && x.Cached.BoundingRectangle.Width >= 1).Select(x => (int)x.Cached.BoundingRectangle.Left).DefaultIfEmpty(bar.Right).Min();
                }
                int end = TaskbarEnd();
                foreach (var button in buttons)
                {
                    var r = button.Cached.BoundingRectangle;
                    if (r.IsEmpty || r.Width < 1 || r.Left + r.Width / 2 >= end) continue; // with scaling, a tray button can begin a pixel before the tray
                    if (button.Cached.AutomationId == "WidgetsButton") { widgets = (int)r.Right; continue; }
                    left = Math.Min(left, (int)r.Left);
                    right = Math.Max(right, (int)r.Right);
                }
            }
            iconsLeft = left;
            iconsRight = right;
            widgetsRight = widgets;
            BeginInvoke((Action)delegate { if (Visible) Render(); }); // adapt now, not at the next reading
        }
        catch (Exception) { } // Explorer is restarting or busy: keep the last positions. Any other failure only costs the automatic hiding
    }

    // Where the free part of the taskbar ends on the right, or int.MinValue when the taskbar is not ready.
    int TaskbarEnd()
    {
        Native.Rect tray, tasks;
        if (main != this) // a second taskbar has at most a clock there
        {
            if (Windows11) return secondTrayLeft;
            if (Native.GetWindowRect(Native.FindWindowEx(taskbar, IntPtr.Zero, "ClockButton", null), out tray)) return tray.Left;
            return Native.GetWindowRect(taskbar, out tray) ? tray.Right : int.MinValue;
        }
        if (!Native.GetWindowRect(Native.FindWindowEx(taskbar, IntPtr.Zero, "TrayNotifyWnd", null), out tray)) return int.MinValue;
        // Windows 10 puts the news button between the task buttons and the tray
        if (!Windows11 && Native.GetWindowRect(Native.FindWindowEx(taskbar, IntPtr.Zero, "ReBarWindow32", null), out tasks)) return Math.Min(tray.Left, tasks.Right);
        return tray.Left;
    }

    // Hides the least important visible reading. False when only the essentials are left.
    static bool HideNext(bool[] shown)
    {
        foreach (int i in HideOrder)
        {
            if (!shown[i] || i < Labels.Length && shown.Take(Labels.Length).Count(x => x) == 1) continue;
            shown[i] = false;
            return true;
        }
        return false;
    }

    public static bool SelfCheck()
    {
        var all = new[] { true, true, true, true, true, true, true, true, true };
        int steps = 0;
        while (HideNext(all)) steps++;
        var onlyNet = new[] { false, false, false, false, false, true, false, false, false };
        return steps == HideOrder.Length && all[Cpu] && all[Gpu] && !HideNext(onlyNet) && onlyNet[Net];
    }

    void Alert(bool cpuHot, bool gpuHot)
    {
        string text = (cpuHot ? "CPU " + sensors.CpuTemp + " (limit " + limits[1] + "°C)  " : "") + (gpuHot ? "GPU " + sensors.GpuTemp + " (limit " + limits[3] + "°C)" : "");
        alert.Text = "Overheating at " + DateTime.Now.ToString("t");
        alert.Visible = true;
        alert.ShowBalloonTip(10000, "Overheating for 30 seconds", text.Trim(), ToolTipIcon.Warning);
        System.Media.SystemSounds.Exclamation.Play(); // Windows hides notifications during full-screen games
    }

    // Windows moves the taskbar above its owned windows when a full-screen window closes.
    void StayAboveTaskbar()
    {
        for (IntPtr w = Native.GetWindow(Handle, 3); w != IntPtr.Zero; w = Native.GetWindow(w, 3)) // 3 = the next window above
        {
            if (w != taskbar) continue;
            Native.SetWindowPos(Handle, (IntPtr)(-1), 0, 0, 0, 0, 0x13); // topmost; keep size and position, do not activate
            return;
        }
    }

    void UpdateTip()
    {
        string text = overCamera ? "Take a screenshot" : sensors.Peaks + hidden;
        if (tip.GetToolTip(this) != text) tip.SetToolTip(this, text);
    }

    static readonly int OwnId = Process.GetCurrentProcess().Id;

    static bool IsOurs(IntPtr window)
    {
        int pid;
        Native.GetWindowThreadProcessId(window, out pid);
        return pid == OwnId;
    }

    // Remembers the active window, ignoring the desktop, the taskbar and this program.
    void TrackWindow()
    {
        IntPtr w = Native.GetForegroundWindow();
        var name = new StringBuilder(64);
        Native.GetClassName(w, name, name.Capacity);
        string[] shell = { "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Windows.UI.Core.CoreWindow", "XamlExplorerHostIslandWindow", "NotifyIconOverflowWindow", "TopLevelWindowForOverflowXamlIsland" };
        if (w != IntPtr.Zero && !IsOurs(w) && Array.IndexOf(shell, name.ToString()) < 0) lastWindow = w;
    }

    void TakeScreenshot(Func<Bitmap> capture)
    {
        tip.Hide(this);
        if (main.lastWindow != IntPtr.Zero) Native.SetForegroundWindow(main.lastWindow);
        var wait = new System.Windows.Forms.Timer { Interval = 300 }; // let the menu disappear first
        wait.Tick += delegate
        {
            wait.Dispose();
            try
            {
                using (var image = capture())
                {
                    if (image == null) return; // cancelled
                    Screenshot.Save(image);
                }
                shotTime = DateTime.Now;
                Render();
            }
            catch (Exception e)
            {
                alert.Text = "Screenshot failed";
                alert.Visible = true;
                alert.ShowBalloonTip(10000, "Screenshot failed", e.Message, ToolTipIcon.Warning);
            }
        };
        wait.Start();
    }

    static void OpenTaskManager()
    {
        try { Process.Start(Path.Combine(Environment.SystemDirectory, "taskmgr.exe")); }
        catch (System.ComponentModel.Win32Exception) { } // e.g. the administrator prompt was declined
    }

    // A full-screen window keeps hiding this bar after the user switches to another monitor, for as long as it covers the taskbar.
    bool FullScreenApp()
    {
        IntPtr w = Native.GetForegroundWindow();
        var name = new StringBuilder(64);
        Native.GetClassName(w, name, name.Capacity);
        string c = name.ToString();
        if (w != IntPtr.Zero && w != taskbar && !IsOurs(w) && c != "Progman" && c != "WorkerW" && c != "Windows.UI.Core.CoreWindow" && c != "XamlExplorerHostIslandWindow" && CoversMonitor(w))
        {
            fullScreen = w;
            return true;
        }
        Native.Rect cloaked; // attribute 14: not 0 when the window is on another virtual desktop
        if (fullScreen != IntPtr.Zero && Native.IsWindowVisible(fullScreen) && !Native.IsIconic(fullScreen) && CoversMonitor(fullScreen)
            && (Native.DwmGetWindowAttribute(fullScreen, 14, out cloaked, 4) != 0 || cloaked.Left == 0))
            for (IntPtr above = Native.GetWindow(taskbar, 3); above != IntPtr.Zero; above = Native.GetWindow(above, 3))
                if (above == fullScreen) return true;
        fullScreen = IntPtr.Zero;
        return false;
    }

    bool CoversMonitor(IntPtr window)
    {
        Native.Rect r;
        Rectangle screen = Screen.FromHandle(taskbar).Bounds;
        return Native.GetWindowRect(window, out r) && r.Left <= screen.Left && r.Top <= screen.Top && r.Right >= screen.Right && r.Bottom >= screen.Bottom;
    }

    void RenderAll()
    {
        Render();
        foreach (var bar in others) bar.Render();
    }

    void Render()
    {
        StayAboveTaskbar();
        Native.Rect bar;
        int end = TaskbarEnd();
        if (!Native.GetWindowRect(taskbar, out bar) || end == int.MinValue) return;

        float k = Native.GetDpiForWindow(taskbar) / 96f;
        int height = bar.Bottom - bar.Top;
        if (k != fontScale)
        {
            if (font != null) { font.Dispose(); bold.Dispose(); icons.Dispose(); }
            font = new Font("Segoe UI", 14 * k, GraphicsUnit.Pixel);
            bold = new Font("Segoe UI Semibold", 14 * k, GraphicsUnit.Pixel);
            icons = new Font(Windows11 ? "Segoe Fluent Icons" : "Segoe MDL2 Assets", 18 * k, GraphicsUnit.Pixel);
            fontScale = k;
        }
        bool light = LightTaskbar(), onLeft = OnLeft(), saved = DateTime.Now - shotTime < TimeSpan.FromSeconds(2);
        int first = iconsLeft, last = iconsRight, start = Math.Max(bar.Left, widgetsRight); // far left begins after the widgets button
        int room = first > last ? int.MaxValue : onLeft ? first - start : end - last;
        string now = string.Join("|", sensors.CpuName, sensors.CpuTemp, sensors.CpuLoad, sensors.GpuName, sensors.GpuTemp, sensors.GpuLoad, sensors.Ram, sensors.RamLoad, sensors.Vram, sensors.VramLoad,
            sensors.CpuPower, sensors.GpuPower, sensors.DiskUsed, sensors.DiskLoad, sensors.Upload, sensors.Download,
            string.Join(",", labelColors), string.Join(",", shown), string.Join(",", limits), saved, light, onLeft, k, start, bar.Top, height, end, room);
        if (now == drawn) return;

        Func<string, Font, int> size = (s, f) => (int)Math.Ceiling(measure.MeasureString(s, f, 9999, StringFormat.GenericTypographic).Width);
        Func<string, int> w = s => size(s, font), v = s => size(s, bold); // plain text, labels and values
        int gap = (int)(10 * k), side = 3 * gap / 2;
        Color strong = light ? Color.Black : Color.White, muted = light ? Color.FromArgb(80, 80, 80) : Color.FromArgb(185, 185, 185);
        float line = font.GetHeight(measure), top = (float)Math.Round(height / 2f - line), bottom = (float)Math.Round(height / 2f), middle = (float)Math.Round((height - line) / 2);

        // Lay everything out from left to right first, because the bitmap needs the final width.
        var texts = new List<Action<Graphics>>();
        var separators = new List<int>();
        int pen = gap, width;
        Action<string, Font, Color, int, float> put = (s, f, c, x, y) => texts.Add(g =>
        {
            using (var brush = new SolidBrush(c)) g.DrawString(s, f, brush, x, y, StringFormat.GenericTypographic);
        });
        Action<int, int, float> title = (i, x, y) => put(Labels[i], bold, Shade(ColorValues[labelColors[i]], light), x, y);
        Action<string, Color, int, float> right = (s, c, x, y) => put(s, bold, c, x - v(s), y);
        Func<int, int, int, Color> warn = (value, orange, red) =>
        {
            int level = Level(value, orange, red);
            return level == 0 ? strong : Shade(level == 1 ? 0xFF9F2E : 0xFF5252, light);
        };
        Func<int, Color> full = percent => warn(percent, 90, 95);
        Action nextGroup = () =>
        {
            if (pen == gap) return;
            separators.Add(pen + side);
            pen += 2 * side;
        };

        var fit = (bool[])shown.Clone(); // what is left after hiding what does not fit
        // Groups with one title and two short rows.
        Action<int, string, string, Color, string, string, int> pair = (i, name1, value1, color1, name2, value2, valueWidth) =>
        {
            if (!fit[i]) return;
            nextGroup();
            title(i, pen, top);
            pen += v(Labels[i]) + gap;
            put(name1, font, muted, pen, top);
            put(name2, font, muted, pen, bottom);
            pen += Math.Max(w(name1), w(name2)) + gap / 2 + valueWidth;
            right(value1, color1, pen, top);
            right(value2, strong, pen, bottom);
        };
        do
        {
            texts.Clear();
            separators.Clear();
            pen = gap;
            // Column widths fit the longest texts so the readings do not jump around.
            if (fit[Cpu] || fit[Gpu])
            {
                float y1 = fit[Gpu] ? top : middle, y2 = fit[Cpu] ? bottom : middle;
                if (fit[Cpu]) title(Cpu, pen, y1);
                if (fit[Gpu]) title(Gpu, pen, y2);
                pen += Math.Max(v("CPU"), v("GPU"));
                if (fit[Names])
                {
                    pen += gap;
                    if (fit[Cpu]) put(sensors.CpuName, font, strong, pen, y1);
                    if (fit[Gpu]) put(sensors.GpuName, font, strong, pen, y2);
                    pen += Math.Max(fit[Cpu] ? w(sensors.CpuName) : 0, fit[Gpu] ? w(sensors.GpuName) : 0);
                }
                pen += gap + v("100°C");
                if (fit[Cpu]) right(sensors.CpuTemp, warn(sensors.CpuDegrees, limits[0], limits[1]), pen, y1);
                if (fit[Gpu]) right(sensors.GpuTemp, warn(sensors.GpuDegrees, limits[2], limits[3]), pen, y2);
                pen += gap + v("100%");
                if (fit[Cpu]) right(sensors.CpuLoad, strong, pen, y1);
                if (fit[Gpu]) right(sensors.GpuLoad, strong, pen, y2);
                if (fit[Power])
                {
                    pen += gap + v("888 W");
                    if (fit[Cpu]) right(sensors.CpuPower, strong, pen, y1);
                    if (fit[Gpu]) right(sensors.GpuPower, strong, pen, y2);
                }
            }
            if (fit[Ram] || fit[Vram])
            {
                nextGroup();
                float y1 = fit[Vram] ? top : middle, y2 = fit[Ram] ? bottom : middle;
                if (fit[Ram]) title(Ram, pen, y1);
                if (fit[Vram]) title(Vram, pen, y2);
                pen += v(fit[Vram] ? "VRAM" : "RAM") + gap;
                if (fit[Ram]) put(sensors.Ram, bold, strong, pen, y1);
                if (fit[Vram]) put(sensors.Vram, bold, strong, pen, y2);
                pen += v("188,8 / 188,8 GB") + gap + v("100%");
                if (fit[Ram]) right(sensors.RamLoad, full(sensors.RamPercent), pen, y1);
                if (fit[Vram]) right(sensors.VramLoad, full(sensors.VramPercent), pen, y2);
            }
            pair(Disk, "used", sensors.DiskUsed, full(sensors.DiskPercent), "active", sensors.DiskLoad, Math.Max(v("888 / 888 GB"), v("8,88 / 8,88 TB")));
            pair(Net, "↑", sensors.Upload, strong, "↓", sensors.Download, Math.Max(v("8888 KB/s"), v("888,8 MB/s")));

            cameraLeft = int.MaxValue;
            if (fit[Camera])
            {
                nextGroup();
                string glyph = saved ? "\uE73E" : "\uE722"; // check mark, camera
                cameraLeft = pen - side;
                put(glyph, icons, saved ? Shade(0x4ADE80, light) : strong, pen, (float)Math.Round((height - icons.GetHeight(measure)) / 2));
                pen += size("\uE722", icons);
            }
            width = pen + gap;
        } while (width > room && HideNext(fit));
        string[] names = { "CPU", "GPU", "RAM", "VRAM", "DISK", "NET", "names", "power", "camera" };
        string missing = string.Join(", ", names.Where((n, i) => shown[i] && !fit[i] && (i != Names && i != Power || fit[Cpu] || fit[Gpu])));
        hidden = missing == "" ? "" : "\nNo room for: " + missing;

        using (var bmp = new Bitmap(width, height, PixelFormat.Format32bppPArgb))
        {
            using (var g = Graphics.FromImage(bmp))
            using (var thin = new Pen(Color.FromArgb(70, strong), Math.Max(1, (int)k)))
            {
                g.Clear(Color.FromArgb(1, 0, 0, 0)); // almost transparent, but still catches the mouse
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                foreach (var text in texts) text(g);
                foreach (int x in separators) g.DrawLine(thin, x, top + 4 * k, x, bottom + line - 4 * k);
            }
            Present(bmp, onLeft ? start : end - width, bar.Top);
        }
        drawn = now;
    }

    // 0 = normal, 1 = orange, 2 = red
    public static int Level(int value, int orange, int red) { return value > red ? 2 : value > orange ? 1 : 0; }

    // The colors are chosen for a dark taskbar, so a light one gets a darker shade.
    static Color Shade(int rgb, bool light)
    {
        double f = light ? 0.55 : 1;
        return Color.FromArgb((int)((rgb >> 16 & 255) * f), (int)((rgb >> 8 & 255) * f), (int)((rgb & 255) * f));
    }

    ToolStripMenuItem ShowMenu()
    {
        var menu = new ToolStripMenuItem("Show");
        for (int i = 0; i < shown.Length; i++)
        {
            int item = i;
            string key = "Show" + (i < Labels.Length ? Labels[i] : i == Names ? "Names" : i == Power ? "Power" : "Camera");
            shown[i] = !0.Equals(Registry.GetValue(Settings, key, 1));
            if (i == Labels.Length) menu.DropDownItems.Add(new ToolStripSeparator());
            var entry = new ToolStripMenuItem(i < Labels.Length ? Labels[i] : i == Names ? "CPU and GPU names" : i == Power ? "CPU and GPU power (W)" : "Screenshot button") { Checked = shown[i] };
            entry.Click += delegate
            {
                // Something has to stay visible, otherwise there is nothing left to right-click.
                if (item < Labels.Length && shown[item] && Array.FindAll(Labels, x => shown[Array.IndexOf(Labels, x)]).Length == 1) return;
                shown[item] = entry.Checked = !shown[item];
                Registry.SetValue(Settings, key, shown[item] ? 1 : 0);
                RenderAll();
            };
            menu.DropDownItems.Add(entry);
        }
        if (Array.IndexOf(shown, true, 0, Labels.Length) < 0) shown[Cpu] = ((ToolStripMenuItem)menu.DropDownItems[0]).Checked = true;
        // Stay open so several items can be changed at once.
        menu.DropDown.Closing += (o, e) => e.Cancel = e.CloseReason == ToolStripDropDownCloseReason.ItemClicked;
        return menu;
    }

    ToolStripMenuItem LimitMenu()
    {
        var menu = new ToolStripMenuItem("Temperature limits");
        for (int i = 0; i < limits.Length; i++)
        {
            int limit = i;
            object saved = Registry.GetValue(Settings, LimitKeys[i], null);
            if (saved is int) limits[i] = (int)saved;
            var sub = new ToolStripMenuItem(LimitNames[i]);
            for (int degrees = 50; degrees <= 100; degrees += 5)
            {
                int value = degrees;
                sub.DropDownItems.Add(new ToolStripMenuItem(value + "°C", null, delegate
                {
                    limits[limit] = value;
                    Registry.SetValue(Settings, LimitKeys[limit], value);
                    RenderAll();
                }) { Tag = value });
            }
            sub.DropDownOpening += delegate
            {
                foreach (ToolStripMenuItem item in sub.DropDownItems)
                {
                    int value = (int)item.Tag;
                    item.Checked = value == limits[limit];
                    item.Enabled = limit % 2 == 0 ? value < limits[limit + 1] : value > limits[limit - 1]; // orange stays below red
                }
            };
            menu.DropDownItems.Add(sub);
        }
        return menu;
    }

    ToolStripMenuItem ColorMenu()
    {
        var menu = new ToolStripMenuItem("Label colors");
        for (int i = 0; i < Labels.Length; i++)
        {
            int label = i;
            int saved = Array.IndexOf(ColorNames, Registry.GetValue(Settings, Labels[i] + "Color", null) as string);
            labelColors[i] = saved >= 0 ? saved : Array.IndexOf(ColorNames, DefaultColors[i]);
            var sub = new ToolStripMenuItem(Labels[i]);
            for (int j = 0; j < ColorNames.Length; j++)
            {
                int color = j;
                var swatch = new Bitmap(16, 16);
                using (var g = Graphics.FromImage(swatch))
                using (var brush = new SolidBrush(Shade(ColorValues[j], false))) g.FillRectangle(brush, 2, 2, 12, 12);
                sub.DropDownItems.Add(new ToolStripMenuItem(ColorNames[j], swatch, delegate
                {
                    labelColors[label] = color;
                    Registry.SetValue(Settings, Labels[label] + "Color", ColorNames[color]);
                    RenderAll();
                }));
            }
            sub.DropDownOpening += delegate
            {
                for (int j = 0; j < ColorNames.Length; j++) ((ToolStripMenuItem)sub.DropDownItems[j]).Checked = j == labelColors[label];
            };
            menu.DropDownItems.Add(sub);
        }
        return menu;
    }

    void SetPosition(string value)
    {
        Registry.SetValue(Settings, "Position", value);
        RenderAll();
    }

    // The left end is only free when the Start button and icons are centered (the Windows 11 default).
    static bool OnLeft() { return CenteredTaskbar() && (Registry.GetValue(Settings, "Position", null) as string) == "Left"; }

    static readonly bool Windows11 = int.Parse((string)Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuildNumber", "0")) >= 22000;

    static bool CenteredTaskbar()
    {
        if (!Windows11) return false;
        object v = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarAl", 1);
        return !(v is int) || (int)v != 0;
    }

    static bool LightTaskbar()
    {
        object v = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 0);
        return v is int && (int)v == 1;
    }

    void Present(Bitmap bmp, int x, int y)
    {
        IntPtr dc = Native.CreateCompatibleDC(IntPtr.Zero);
        IntPtr hbmp = bmp.GetHbitmap(Color.FromArgb(0));
        IntPtr old = Native.SelectObject(dc, hbmp);
        try
        {
            var pos = new Point(x, y);
            var size = bmp.Size;
            var src = Point.Empty;
            int blend = 0x01FF0000; // AC_SRC_OVER, alpha 255, AC_SRC_ALPHA
            Native.UpdateLayeredWindow(Handle, IntPtr.Zero, ref pos, ref size, dc, ref src, 0, ref blend, 2);
        }
        finally
        {
            Native.SelectObject(dc, old);
            Native.DeleteObject(hbmp);
            Native.DeleteDC(dc);
        }
    }
}

static class Screenshot
{
    public static Bitmap Capture(Rectangle area)
    {
        var image = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppRgb);
        try
        {
            using (var g = Graphics.FromImage(image)) g.CopyFromScreen(area.Location, Point.Empty, area.Size);
            return image;
        }
        catch { image.Dispose(); throw; }
    }

    public static Bitmap CaptureWindow(IntPtr window)
    {
        Native.Rect r;
        // The frame Windows draws; GetWindowRect would add the invisible resize borders.
        if (Native.IsIconic(window) || Native.DwmGetWindowAttribute(window, 9, out r, Marshal.SizeOf(typeof(Native.Rect))) != 0)
            throw new InvalidOperationException("There is no active window to capture.");
        var area = Rectangle.Intersect(Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom), SystemInformation.VirtualScreen);
        if (area.IsEmpty) throw new InvalidOperationException("The window is outside the screen.");
        return Capture(area);
    }

    public static Bitmap CaptureSelection()
    {
        using (var screen = Capture(SystemInformation.VirtualScreen))
        using (var picker = new AreaPicker(screen))
            return picker.ShowDialog() == DialogResult.OK ? screen.Clone(picker.Area, screen.PixelFormat) : null;
    }

    public static void Save(Bitmap image)
    {
        string folder;
        Marshal.ThrowExceptionForHR(Native.SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, IntPtr.Zero, out folder)); // Downloads
        string name = Path.Combine(folder, "Screenshot " + DateTime.Now.ToString("yyyy-MM-dd HH.mm.ss", CultureInfo.InvariantCulture)), path = name + ".png";
        for (int i = 2; File.Exists(path); i++) path = name + " (" + i + ").png";
        image.Save(path, ImageFormat.Png);
        Clipboard.SetDataObject(new DataObject(DataFormats.Bitmap, image), true, 10, 100); // retries while another program holds the clipboard
    }
}

// Covers the screen with a dimmed picture of it; drag to choose an area, Esc or the right button cancels.
sealed class AreaPicker : Form
{
    public Rectangle Area;
    readonly Bitmap screen, dimmed;
    Point start;
    bool dragging;

    public AreaPicker(Bitmap screen)
    {
        this.screen = screen;
        dimmed = new Bitmap(screen.Width, screen.Height, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(dimmed))
        using (var shade = new SolidBrush(Color.FromArgb(120, 0, 0, 0)))
        {
            g.DrawImageUnscaled(screen, 0, 0);
            g.FillRectangle(shade, 0, 0, screen.Width, screen.Height);
        }
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = SystemInformation.VirtualScreen;
        ShowInTaskbar = false;
        TopMost = true;
        DoubleBuffered = true;
        KeyPreview = true;
        Cursor = Cursors.Cross;
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Activate();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape) DialogResult = DialogResult.Cancel;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Right) DialogResult = DialogResult.Cancel;
        if (e.Button != MouseButtons.Left) return;
        start = e.Location;
        dragging = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!dragging) return;
        var old = Area;
        Area = Rectangle.Intersect(ClientRectangle, Rectangle.FromLTRB(Math.Min(start.X, e.X), Math.Min(start.Y, e.Y), Math.Max(start.X, e.X), Math.Max(start.Y, e.Y)));
        var changed = old.IsEmpty ? Area : Rectangle.Union(old, Area);
        changed.Inflate(3, 3);
        Invalidate(changed);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left || !dragging) return;
        dragging = false;
        if (Area.Width > 2 && Area.Height > 2) DialogResult = DialogResult.OK;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.DrawImage(dimmed, e.ClipRectangle, e.ClipRectangle, GraphicsUnit.Pixel);
        if (Area.Width < 1 || Area.Height < 1) return;
        e.Graphics.DrawImage(screen, Area, Area, GraphicsUnit.Pixel);
        using (var pen = new Pen(Color.White)) e.Graphics.DrawRectangle(pen, Area.X - 1, Area.Y - 1, Area.Width + 1, Area.Height + 1);
    }

    protected override void OnPaintBackground(PaintEventArgs e) { }

    protected override void Dispose(bool disposing)
    {
        if (disposing) dimmed.Dispose();
        base.Dispose(disposing);
    }
}

sealed class DarkRenderer : ToolStripProfessionalRenderer
{
    public DarkRenderer() : base(new DarkColors()) { RoundedEdges = false; }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        // The base class ignores TextColor for disabled items, so draw the text here.
        TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, e.TextRectangle, e.Item.Enabled ? Color.White : Color.Gray, e.TextFormat);
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
    {
        e.ArrowColor = Color.White;
        base.OnRenderArrow(e);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        var box = e.ImageRectangle;
        box.Inflate(2, 2);
        if (e.Item.Image != null) { using (var pen = new Pen(Color.White, 2)) e.Graphics.DrawRectangle(pen, box); }
        else TextRenderer.DrawText(e.Graphics, "✓", e.Item.Font, box, Color.White);
    }

    sealed class DarkColors : ProfessionalColorTable
    {
        static readonly Color Back = Color.FromArgb(44, 44, 44), Hover = Color.FromArgb(70, 70, 70);
        public override Color ToolStripDropDownBackground { get { return Back; } }
        public override Color ImageMarginGradientBegin { get { return Back; } }
        public override Color ImageMarginGradientMiddle { get { return Back; } }
        public override Color ImageMarginGradientEnd { get { return Back; } }
        public override Color MenuBorder { get { return Hover; } }
        public override Color MenuItemBorder { get { return Hover; } }
        public override Color MenuItemSelected { get { return Hover; } }
        public override Color MenuItemSelectedGradientBegin { get { return Hover; } }
        public override Color MenuItemSelectedGradientEnd { get { return Hover; } }
        public override Color SeparatorDark { get { return Hover; } }
    }
}

static class Native
{
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] public struct GpuMemory { public uint Version; public ulong Total, Reserved, Free, Used; }
    [StructLayout(LayoutKind.Sequential)] public struct Utilization { public uint Gpu, Memory; }
    [StructLayout(LayoutKind.Sequential)]
    public struct MemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhys, AvailPhys, TotalPage, AvailPage, TotalVirtual, AvailVirtual, AvailExtended;
    }

    [DllImport("kernel32.dll")] public static extern bool GlobalMemoryStatusEx(ref MemoryStatus m);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr LoadLibrary(string path);
    [DllImport("iphlpapi.dll")] public static extern int GetBestInterface(uint destination, out uint index);
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr c);
    [DllImport("user32.dll")] public static extern int GetDpiForWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern int GetWindowThreadProcessId(IntPtr h, out int pid);
    [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr h, int relation);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int height, int flags);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr h, int attribute, out Rect value, int size);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] public static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, out string path);
    [DllImport("user32.dll")] public static extern IntPtr SetWindowLongPtr(IntPtr h, int index, IntPtr value);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out Rect r);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string c, string t);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowEx(IntPtr p, IntPtr a, string c, string t);
    [DllImport("user32.dll")] public static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dst, ref Point pos, ref Size size, IntPtr src, ref Point srcPos, int key, ref int blend, int flags);
    [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
    [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr o);
    [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] public static extern int nvmlInit_v2();
    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] public static extern int nvmlShutdown();
    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] public static extern int nvmlDeviceGetHandleByIndex_v2(uint i, out IntPtr dev);
    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)] public static extern int nvmlDeviceGetName(IntPtr dev, StringBuilder name, uint length);
    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] public static extern int nvmlDeviceGetTemperature(IntPtr dev, int sensor, out uint t);
    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] public static extern int nvmlDeviceGetUtilizationRates(IntPtr dev, out Utilization u);
    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] public static extern int nvmlDeviceGetMemoryInfo_v2(IntPtr dev, ref GpuMemory m);
    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] public static extern int nvmlDeviceGetPowerUsage(IntPtr dev, out uint milliwatts);

    [DllImport("PawnIOLib.dll")] public static extern int pawnio_open(out IntPtr h);
    [DllImport("PawnIOLib.dll")] public static extern int pawnio_load(IntPtr h, byte[] blob, UIntPtr size);
    [DllImport("PawnIOLib.dll", CharSet = CharSet.Ansi)] public static extern int pawnio_execute(IntPtr h, string name, ulong[] input, UIntPtr inCount, [Out] ulong[] output, UIntPtr outCount, out UIntPtr returned);
    [DllImport("PawnIOLib.dll")] public static extern int pawnio_close(IntPtr h);
}
