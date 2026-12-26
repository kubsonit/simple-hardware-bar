// Simple Hardware Bar: CPU/GPU name, temperature and load, RAM usage and network speed on the Windows 11 taskbar. Build with build.ps1.
using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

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
            using (var s = new Sensors())
            {
                s.Read();
                Thread.Sleep(1000);
                s.Read();
                File.WriteAllText(args[1], string.Format("CPU {0} {1} {2}\r\nGPU {3} {4} {5}\r\nRAM {6} {7}\r\nNET up {8} down {9}\r\nCPU sensor: {10}\r\n",
                    s.CpuName, s.CpuTemp, s.CpuLoad, s.GpuName, s.GpuTemp, s.GpuLoad, s.Ram, s.RamLoad, s.Upload, s.Download, s.CpuTempStatus));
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
                // Restarting Explorer destroys the taskbar and our window with it, so create the window again.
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
    public string CpuName = "", GpuName = "", CpuTemp = None, CpuLoad = None, GpuTemp = None, GpuLoad = None, Ram = None, RamLoad = None, Upload = None, Download = None, CpuTempStatus = "";

    PerformanceCounter cpu;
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
        CpuTemp = ReadMsr(0x1A2, out target) && ReadMsr(0x1B1, out status) ? DecodeCpuTemp(target, status) + "°C" : None;

        ReadGpu();

        var m = new Native.MemoryStatus();
        m.Length = (uint)Marshal.SizeOf(m);
        const double GB = 1024.0 * 1024 * 1024;
        bool ok = Native.GlobalMemoryStatusEx(ref m);
        Ram = ok ? string.Format(CultureInfo.CurrentCulture, "{0:0.0} / {1:0.0} GB", (m.TotalPhys - m.AvailPhys) / GB, m.TotalPhys / GB) : None;
        RamLoad = ok ? m.Load + "%" : None;

        ReadNet();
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
        GpuTemp = GpuLoad = None;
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
            if (okT) GpuTemp = t + "°C";
            if (okU) GpuLoad = u.Gpu + "%";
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
    }
}

