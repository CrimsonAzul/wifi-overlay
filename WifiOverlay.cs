// Wi-Fi Overlay - a small always-on-top window that shows whether the Wi-Fi (or Ethernet) link or the internet is the problem.
// It pings your own router (the link) plus 1.1.1.1 and 8.8.8.8 (internet). It changes no network settings.
// Build with build.ps1 (uses the C# compiler that ships with Windows, so C# 5 syntax only).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;
using Path = System.IO.Path;

[assembly: AssemblyTitle("Wi-Fi Overlay")]
[assembly: AssemblyProduct("Wi-Fi Overlay")]
[assembly: AssemblyVersion("1.2.0.0")]
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]      // never load a library from the program's own folder

namespace WifiOverlay
{
    enum Level { Starting, Good, Shaky, Bad, NoInternet, NoWifi }

    static class Native
    {
        [DllImport("wlanapi")] public static extern uint WlanOpenHandle(uint version, IntPtr reserved, out uint negotiated, out IntPtr handle);
        [DllImport("wlanapi")] public static extern uint WlanCloseHandle(IntPtr handle, IntPtr reserved);
        [DllImport("wlanapi")] public static extern uint WlanEnumInterfaces(IntPtr handle, IntPtr reserved, out IntPtr list);
        [DllImport("wlanapi")] public static extern uint WlanQueryInterface(IntPtr handle, ref Guid iface, uint opcode, IntPtr reserved, out uint size, out IntPtr data, IntPtr type);
        [DllImport("wlanapi")] public static extern void WlanFreeMemory(IntPtr p);

        [DllImport("user32")] public static extern int GetWindowLong(IntPtr h, int index);
        [DllImport("user32")] public static extern int SetWindowLong(IntPtr h, int index, int value);
        [DllImport("user32")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32")] public static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32")] public static extern bool RegisterHotKey(IntPtr h, int id, uint modifiers, uint key);
        [DllImport("user32")] public static extern bool UnregisterHotKey(IntPtr h, int id);
        [DllImport("user32")] public static extern bool DestroyIcon(IntPtr h);
        [DllImport("user32")] static extern short GetAsyncKeyState(int key);
        [DllImport("user32")] static extern bool GetCursorPos(out System.Drawing.Point p);
        [DllImport("user32")] static extern IntPtr WindowFromPoint(System.Drawing.Point p);
        [DllImport("user32")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        public static bool Clicked() { int left = GetAsyncKeyState(1), right = GetAsyncKeyState(2); return ((left | right) & 0x8001) != 0; }       // a mouse button is down, or was since the last time this was asked
        public static bool MouseOverOwnWindow() { System.Drawing.Point p; uint pid; GetCursorPos(out p); GetWindowThreadProcessId(WindowFromPoint(p), out pid); return pid == Process.GetCurrentProcess().Id; }

        public const int GWL_EXSTYLE = -20, WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WM_HOTKEY = 0x312;
        public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    }

    sealed class Link { public bool Connected, Wired; public Guid Id; public int Signal = -1, Channel; public double Rx = -1; }

    // Reads the live Wi-Fi link straight from Windows (much lighter than starting netsh every time).
    sealed class WlanReader : IDisposable
    {
        IntPtr handle = IntPtr.Zero;

        public Link Read()
        {
            var link = new Link();
            uint v;
            if (handle == IntPtr.Zero && Native.WlanOpenHandle(2, IntPtr.Zero, out v, out handle) != 0) { handle = IntPtr.Zero; return link; }
            IntPtr list;
            if (Native.WlanEnumInterfaces(handle, IntPtr.Zero, out list) != 0) { Dispose(); return link; }
            try
            {
                int n = Marshal.ReadInt32(list);
                for (int i = 0; i < n; i++)
                {
                    IntPtr item = IntPtr.Add(list, 8 + i * 532);
                    if (Marshal.ReadInt32(item, 528) != 1) continue;          // 1 = connected
                    var bytes = new byte[16];
                    Marshal.Copy(item, bytes, 0, 16);
                    link.Id = new Guid(bytes);
                    link.Connected = true;
                    break;
                }
            }
            finally { Native.WlanFreeMemory(list); }
            if (!link.Connected) return link;

            // 7 = current connection (needs Windows' location permission); 19 = live quality (does not)
            if (!Query(link.Id, 7, 588, delegate(IntPtr p) { link.Signal = Marshal.ReadInt32(p, 576); link.Rx = Marshal.ReadInt32(p, 580) / 1000.0; }))
                Query(link.Id, 19, 16, delegate(IntPtr p) { link.Signal = Marshal.ReadInt32(p, 4); link.Rx = Marshal.ReadInt32(p, 8) / 1000.0; });
            Query(link.Id, 8, 4, delegate(IntPtr p) { link.Channel = Marshal.ReadInt32(p); });
            return link;
        }

        bool Query(Guid id, uint opcode, int minSize, Action<IntPtr> use)
        {
            uint size; IntPtr data;
            if (Native.WlanQueryInterface(handle, ref id, opcode, IntPtr.Zero, out size, out data, IntPtr.Zero) != 0) return false;
            try { if (size < minSize) return false; use(data); return true; }
            finally { Native.WlanFreeMemory(data); }
        }

        public void Dispose() { if (handle != IntPtr.Zero) { Native.WlanCloseHandle(handle, IntPtr.Zero); handle = IntPtr.Zero; } }
    }

