using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace WifiOverlay
{
    sealed partial class Overlay
    {
        static readonly List<string> log = new List<string>(); static int fails;
        static void Check(string what, bool ok) { log.Add((ok ? "ok    " : "FAIL  ") + what); if (!ok) fails++; }
        static void Pump(int ms)
        {
            var f = new DispatcherFrame(); var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
            t.Tick += delegate { t.Stop(); f.Continue = false; }; t.Start(); Dispatcher.PushFrame(f);
        }
        MenuItem Find(string top, string sub)
        {
            var m = menu.Items.OfType<MenuItem>().First(x => ((string)x.Header).StartsWith(top));
            return sub == null ? m : m.Items.OfType<MenuItem>().First(x => ((string)x.Header).StartsWith(sub));
        }
        void Hit(string top, string sub) { Find(top, sub).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); Pump(120); }
        void Shot(string file)
        {
            UpdateLayout(); Pump(60);
            Pump(120);
            int x = (int)Left - 6, y = (int)Top - 6, cw = (int)ActualWidth + 12, ch = (int)ActualHeight + 12;
            using (var b = new System.Drawing.Bitmap(cw, ch)) { using (var g = System.Drawing.Graphics.FromImage(b)) g.CopyFromScreen(x, y, 0, 0, b.Size); b.Save(file); }
            var clean = new RenderTargetBitmap((int)Math.Ceiling(ActualWidth), (int)Math.Ceiling(ActualHeight), 96, 96, PixelFormats.Pbgra32); clean.Render(card);
            var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(clean)); using (var f = File.Create(Path.ChangeExtension(file, null) + "-clean.png")) enc.Save(f);
        }
        static Reading R(int score, int ms, double rx, int net, int lost) { return new Reading { Connected = true, Score = score, RouterMs = ms, Rx = rx, InternetMs = net, Lost = lost, Sent = 6, Signal = 81, Channel = 1, Down = 9.34, Up = 0.41 }; }
        void Feed(Reading r, int n) { for (int i = 0; i < n; i++) Show(r); }
        bool InCorner(string c)
        {
            var a = SystemParameters.WorkArea; double dx = c[1] == 'l' ? Left - a.Left : a.Right - Left - ActualWidth, dy = c[0] == 't' ? Top - a.Top : a.Bottom - Top - ActualHeight;
            return Math.Abs(dx - 10) < 1.5 && Math.Abs(dy - 10) < 1.5;
        }

        public static int SelfTest(string dir)
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            Directory.CreateDirectory(dir);
            foreach (var old in new[] { "settings.ini", "wifi-history.csv" }) File.Delete(Path.Combine(dir, old));
            var w = new Overlay(dir); ((Window)w).Show(); Pump(300);
            try { w.Run(dir); } catch (Exception ex) { Check("no exception: " + ex, false); }
            w.Close();
            File.WriteAllLines(Path.Combine(dir, "result.txt"), log);
            return fails;
        }

        void Run(string dir)
        {
            Check("starts as CHECKING in the bottom right corner", word.Text == "CHECKING" && InCorner("br"));
            // looks
            Feed(R(100, 5, 39, 23, 0), 24); Feed(R(60, 90, 13, 60, 1), 6); Feed(R(12, 410, 2, 454, 2), 14); Feed(R(100, 5, 52, 23, 0), 10);
            Check("good", level == Level.Good); Shot(Path.Combine(dir, "normal-good.png"));
            Hit("Size", "Full"); Check("full view grows and keeps its corner", extra.IsVisible && InCorner("br")); Shot(Path.Combine(dir, "full-good.png"));
            Hit("Size", "Mini"); Check("mini view keeps its corner", !details.IsVisible && InCorner("br")); Shot(Path.Combine(dir, "mini-good.png"));
            Hit("Size", "Normal");
            // states
            Feed(R(55, 90, 13, 60, 1), 3); Check("shaky", level == Level.Shaky);
            Feed(R(0, -1, 2, -1, 6), 3); Check("bad, and not blamed on the internet", level == Level.Bad); Shot(Path.Combine(dir, "normal-bad.png"));
            Feed(R(100, 5, 39, -1, 0), 2); Check("two missed internet replies are not an outage yet", level != Level.NoInternet);
            Feed(R(100, 5, 39, -1, 0), 2); Check("no internet", level == Level.NoInternet); Shot(Path.Combine(dir, "normal-nointernet.png"));
            Hit("Size", "Mini"); Shot(Path.Combine(dir, "mini-nointernet.png")); Hit("Size", "Normal");
            Show(new Reading { Connected = false }); Check("not connected", level == Level.NoWifi && score.Text == ""); Shot(Path.Combine(dir, "normal-nowifi.png"));
            Feed(R(100, 5, 39, 23, 0), 3); Check("recovers to good", level == Level.Good);
            // plugging a cable in, and pulling it out again
            Func<int, double, Reading> cable = delegate(int sc, double speed) { var r = R(sc, 1, speed, 20, 0); r.Wired = true; r.Signal = -1; r.Channel = 0; return r; };
            Feed(R(12, 410, 2, 454, 2), 3); Show(cable(100, 1000)); Check("a cable switches it to Ethernet at once, without the bad Wi-Fi readings", wired && level == Level.Good && kind.IsVisible && hint.Text.Contains("Ethernet") && avgCount == 1);
            Check("and shows the cable's speed", labels["Router sends at"].Text == "Cable speed" && values["Router sends at"].Text == "1000 Mbps"); Feed(cable(100, 1000), 5); Shot(Path.Combine(dir, "ethernet-normal.png"));
            Hit("Size", "Full"); Check("no signal or channel on a cable", !((Grid)values["Signal"].Parent).IsVisible && !((Grid)values["Channel"].Parent).IsVisible && InCorner("br")); Shot(Path.Combine(dir, "ethernet-full.png")); Hit("Size", "Mini"); Shot(Path.Combine(dir, "ethernet-mini.png")); Hit("Size", "Normal");
            Feed(cable(0, 1000), 3); Check("a stalled cable isn't blamed on Wi-Fi", level == Level.Bad && !hint.Text.Contains("laptop")); Show(R(100, 5, 39, 23, 0)); Check("unplugged: back to Wi-Fi", !wired && !kind.IsVisible && level == Level.Good && hint.Text.Contains("Wi-Fi") && labels["Router sends at"].Text == "Router sends at"); Feed(R(100, 5, 39, 23, 0), 3);
            var wifi = new Cable.Card { Up = true, Gateway = true, Index = 5, Hardware = @"PCI\VEN_8086" }; var port = new Cable.Card { Ethernet = true, Up = true, Gateway = true, Index = 9, Hardware = @"PCI\VEN_10EC", Mbps = 1000 };
            var usb = new Cable.Card { Ethernet = true, Up = true, Gateway = true, Index = 12, Hardware = @"USB\VID_04E8", Mbps = 425 }; var docker = new Cable.Card { Ethernet = true, Up = true, Gateway = true, Index = 30, Hardware = @"ROOT\VMS_MP\0000" }; var idle = new Cable.Card { Ethernet = true, Index = 9, Hardware = @"PCI\VEN_10EC" };
            Func<int, Cable.Card[], Link> pick = delegate(int best, Cable.Card[] c) { return Cable.Pick(c.ToList(), best); };
            Check("cable and Wi-Fi together: the cable", pick(9, new[] { wifi, port }) != null && pick(9, new[] { wifi, port }).Rx == 1000); Check("a USB adapter or phone counts too", pick(12, new[] { wifi, usb }) != null); Check("no cable, or nothing at its other end: Wi-Fi", pick(5, new[] { wifi, idle }) == null && pick(-1, new[] { idle }) == null);
            Check("Docker, WSL and VPN adapters don't count", pick(30, new[] { wifi, docker }) == null); Check("Windows using the Wi-Fi anyway: Wi-Fi", pick(5, new[] { wifi, port }) == null); Check("a VPN on top of a cable: the cable", pick(77, new[] { wifi, port }) != null); Check("(no cable is in use on this PC now)", Cable.Find() == null);
            // options
            foreach (var c in new[] { "Top left", "Top right", "Bottom left", "Bottom right" }) { Hit("Position", c); var p = c.ToLower().Split(' '); Check("position " + c, InCorner("" + p[0][0] + p[1][0])); }
            double h0 = ActualHeight; Hit("Text size", "Extra"); Check("extra large text", ActualHeight > h0 * 1.4 && InCorner("br")); Shot(Path.Combine(dir, "normal-xl.png")); Hit("Text size", "Medium"); Check("back to medium", Math.Abs(ActualHeight - h0) < 1);
            Hit("Background", "Very"); Check("very see-through", ((SolidColorBrush)card.Background).Color.A == 140); Shot(Path.Combine(dir, "normal-seethrough.png")); Hit("Background", "Slightly");
            Hit("Click through", null); Check("click-through on", (Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE) & 0x20) != 0); Hit("Click through", null); Check("click-through off", (Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE) & 0x20) == 0);
            Hit("Only show", null); Check("problem-only hides it while good", !IsVisible);
            Feed(R(55, 90, 13, 60, 1), 3); Check("stays hidden on a wobble", level == Level.Shaky && !IsVisible);
            Feed(R(0, -1, 2, -1, 6), 3); Check("pops up when bad", IsVisible);
            Feed(R(100, 5, 39, 23, 0), 3); Check("stays a while after recovering", IsVisible); goodSince = DateTime.Now.AddSeconds(-11); UpdateVisible(); Check("then hides again", !IsVisible);
            Hit("Only show", null); Check("problem-only off shows it", IsVisible);
            ToggleHidden(); RefreshMenu(); Check("hide", !IsVisible && (string)menu.Items.OfType<MenuItem>().Reverse().Skip(1).First().Header == "Show"); ToggleHidden(); RefreshMenu(); Check("show", IsVisible);
            Hit("How often", "Every 5"); Check("5 second checks", sampler.EverySeconds == 5); Hit("How often", "Every 2"); Check("2 second checks", sampler.EverySeconds == 2);
            Hit("Sound", null); Check("sound setting on", cfg.On("sound")); Hit("Sound", null);
            Hit("Restart", null); Check("average restarts", avgCount == 0);
            Hit("Save history", null); lastLog = DateTime.MinValue; Show(R(100, 5, 39, 23, 0)); Show(R(100, 5, 39, 23, 0)); Hit("Save history", null);
            var csv = File.ReadAllLines(Path.Combine(dir, "wifi-history.csv")); Check("history has a header and one row per 10 s: " + csv.Last(), csv.Length == 2 && csv[0].Split(',').Length == csv[1].Split(',').Length);
            // the real menu
            menu.IsOpen = true; Pump(400); Check("menu opens; checks match settings", menu.IsOpen && Find("Size", "Normal").IsChecked && !Find("Size", "Mini").IsChecked && Find("Position", "Bottom right").IsChecked);
            { var b = new RenderTargetBitmap((int)menu.ActualWidth, (int)menu.ActualHeight, 96, 96, PixelFormats.Pbgra32); b.Render(menu); var e = new PngBitmapEncoder(); e.Frames.Add(BitmapFrame.Create(b)); using (var s = File.Create(Path.Combine(dir, "menu.png"))) e.Save(s); }
            menu.IsOpen = false; Pump(150);
            // moved by hand, then reopened
            Left = 700; Top = 300; cfg.Set("corner", "free"); SavePlace(); Hit("Size", "Full"); double l = Left, t = Top;
            var again = new Overlay(dir); ((Window)again).Show(); Pump(250); Check("a new start remembers place and size", Math.Abs(again.Left - l) < 1.5 && Math.Abs(again.Top - t) < 1.5 && again.extra.IsVisible); again.Close();
            Left = 5000; Top = 5000; Clamp(0); Check("an off-screen place is pulled back", Left + ActualWidth <= SystemParameters.WorkArea.Right + 1 && Top + ActualHeight <= SystemParameters.WorkArea.Bottom + 1);
            File.WriteAllText(Path.Combine(dir, "settings.ini"), "view=banana\r\nevery=x\r\nx=NaN\r\ncorner=??\r\n"); var broken = new Overlay(dir); ((Window)broken).Show(); Pump(200); Check("a damaged settings file falls back to defaults", broken.details.IsVisible && broken.InCorner("br")); broken.Close();
            Check("hotkey Ctrl+Alt+W is free", hotkey);
            // live reading against netsh
            var s2 = new Sampler(); Reading live = null; var got = new ManualResetEvent(false); s2.Ready += delegate(Reading r) { live = r; got.Set(); }; s2.Start(); got.WaitOne(6000); s2.Stop();
            log.Add(live == null ? "live: none" : string.Format("live: connected {0} signal {1} ch {2} rx {3} router {4} ms lost {5}/{6} internet {7} ms score {8}", live.Connected, live.Signal, live.Channel, live.Rx, live.RouterMs, live.Lost, live.Sent, live.InternetMs, live.Score));
            Check("live reading works", live != null && live.Connected && live.Rx > 0 && !live.Wired && live.Channel > 0 && live.Sent == 6);
        }
    }
}