sealed class Bar : Form
{
    public static bool Quit;
    const string Settings = @"HKEY_CURRENT_USER\Software\SimpleHardwareBar";
    readonly Sensors sensors;
    readonly IntPtr taskbar = Native.FindWindow("Shell_TrayWnd", null);
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 1000 };

    public Bar(Sensors s)
    {
        sensors = s;
        Text = "Simple Hardware Bar";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ContextMenuStrip = new ContextMenuStrip();
        var left = new ToolStripMenuItem("Far left", null, delegate { SetPosition("Left"); });
        var right = new ToolStripMenuItem("Next to the tray icons", null, delegate { SetPosition("Right"); });
        ContextMenuStrip.Items.AddRange(new ToolStripItem[] { left, right, new ToolStripSeparator() });
        ContextMenuStrip.Opening += delegate
        {
            left.Enabled = CenteredTaskbar();
            left.ToolTipText = left.Enabled ? null : "Available when the taskbar icons are centered";
            left.Checked = OnLeft();
            right.Checked = !left.Checked;
        };
        ContextMenuStrip.Items.Add("Exit", null, delegate { Quit = true; Close(); });
        timer.Tick += delegate { Tick(); };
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
        if (disposing) timer.Dispose();
        base.Dispose(disposing);
    }

    void Tick()
    {
        sensors.Read();
        bool show = !FullScreenApp();
        if (Visible != show) Visible = show;
        if (show) Render();
    }

    bool FullScreenApp()
    {
        IntPtr w = Native.GetForegroundWindow();
        var name = new StringBuilder(64);
        Native.GetClassName(w, name, name.Capacity);
        string c = name.ToString();
        if (w == IntPtr.Zero || c == "Progman" || c == "WorkerW" || c == "Windows.UI.Core.CoreWindow" || c == "XamlExplorerHostIslandWindow") return false;
        Native.Rect r;
        Native.GetWindowRect(w, out r);
        Rectangle screen = Screen.FromHandle(taskbar).Bounds;
        return r.Left <= screen.Left && r.Top <= screen.Top && r.Right >= screen.Right && r.Bottom >= screen.Bottom && w != taskbar;
    }

    // shortcut: main taskbar only; extend when a second monitor is needed.
    void Render()
    {
        Native.Rect bar, tray;
        IntPtr trayWnd = Native.FindWindowEx(taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
        if (!Native.GetWindowRect(taskbar, out bar) || !Native.GetWindowRect(trayWnd, out tray)) return;

        float k = Native.GetDpiForWindow(taskbar) / 96f;
        int height = bar.Bottom - bar.Top;
        using (var font = new Font("Segoe UI", 14 * k, GraphicsUnit.Pixel))
        using (var bold = new Font("Segoe UI Semibold", 14 * k, GraphicsUnit.Pixel))
        using (var probe = new Bitmap(1, 1))
        using (var mg = Graphics.FromImage(probe))
        {
            mg.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            Func<string, Font, int> size = (s, f) => (int)Math.Ceiling(mg.MeasureString(s, f, 9999, StringFormat.GenericTypographic).Width);
            Func<string, int> w = s => size(s, font), v = s => size(s, bold); // labels, values
            int gap = (int)(10 * k);
            // Sized for the longest texts so the readings do not jump around.
            int label = Math.Max(w("GPU"), Math.Max(w("RAM"), w("NET"))), name = Math.Max(w(sensors.CpuName), w(sensors.GpuName)), temp = v("100°C"), load = v("100%");
            int arrow = w("↑") + gap / 2, rate = Math.Max(v("8888 KB/s"), v("888,8 MB/s"));
            int third = Math.Max(v("188,8 / 188,8 GB") + gap + load, 2 * (arrow + rate) + gap);
            int x1 = gap, xn = x1 + label + gap, x2 = xn + name + gap + temp, x3 = x2 + gap + load, x4 = x3 + 3 * gap, x5 = x4 + label + gap, x6 = x5 + third;
            int width = x6 + gap;

            using (var bmp = new Bitmap(width, height, PixelFormat.Format32bppPArgb))
            {
                bool light = LightTaskbar();
                using (var g = Graphics.FromImage(bmp))
                using (var strong = new SolidBrush(light ? Color.Black : Color.White))
                using (var muted = new SolidBrush(light ? Color.FromArgb(80, 80, 80) : Color.FromArgb(185, 185, 185)))
                {
                    g.Clear(Color.FromArgb(1, 0, 0, 0)); // almost transparent, but still catches the right mouse button
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    float line = font.GetHeight(g), y1 = (float)Math.Round(height / 2f - line), y2 = (float)Math.Round(height / 2f);
                    Action<string, float, float> text = (s, x, y) => g.DrawString(s, font, muted, x, y, StringFormat.GenericTypographic);
                    Action<string, float, float> value = (s, x, y) => g.DrawString(s, bold, strong, x, y, StringFormat.GenericTypographic);
                    Action<string, float, float> right = (s, x, y) => value(s, x - v(s), y);
                    text("CPU", x1, y1); text(sensors.CpuName, xn, y1); right(sensors.CpuTemp, x2, y1); right(sensors.CpuLoad, x3, y1);
                    text("GPU", x1, y2); text(sensors.GpuName, xn, y2); right(sensors.GpuTemp, x2, y2); right(sensors.GpuLoad, x3, y2);
                    text("RAM", x4, y1); value(sensors.Ram, x5, y1); right(sensors.RamLoad, x6, y1);
                    text("NET", x4, y2);
                    text("↑", x5, y2); right(sensors.Upload, x5 + arrow + rate, y2);
                    text("↓", x6 - rate - arrow, y2); right(sensors.Download, x6, y2);
                }
                Present(bmp, OnLeft() ? bar.Left : tray.Left - width, bar.Top);
            }
        }
    }

    void SetPosition(string value)
    {
        Registry.SetValue(Settings, "Position", value);
        Render();
    }

    // The left end is only free when the Start button and icons are centered (the Windows 11 default).
    static bool OnLeft() { return CenteredTaskbar() && (Registry.GetValue(Settings, "Position", null) as string) == "Left"; }

    static bool CenteredTaskbar()
    {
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

static class Native
{
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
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

    [DllImport("PawnIOLib.dll")] public static extern int pawnio_open(out IntPtr h);
    [DllImport("PawnIOLib.dll")] public static extern int pawnio_load(IntPtr h, byte[] blob, UIntPtr size);
    [DllImport("PawnIOLib.dll", CharSet = CharSet.Ansi)] public static extern int pawnio_execute(IntPtr h, string name, ulong[] input, UIntPtr inCount, [Out] ulong[] output, UIntPtr outCount, out UIntPtr returned);
    [DllImport("PawnIOLib.dll")] public static extern int pawnio_close(IntPtr h);
}