    // Finds a network cable that is in use. Virtual adapters (Docker, WSL, VPNs) also call themselves Ethernet, so only real hardware counts.
    static class Cable
    {
        [DllImport("iphlpapi")] static extern int GetBestInterface(uint address, out int index);
        public sealed class Card { public Guid Id; public bool Ethernet, Up, Gateway; public string Hardware = ""; public int Index; public double Mbps; }

        public static Link Find()
        {
            var cards = new List<Card>(); int best;
            foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
                try
                {
                    var c = new Card { Id = new Guid(n.Id), Up = n.OperationalStatus == OperationalStatus.Up, Mbps = n.Speed / 1e6 };
                    c.Ethernet = n.NetworkInterfaceType == NetworkInterfaceType.Ethernet || n.NetworkInterfaceType == NetworkInterfaceType.GigabitEthernet || n.NetworkInterfaceType == NetworkInterfaceType.FastEthernetT;
                    if (!c.Ethernet && n.NetworkInterfaceType != NetworkInterfaceType.Wireless80211) continue;
                    var ip = n.GetIPProperties(); c.Index = ip.GetIPv4Properties().Index;
                    c.Gateway = ip.GatewayAddresses.Any(g => g.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && g.Address.ToString() != "0.0.0.0");
                    c.Hardware = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Network\{4D36E972-E325-11CE-BFC1-08002BE10318}\" + n.Id + @"\Connection", "PnpInstanceID", "") as string ?? "";
                    cards.Add(c);
                }
                catch (Exception) { }       // an adapter that is just appearing or going away
            if (GetBestInterface(0x01010101, out best) != 0) best = -1;
            return Pick(cards, best);
        }

        // null = no cable in use. When Windows itself prefers the Wi-Fi although a cable is in, the Wi-Fi is what counts.
        public static Link Pick(List<Card> cards, int best)
        {
            var wired = cards.Where(c => c.Ethernet && c.Up && c.Gateway && (c.Hardware.StartsWith(@"PCI\", StringComparison.OrdinalIgnoreCase) || c.Hardware.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase))).ToList();
            if (wired.Count == 0 || cards.Any(c => !c.Ethernet && c.Up && c.Index == best)) return null;
            var use = wired.FirstOrDefault(c => c.Index == best) ?? wired[0];
            return new Link { Connected = true, Wired = true, Id = use.Id, Rx = use.Mbps > 0 ? use.Mbps : -1 };
        }
    }

    sealed class Reading
    {
        public DateTime Time = DateTime.Now;
        public bool Connected, Wired, Silent;            // Silent: this router never answers pings, which is a setting and not a fault
        public int Signal = -1, Channel, RouterMs = -1, Lost, Sent, InternetMs = -1, Score;
        public double Rx = -1, Down, Up;
    }

    static class Score
    {
        // One ping: 100 up to 40 ms, sliding down to 0 at 600 ms. Lost = 0.
        public static double Ping(int ms)
        {
            if (ms < 0) return 0;
            if (ms <= 40) return 100;
            return Math.Max(0, 100 * (1 - Math.Log(ms / 40.0) / Math.Log(15)));
        }

        // Pings can slip through while the router has dropped to a crawl, so its send rate limits the score.
        public static int RateCap(double rx, bool wired)
        {
            if (rx < 0 || wired) return 100;
            return rx <= 2 ? 15 : rx <= 6.5 ? 35 : rx <= 13.5 ? 60 : 100;
        }

        public static Level Verdict(double q) { return q >= 75 ? Level.Good : q < 45 ? Level.Bad : Level.Shaky; }
    }

    sealed class Sampler
    {
        public event Action<Reading> Ready;
        public volatile int EverySeconds = 2;
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        volatile bool stop;
        NetworkInterface nic; string gateway; Guid nicId; DateTime nicRead = DateTime.MinValue;
        Link cable; DateTime cableRead = DateTime.MinValue; volatile bool changed;
        bool routerAnswers; long lastRx = -1, lastTx; DateTime lastBytes;

        public void Start() { var t = new Thread(Loop); t.IsBackground = true; t.Name = "sampler"; t.Start(); }
        public void Stop() { stop = true; wake.Set(); }
        public void Wake() { wake.Set(); }

        void Loop()
        {
            NetworkAddressChangedEventHandler plug = delegate { changed = true; wake.Set(); };      // a cable or a Wi-Fi network came or went
            NetworkChange.NetworkAddressChanged += plug;
            try { Run(); } finally { NetworkChange.NetworkAddressChanged -= plug; }
        }

        Link Current(WlanReader wlan)
        {
            if (changed || (DateTime.UtcNow - cableRead).TotalSeconds >= 15) { if (changed) nicRead = DateTime.MinValue; changed = false; cable = Cable.Find(); cableRead = DateTime.UtcNow; }
            return cable ?? wlan.Read();
        }

        void Run()
        {
            using (var wlan = new WlanReader())
                while (!stop)
                {
                    var clock = Stopwatch.StartNew();
                    try { var r = Measure(wlan); var h = Ready; if (h != null && !stop) h(r); }
                    catch (Exception) { }      // the window shows CHECKING if readings stop arriving
                    wake.WaitOne((int)Math.Max(100, EverySeconds * 1000 - clock.ElapsedMilliseconds));
                }
        }

        void FindGateway(Guid id)
        {
            if (nic != null && id == nicId && gateway != null && (DateTime.UtcNow - nicRead).TotalSeconds < 15) return;
            string old = gateway;
            nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => string.Equals(n.Id, id.ToString("B"), StringComparison.OrdinalIgnoreCase));
            gateway = null;
            if (nic != null)
                foreach (var g in nic.GetIPProperties().GatewayAddresses)
                    if (g.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && g.Address.ToString() != "0.0.0.0") { gateway = g.Address.ToString(); break; }
            if (id != nicId) lastRx = -1;
            if (gateway != old) routerAnswers = false;
            nicId = id; nicRead = DateTime.UtcNow;
        }

        static int Result(Task<PingReply> t)
        {
            try { return t != null && t.Wait(3000) && t.Result.Status == IPStatus.Success ? (int)t.Result.RoundtripTime : -1; }
            catch (Exception) { return -1; }
        }

        static Task<PingReply> Send(List<Ping> all, string host, int timeout, byte[] data)
        {
            var p = new Ping(); all.Add(p);
            try { return p.SendPingAsync(host, timeout, data, new PingOptions(64, false)); } catch (Exception) { return null; }
        }

        Reading Measure(WlanReader wlan)
        {
            var r = new Reading();
            var before = Current(wlan);
            if (before.Connected) FindGateway(before.Id); else { nic = null; gateway = null; lastRx = -1; }

            int count = EverySeconds <= 1 ? 10 : EverySeconds <= 2 ? 6 : 5;
            var pings = new List<Ping>();
            var router = new List<Task<PingReply>>();
            var big = new byte[1400]; var small = new byte[32];
            if (gateway != null) for (int i = 0; i < count; i++) router.Add(Send(pings, gateway, 800, big));
            var a = Send(pings, "1.1.1.1", 1500, small); var b = Send(pings, "8.8.8.8", 1500, small);

            var times = router.Select(Result).ToList();
            int na = Result(a), nb = Result(b);
            foreach (var p in pings) p.Dispose();
            r.InternetMs = na < 0 ? nb : nb < 0 ? na : Math.Min(na, nb);

            var link = before.Wired ? before : wlan.Read();     // after the pings, so the rate is the one they were sent at
            r.Connected = link.Connected; r.Wired = link.Wired; r.Signal = link.Signal; r.Channel = link.Channel; r.Rx = link.Rx;
            var ok = times.Where(x => x >= 0).OrderBy(x => x).ToList();
            r.Sent = times.Count; r.Lost = times.Count - ok.Count;
            if (ok.Count > 0) { r.RouterMs = ok[ok.Count / 2]; routerAnswers = true; }

            double score = 0;
            if (r.Connected && times.Count > 0)
            {
                score = times.Average(x => Score.Ping(x));
                // some routers and hotspots never answer pings: judge those by the internet reply instead
                if (!routerAnswers && r.InternetMs >= 0) score = Score.Ping(r.InternetMs / 3);
                r.Silent = !routerAnswers && r.InternetMs >= 0;
                score = Math.Min(score, Score.RateCap(r.Rx, r.Wired));
            }
            r.Score = (int)Math.Round(score);

            if (nic != null)
            {
                try
                {
                    var s = nic.GetIPv4Statistics(); var now = DateTime.UtcNow;
                    double sec = Math.Max(0.3, (now - lastBytes).TotalSeconds);
                    if (lastRx >= 0 && s.BytesReceived >= lastRx && s.BytesSent >= lastTx) { r.Down = (s.BytesReceived - lastRx) * 8e-6 / sec; r.Up = (s.BytesSent - lastTx) * 8e-6 / sec; }
                    lastRx = s.BytesReceived; lastTx = s.BytesSent; lastBytes = now;
                }
                catch (Exception) { lastRx = -1; }
            }
            r.Time = DateTime.Now;
            return r;
        }
    }

    // key=value file next to the program
    sealed class Settings
    {
        readonly string file; readonly Dictionary<string, string> d = new Dictionary<string, string>();
        public Settings(string path)
        {
            file = path;
            try { foreach (var l in File.ReadAllLines(path)) { int i = l.IndexOf('='); if (i > 0) d[l.Substring(0, i).Trim()] = l.Substring(i + 1).Trim(); } } catch (Exception) { }
        }
        public string Get(string k, string def, params string[] allowed) { string v; return d.TryGetValue(k, out v) && (allowed.Length == 0 || allowed.Contains(v)) ? v : def; }
        public double Num(string k, double def)
        {
            string v; double x;
            return d.TryGetValue(k, out v) && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out x) && !double.IsNaN(x) && !double.IsInfinity(x) ? x : def;
        }
        public bool On(string k) { return Get(k, "0") == "1"; }
        public void Set(string k, object v)
        {
            d[k] = Convert.ToString(v, CultureInfo.InvariantCulture);
            try
            {
                // written fully to disk first and swapped in afterwards, so a power cut can't leave an empty file
                var b = Encoding.UTF8.GetBytes(string.Join(Environment.NewLine, d.OrderBy(p => p.Key).Select(p => p.Key + "=" + p.Value)) + Environment.NewLine); string tmp = file + ".new";
                using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write)) { f.Write(b, 0, b.Length); f.Flush(true); }
                if (File.Exists(file)) File.Replace(tmp, file, null); else File.Move(tmp, file);
            }
            catch (Exception) { }
        }
    }

    // last 60 readings as little bars
    sealed class Spark : FrameworkElement
    {
        readonly List<int> scores = new List<int>();
        public void Add(int s) { scores.Add(s); if (scores.Count > 60) scores.RemoveAt(0); InvalidateVisual(); }
        protected override void OnRender(DrawingContext dc)
        {
            const double gap = 1; double w = (ActualWidth - 59 * gap) / 60, h = ActualHeight;
            for (int i = 0; i < 60; i++)
            {
                int k = i - (60 - scores.Count); double x = i * (w + gap);
                if (k < 0) { dc.DrawRectangle(Look.Faint, null, new Rect(x, h - 2, w, 2)); continue; }
                double bh = Math.Max(3, h * scores[k] / 100.0);
                dc.DrawRectangle(Look.Of(Score.Verdict(scores[k])), null, new Rect(x, h - bh, w, bh));
            }
        }
    }

    static class Look
    {
        public static readonly Brush Text = B(0xF2, 0xF4, 0xF7), Label = B(0xA9, 0xB2, 0xBD), Faint = B(0x4A, 0x52, 0x5C);
        static readonly Brush good = B(0x4C, 0xC3, 0x5E), shaky = B(0xEC, 0xB9, 0x3F), bad = B(0xFF, 0x5D, 0x54), net = B(0xFF, 0x8F, 0x3D), off = B(0xA0, 0xA8, 0xB2);
        static Brush B(byte r, byte g, byte b) { var x = new SolidColorBrush(Color.FromRgb(r, g, b)); x.Freeze(); return x; }
        public static Brush Of(Level l)
        {
            switch (l) { case Level.Good: return good; case Level.Shaky: return shaky; case Level.Bad: return bad; case Level.NoInternet: return net; default: return off; }
        }
    }

    sealed partial class Overlay : Window
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunName = "WifiOverlay";
        readonly string folder; readonly Settings cfg; readonly Sampler sampler = new Sampler();
        readonly Border card = new Border(); readonly StackPanel details = new StackPanel(); readonly StackPanel extra = new StackPanel();
        readonly Ellipse dot = new Ellipse(); readonly TextBlock word = new TextBlock(), score = new TextBlock(), kind = new TextBlock(), hint = new TextBlock();
        readonly Spark spark = new Spark(); readonly Dictionary<string, TextBlock> values = new Dictionary<string, TextBlock>(), labels = new Dictionary<string, TextBlock>();
        readonly ContextMenu menu = new ContextMenu(); readonly List<Action> refresh = new List<Action>();
        readonly Forms.NotifyIcon tray = new Forms.NotifyIcon(); readonly Dictionary<Level, System.Drawing.Icon> icons = new Dictionary<Level, System.Drawing.Icon>();
        readonly DispatcherTimer timer = new DispatcherTimer(); readonly Queue<int> recent = new Queue<int>();
        IntPtr hwnd; Level level = Level.Starting; string beepState = ""; int netFails; bool userHidden, placing, hotkey, wired;
        DateTime lastReading = DateTime.Now, goodSince = DateTime.MaxValue, lastLog = DateTime.MinValue, avgStart = DateTime.Now; Level lastLogged = Level.Starting;
        double avgSum; int avgCount; bool headerSeen;

        public Overlay(string folder)
        {
            this.folder = folder;
            cfg = new Settings(Path.Combine(folder, "settings.ini"));
            Title = "Wi-Fi Overlay"; WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
            Topmost = true; ShowInTaskbar = false; ShowActivated = false; ResizeMode = ResizeMode.NoResize; SizeToContent = SizeToContent.WidthAndHeight;
            WindowStartupLocation = WindowStartupLocation.Manual; FontFamily = new FontFamily("Segoe UI"); UseLayoutRounding = true;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
            BuildCard(); BuildMenu(); ApplyLook();
            sampler.EverySeconds = int.Parse(cfg.Get("every", "2", "1", "2", "5"));
            sampler.Ready += delegate(Reading r) { Dispatcher.BeginInvoke(new Action(delegate { Show(r); })); };
            SizeChanged += delegate(object s, SizeChangedEventArgs e) { KeepPlace(e.PreviousSize, e.NewSize); };
            MouseLeftButtonDown += OnGrab;
            SourceInitialized += OnHandle;
            Closing += delegate { sampler.Stop(); timer.Stop(); if (hotkey) Native.UnregisterHotKey(hwnd, 1); SystemEvents.DisplaySettingsChanged -= OnScreens; tray.Visible = false; tray.Dispose(); };
            timer.Interval = TimeSpan.FromSeconds(2); timer.Tick += delegate { Tick(); };
            SystemEvents.DisplaySettingsChanged += OnScreens;
        }

        public void Begin() { sampler.Start(); timer.Start(); tray.Visible = true; }

        // ---------- building the window ----------
        void BuildCard()
        {
            dot.Width = dot.Height = 10; dot.VerticalAlignment = VerticalAlignment.Center; dot.Margin = new Thickness(0, 1, 7, 0);
            word.FontSize = 15; word.FontWeight = FontWeights.SemiBold; word.VerticalAlignment = VerticalAlignment.Center;
            score.FontSize = 15; score.FontWeight = FontWeights.SemiBold; score.Foreground = Look.Text; score.Margin = new Thickness(10, 0, 0, 0);
            score.HorizontalAlignment = HorizontalAlignment.Right; score.VerticalAlignment = VerticalAlignment.Center;
            var head = new Grid();
            for (int i = 0; i < 3; i++) head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); head.ColumnDefinitions.Add(new ColumnDefinition());
            kind.Text = "Ethernet"; kind.FontSize = 12; kind.Foreground = Look.Label; kind.Margin = new Thickness(8, 1, 0, 0); kind.VerticalAlignment = VerticalAlignment.Center; kind.Visibility = Visibility.Collapsed;
            Grid.SetColumn(word, 1); Grid.SetColumn(kind, 2); Grid.SetColumn(score, 3);
            head.Children.Add(dot); head.Children.Add(word); head.Children.Add(kind); head.Children.Add(score);

            hint.FontSize = 11.5; hint.Foreground = Look.Label; hint.TextTrimming = TextTrimming.CharacterEllipsis; hint.Margin = new Thickness(0, 1, 0, 7);
            spark.Height = 24; spark.Margin = new Thickness(0, 0, 0, 6);
            details.Width = 239;
            details.Children.Add(hint); details.Children.Add(spark);
            Row(details, "Router reply"); Row(details, "Router sends at"); Row(details, "Internet reply");
            Row(extra, "Lost pings"); Row(extra, "Signal"); Row(extra, "Channel"); Row(extra, "Download now"); Row(extra, "Upload now"); Row(extra, "Average score");
            details.Children.Add(extra);
            var all = new StackPanel(); all.Children.Add(head); all.Children.Add(details);
            card.Child = all; card.CornerRadius = new CornerRadius(9); card.BorderThickness = new Thickness(1);
            Content = card;
            Paint(null);
        }

        void Row(Panel to, string label)
        {
            var g = new Grid { Margin = new Thickness(0, 1, 0, 1) };
            var l = new TextBlock { Text = label, FontSize = 12, Foreground = Look.Label }; g.Children.Add(l); labels[label] = l;
            var v = new TextBlock { FontSize = 12, Foreground = Look.Text, HorizontalAlignment = HorizontalAlignment.Right, Text = "-" };
            g.Children.Add(v); to.Children.Add(g); values[label] = v;
        }

        void ApplyLook()
        {
            string view = cfg.Get("view", "normal", "mini", "normal", "full");
            details.Visibility = view == "mini" ? Visibility.Collapsed : Visibility.Visible;
            extra.Visibility = view == "full" ? Visibility.Visible : Visibility.Collapsed;
            card.Padding = view == "mini" ? new Thickness(10, 4, 10, 5) : new Thickness(12, 8, 12, 10);
            double k = double.Parse(cfg.Get("text", "1", "0.85", "1", "1.25", "1.5"), CultureInfo.InvariantCulture);
            card.LayoutTransform = Math.Abs(k - 1) < 0.01 ? Transform.Identity : new ScaleTransform(k, k);
            byte a = (byte)(255 * int.Parse(cfg.Get("solid", "90", "100", "90", "75", "55")) / 100);
            card.Background = new SolidColorBrush(Color.FromArgb(a, 0x17, 0x1B, 0x21));
            card.BorderBrush = new SolidColorBrush(Color.FromArgb((byte)(a * 0.45), 0x8A, 0x94, 0xA0));
        }

        // ---------- the menu ----------
        void BuildMenu()
        {
            Choice("Size", "view", "normal", new[] { "mini", "Mini (one line)", "normal", "Normal", "full", "Full (every number)" }, null);
            Choice("Text size", "text", "1", new[] { "0.85", "Small", "1", "Medium", "1.25", "Large", "1.5", "Extra large" }, null);
            Choice("Background", "solid", "90", new[] { "100", "Solid", "90", "Slightly see-through", "75", "See-through", "55", "Very see-through" }, null);
            Choice("Position", "corner", "br", new[] { "tl", "Top left", "tr", "Top right", "bl", "Bottom left", "br", "Bottom right" }, delegate { Place(); });
            menu.Items.Add(new Separator());
            Toggle("Only show when there's a problem", "quiet", delegate { goodSince = level == Level.Good ? DateTime.MinValue : DateTime.MaxValue; UpdateVisible(); });
            Toggle("Click through it (turn off from the tray icon)", "through", delegate { ApplyClickThrough(); });
            Toggle("Sound when it turns good or bad", "sound", null);
            Choice("How often to check", "every", "2", new[] { "1", "Every second (uses the most Wi-Fi)", "2", "Every 2 seconds", "5", "Every 5 seconds (lightest)" },
                delegate { sampler.EverySeconds = int.Parse(cfg.Get("every", "2", "1", "2", "5")); recent.Clear(); sampler.Wake(); });
            menu.Items.Add(new Separator());
            Toggle("Save history to a file", "log", null);
            Click("Open the program's folder", delegate { try { Process.Start("explorer.exe", "\"" + folder + "\""); } catch (Exception) { } });
            Click("Restart the average", delegate { ResetAverage(); });
            var start = Click("Start with Windows", delegate { SetAutoStart(!AutoStart()); });
            refresh.Add(delegate { start.IsChecked = AutoStart(); });
            var tell = Click("Tell me about new versions", delegate { Updater.Enabled = !Updater.Enabled; });
            refresh.Add(delegate { tell.IsChecked = Updater.Enabled; });
            Click("Check for updates now", delegate { Updater.Look(true); });
            menu.Items.Add(new Separator());
            var hide = Click("Hide", delegate { ToggleHidden(); });
            refresh.Add(delegate { hide.Header = userHidden ? "Show" : "Hide"; hide.InputGestureText = hotkey ? "Ctrl+Alt+W" : ""; });
            Click("Quit", delegate { Close(); });

            // Windows doesn't always let the overlay become the active window, and then a click in another program would leave the menu open. So watch for such clicks while it is open.
            var outside = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
            outside.Tick += delegate { if (Native.Clicked() && !Native.MouseOverOwnWindow()) menu.IsOpen = false; };
            menu.Opened += delegate { RefreshMenu(); Native.Clicked(); outside.Start(); }; menu.Closed += delegate { outside.Stop(); };
            // The overlay has to be the active window before its menu opens, so that a click elsewhere closes it. Changing the active window afterwards would close it at once.
            ContextMenuOpening += delegate { Native.SetForegroundWindow(hwnd); };
            ContextMenu = menu;

            tray.Text = "Wi-Fi Overlay"; tray.Icon = IconFor(Level.Starting);
            tray.MouseUp += delegate(object s, Forms.MouseEventArgs e)
            {
                if (e.Button == Forms.MouseButtons.Left) ToggleHidden();
                else if (e.Button == Forms.MouseButtons.Right) OpenFromTray();
            };
            RefreshMenu();
        }

        void OpenFromTray() { Native.SetForegroundWindow(hwnd); menu.PlacementTarget = null; menu.Placement = PlacementMode.MousePoint; menu.IsOpen = true; }

        MenuItem Click(string text, Action act) { var m = new MenuItem { Header = text }; m.Click += delegate(object s, RoutedEventArgs e) { e.Handled = true; act(); RefreshMenu(); }; menu.Items.Add(m); return m; }

        void Toggle(string text, string key, Action after)
        {
            var m = Click(text, delegate { cfg.Set(key, cfg.On(key) ? "0" : "1"); if (after != null) after(); });
            refresh.Add(delegate { m.IsChecked = cfg.On(key); });
        }

        void Choice(string text, string key, string def, string[] pairs, Action after)
        {
            var top = new MenuItem { Header = text }; menu.Items.Add(top);
            for (int i = 0; i < pairs.Length; i += 2)
            {
                string value = pairs[i]; var m = new MenuItem { Header = pairs[i + 1] };
                m.Click += delegate(object s, RoutedEventArgs e) { e.Handled = true; cfg.Set(key, value); ApplyLook(); if (after != null) after(); RefreshMenu(); };
                refresh.Add(delegate { m.IsChecked = cfg.Get(key, def) == value; });
                top.Items.Add(m);
            }
        }

        void RefreshMenu() { foreach (var a in refresh) a(); }

        static bool AutoStart() { using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue(RunName) != null; }
        static void SetAutoStart(bool on)
        {
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                    if (on) k.SetValue(RunName, "\"" + Assembly.GetExecutingAssembly().Location + "\""); else k.DeleteValue(RunName, false);
            }
            catch (Exception) { }
        }

        void ResetAverage() { avgSum = 0; avgCount = 0; avgStart = DateTime.Now; values["Average score"].Text = "-"; }

        // ---------- window behaviour ----------
        void OnHandle(object s, EventArgs e)
        {
            hwnd = new WindowInteropHelper(this).Handle;
            Native.SetWindowLong(hwnd, Native.GWL_EXSTYLE, Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE) | Native.WS_EX_TOOLWINDOW);
            ApplyClickThrough();
            hotkey = Native.RegisterHotKey(hwnd, 1, 0x4003, 0x57);        // Ctrl+Alt+W, no auto-repeat
            HwndSource.FromHwnd(hwnd).AddHook(delegate(IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled) { if (msg == Native.WM_HOTKEY) { ToggleHidden(); handled = true; } return IntPtr.Zero; });
            RefreshMenu();
        }

        void ApplyClickThrough()
        {
            if (hwnd == IntPtr.Zero) return;
            int ex = Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE);
            Native.SetWindowLong(hwnd, Native.GWL_EXSTYLE, cfg.On("through") ? ex | Native.WS_EX_TRANSPARENT : ex & ~Native.WS_EX_TRANSPARENT);
        }

        public void ToggleHidden() { userHidden = !userHidden; if (!userHidden) goodSince = DateTime.Now; UpdateVisible(); }

        void UpdateVisible()
        {
            bool quietNow = cfg.On("quiet") && level == Level.Good && (DateTime.Now - goodSince).TotalSeconds >= 10;
            bool stay = cfg.On("quiet") && (level == Level.Shaky || level == Level.Starting) && Visibility != Visibility.Visible;   // a wobble alone doesn't pop it up
            bool show = !userHidden && !quietNow && !stay;
            if (menu.IsOpen && !show && !userHidden) return;
            if (show != (Visibility == Visibility.Visible)) Visibility = show ? Visibility.Visible : Visibility.Hidden;
        }

        void OnGrab(object s, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2)
            {
                string v = cfg.Get("view", "normal", "mini", "normal", "full");
                cfg.Set("view", v == "mini" ? "normal" : v == "normal" ? "full" : "mini"); ApplyLook(); RefreshMenu(); return;
            }
            double x = Left, y = Top;
            try { DragMove(); } catch (InvalidOperationException) { }
            if (Math.Abs(Left - x) + Math.Abs(Top - y) < 2) return;
            Clamp(12);
            cfg.Set("corner", "free"); SavePlace(); RefreshMenu();
        }

        void SavePlace() { cfg.Set("x", Math.Round(Left)); cfg.Set("y", Math.Round(Top)); }
        void OnScreens(object s, EventArgs e) { Dispatcher.BeginInvoke(new Action(delegate { Place(); })); }

        Rect WorkArea(double x, double y)
        {
            var m = Matrix.Identity; var src = PresentationSource.FromVisual(this);
            if (src != null && src.CompositionTarget != null) m = src.CompositionTarget.TransformFromDevice;
            var inv = m; inv.Invert(); var p = inv.Transform(new Point(x, y));
            var a = Forms.Screen.FromPoint(new System.Drawing.Point((int)p.X, (int)p.Y)).WorkingArea;
            return new Rect(m.Transform(new Point(a.Left, a.Top)), m.Transform(new Point(a.Right, a.Bottom)));
        }

        // keep it fully on screen; near an edge, line it up with the edge
        void Clamp(double snap)
        {
            const double gap = 10; var a = WorkArea(Left + ActualWidth / 2, Top + ActualHeight / 2);
            double x = Math.Max(a.Left, Math.Min(Left, a.Right - ActualWidth)), y = Math.Max(a.Top, Math.Min(Top, a.Bottom - ActualHeight));
            if (snap > 0)
            {
                if (x - a.Left < gap + snap) x = a.Left + gap; else if (a.Right - ActualWidth - x < gap + snap) x = a.Right - ActualWidth - gap;
                if (y - a.Top < gap + snap) y = a.Top + gap; else if (a.Bottom - ActualHeight - y < gap + snap) y = a.Bottom - ActualHeight - gap;
            }
            Left = x; Top = y;
        }

        void Place()
        {
            if (placing || ActualWidth < 1) return;
            placing = true;
            const double gap = 10; string c = cfg.Get("corner", "br", "tl", "tr", "bl", "br", "free");
            if (c == "free") { Left = cfg.Num("x", 100); Top = cfg.Num("y", 100); Clamp(0); }
            else
            {
                var a = double.IsNaN(Left) ? WorkArea(0, 0) : WorkArea(Left + ActualWidth / 2, Top + ActualHeight / 2);
                Left = c[1] == 'l' ? a.Left + gap : a.Right - ActualWidth - gap;
                Top = c[0] == 't' ? a.Top + gap : a.Bottom - ActualHeight - gap;
            }
            placing = false;
        }

        // when it grows or shrinks, stay attached to the nearest corner
        void KeepPlace(Size was, Size now)
        {
            if (was.Width > 0 && cfg.Get("corner", "br") == "free")
            {
                var a = WorkArea(Left + was.Width / 2, Top + was.Height / 2);
                if (Left + was.Width / 2 > a.Left + a.Width / 2) Left += was.Width - now.Width;
                if (Top + was.Height / 2 > a.Top + a.Height / 2) Top += was.Height - now.Height;
                Clamp(0); SavePlace();
            }
            else Place();
        }

        void Tick()
        {
            if (level != Level.Starting && (DateTime.Now - lastReading).TotalSeconds > 15) { level = Level.Starting; recent.Clear(); Paint(null); }
            UpdateVisible();
            if (Visibility == Visibility.Visible && !menu.IsOpen) Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0, 0x13);   // stay above other top-most windows; no move, size or focus
        }

        // ---------- showing a reading ----------
        void Show(Reading r)
        {
            lastReading = DateTime.Now;
            if (r.Connected && r.Wired != wired) { wired = r.Wired; recent.Clear(); netFails = 0; ResetAverage(); }       // plugged in or unplugged: start fresh
            int keep = sampler.EverySeconds <= 1 ? 5 : sampler.EverySeconds <= 2 ? 3 : 2;
            recent.Enqueue(r.Score); while (recent.Count > keep) recent.Dequeue();
            double avg = recent.Average();
            var wifi = Score.Verdict(avg);
            // blame the internet only when the Wi-Fi hop itself was working
            if (r.InternetMs >= 0) netFails = 0; else if (r.Connected && r.Score >= 45) netFails++;
            var was = level;
            level = !r.Connected ? Level.NoWifi : wifi != Level.Bad && netFails >= 3 ? Level.NoInternet : wifi;
            if (level == Level.Good) { if (was != Level.Good) goodSince = DateTime.Now; } else goodSince = DateTime.MaxValue;

            if (r.Connected) { avgSum += r.Score; avgCount++; }
            spark.Add(r.Score);
            Paint(r, (int)Math.Round(avg));

            string now = level == Level.Good ? "good" : level == Level.Shaky ? "" : "bad";
            if (now != "" && now != beepState && recent.Count >= keep)
            {
                bool changed = beepState != ""; beepState = now;
                if (changed && cfg.On("sound")) Task.Run(delegate { try { if (now == "good") Console.Beep(1200, 180); else Console.Beep(300, 350); } catch (Exception) { } });
            }
            if (cfg.On("log")) Log(r);
            UpdateVisible();
        }

        void Paint(Reading r, int avg = 0)
        {
            string w, h, link = wired ? "Ethernet" : "Wi-Fi";
            switch (level)
            {
                case Level.Good: w = "GOOD"; h = "The " + link + " link is fine"; break;
                case Level.Shaky: w = "SHAKY"; h = "The " + link + " link is slowing down"; break;
                case Level.Bad: w = "BAD"; h = wired ? "Stalled. Check the cable and the router." : "Wi-Fi is stalled. Try moving the laptop."; break;
                case Level.NoInternet: w = "NO INTERNET"; h = link + " is fine. The line or router isn't."; break;
                case Level.NoWifi: w = "NOT CONNECTED"; h = "No Wi-Fi network and no cable"; break;
                default: w = "CHECKING"; h = "Waiting for the first readings"; break;
            }
            word.Text = w; word.Foreground = Look.Of(level); dot.Fill = Look.Of(level); hint.Text = h;
            bool on = r != null && r.Connected;
            kind.Visibility = wired && level != Level.NoWifi && level != Level.Starting ? Visibility.Visible : Visibility.Collapsed;
            labels["Router sends at"].Text = wired ? "Cable speed" : "Router sends at";
            foreach (var n in new[] { "Signal", "Channel" }) ((Grid)values[n].Parent).Visibility = wired ? Visibility.Collapsed : Visibility.Visible;
            score.Text = on ? avg.ToString() : "";
            values["Router reply"].Text = !on ? "-" : r.Silent ? "doesn't answer" : r.RouterMs < 0 ? "none" : r.RouterMs + " ms";
            values["Router sends at"].Text = !on || r.Rx < 0 ? "-" : N(r.Rx) + " Mbps";
            values["Router sends at"].Foreground = on && r.Rx >= 0 && r.Rx <= (wired ? 10 : 6.5) ? Look.Of(Level.Bad) : Look.Text;
            values["Internet reply"].Text = r == null ? "-" : r.InternetMs >= 0 ? r.InternetMs + " ms" : level == Level.Bad ? "none (" + link + " stalled)" : "none";
            values["Lost pings"].Text = !on || r.Silent ? "-" : r.Lost + " of " + r.Sent;
            values["Signal"].Text = !on || r.Signal < 0 ? "-" : r.Signal + "%";
            values["Channel"].Text = !on || r.Channel <= 0 ? "-" : r.Channel.ToString();
            values["Download now"].Text = !on ? "-" : r.Down.ToString("0.0", CultureInfo.InvariantCulture) + " Mbps";
            values["Upload now"].Text = !on ? "-" : r.Up.ToString("0.0", CultureInfo.InvariantCulture) + " Mbps";
            if (avgCount > 0) values["Average score"].Text = Math.Round(avgSum / avgCount) + " since " + avgStart.ToString("HH:mm");
            tray.Icon = IconFor(level);
            tray.Text = link + ": " + w + (on ? " " + avg : "") + (r != null && r.InternetMs >= 0 ? ", internet " + r.InternetMs + " ms" : "");
        }

        static string N(double v) { return v.ToString("0.#", CultureInfo.InvariantCulture); }

        System.Drawing.Icon IconFor(Level l)
        {
            System.Drawing.Icon i;
            if (icons.TryGetValue(l, out i)) return i;
            var c = ((SolidColorBrush)Look.Of(l)).Color;
            using (var bmp = new System.Drawing.Bitmap(32, 32))
            {
                using (var g = System.Drawing.Graphics.FromImage(bmp))
                using (var b = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(c.R, c.G, c.B)))
                { g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias; g.FillEllipse(b, 3, 3, 26, 26); }
                IntPtr h = bmp.GetHicon();
                using (var tmp = System.Drawing.Icon.FromHandle(h)) i = (System.Drawing.Icon)tmp.Clone();
                // the clone shares the handle, so it is kept for the life of the program (six icons at most)
            }
            return icons[l] = i;
        }

        // one line every 10 seconds, plus one whenever the state changes
        void Log(Reading r)
        {
            if (level == lastLogged && (DateTime.Now - lastLog).TotalSeconds < 10) return;
            lastLogged = level; lastLog = DateTime.Now;
            string file = Path.Combine(folder, "wifi-history.csv");
            try
            {
                var fi = new FileInfo(file);
                bool oldKind = false; if (fi.Exists && !headerSeen) using (var first = fi.OpenText()) oldKind = !(first.ReadLine() ?? "").EndsWith(",connection"); headerSeen = true;      // written before 1.1.0, with one column less
                if (fi.Exists && (oldKind || fi.Length > 20000000)) { string old = Path.Combine(folder, "wifi-history-old.csv"); File.Delete(old); fi.MoveTo(old); }
                var sb = new StringBuilder();
                if (!File.Exists(file)) sb.AppendLine("time,state,score,router_ms,lost,sent,router_sends_mbps,internet_ms,signal_pct,channel,down_mbps,up_mbps,connection");
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "{0:yyyy-MM-dd HH:mm:ss},{1},{2},{3},{4},{5},{6},{7},{8},{9},{10:0.00},{11:0.00},{12}", r.Time, level, r.Score, r.RouterMs, r.Lost, r.Sent, r.Rx, r.InternetMs, r.Signal, r.Channel, r.Down, r.Up, !r.Connected ? "none" : r.Wired ? "Ethernet" : "Wi-Fi"));
                File.AppendAllText(file, sb.ToString());
            }
            catch (Exception) { }
        }
    }

    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            string folder = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
#if SELFTEST
            return Overlay.SelfTest(args[0]);
#else
            Updater.Setup("WifiOverlay", "Wi-Fi Overlay", "wifi-overlay", @"Local\WifiOverlayQuit"); if (Updater.Handle(args)) return 0;
            bool first;
            using (var bye = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\WifiOverlayQuit"))
            using (var again = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\WifiOverlayToggle"))
            using (var one = new Mutex(true, @"Local\WifiOverlay", out first))
            {
                if (!first) { again.Set(); return 0; }      // already running, so opening it again (the desktop shortcut) shows or hides it
                var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
                var w = new Overlay(folder);
                app.MainWindow = w; w.Show(); w.Begin();
                ThreadPool.RegisterWaitForSingleObject(again, delegate { w.Dispatcher.BeginInvoke(new Action(w.ToggleHidden)); }, null, -1, false);
                ThreadPool.RegisterWaitForSingleObject(bye, delegate { w.Dispatcher.BeginInvoke(new Action(w.Close)); }, null, -1, true);        // an update is about to replace this version
                Updater.Begin(delegate { return ""; });
                return app.Run();
            }
#endif
        }
    }
}
