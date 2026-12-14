// RemoteAdmin - portable Remote Desktop connection manager (Sysinternals-style UI)
// Build: csc /target:winexe /out:RemoteAdmin.exe RemoteAdmin.cs  (.NET Framework 4.x, C# 5)
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using System.Xml;
using System.Xml.Serialization;

[assembly: AssemblyTitle("RemoteAdmin")]
[assembly: AssemblyDescription("Remote Desktop connection manager (mstsc /admin)")]
[assembly: AssemblyProduct("RemoteAdmin")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace RemoteAdmin
{
    // ------------------------------------------------------------------ data
    public class ServerEntry
    {
        public string Id;
        public string Name;
        public string Host;
        public int Port;
        public string User;
        public string Group;
        public bool Admin;
        public bool FullScreen;
        public int Width;
        public int Height;
        public bool MultiMon;
        public bool Public;
        public string Notes;
        public DateTime LastConnected;
        public string Monitor;      // monitor device name ("" = default)
        public bool InheritGroup;   // take connection settings from the group

        public ServerEntry()
        {
            Id = Guid.NewGuid().ToString("N");
            Name = ""; Host = ""; User = ""; Group = ""; Notes = ""; Monitor = "";
            Port = 3389; Admin = true; FullScreen = false; Width = 0; Height = 0;
        }

        public string Address
        {
            get { return Port == 3389 || Port <= 0 ? Host : Host + ":" + Port; }
        }

        public string DisplayName
        {
            get { return string.IsNullOrEmpty(Name) ? Host : Name; }
        }

        public ServerEntry Clone()
        {
            var c = (ServerEntry)MemberwiseClone();
            return c;
        }
    }

    // connection settings shared by all servers of a group
    public class GroupSettings
    {
        public string Name = "";
        public string User = "";
        public bool Admin = true;
        public bool FullScreen;
        public bool MultiMon;
        public bool Public;
        public int Width;
        public int Height;
        public string Monitor = "";
    }

    public class AppData
    {
        public List<string> Groups = new List<string>();
        public List<GroupSettings> GroupOptions = new List<GroupSettings>();
        public List<ServerEntry> Servers = new List<ServerEntry>();
        public string DefaultMonitor = "";
        public bool QuickAdmin = true;
        public int WinX = -1, WinY = -1, WinW = 1120, WinH = 640;
        public bool WinMax;
        public int Splitter = 220;

        public GroupSettings FindGroup(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            return GroupOptions.FirstOrDefault(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase));
        }

        // settings actually used to connect: server -> group (if inherited) -> default monitor
        public ServerEntry Effective(ServerEntry s)
        {
            var c = s.Clone();
            var g = s.InheritGroup ? FindGroup(s.Group) : null;
            if (g != null)
            {
                if (!string.IsNullOrEmpty(g.User)) c.User = g.User;
                c.Admin = g.Admin; c.FullScreen = g.FullScreen; c.MultiMon = g.MultiMon; c.Public = g.Public;
                c.Width = g.Width; c.Height = g.Height; c.Monitor = g.Monitor ?? "";
            }
            if (string.IsNullOrEmpty(c.Monitor)) c.Monitor = DefaultMonitor ?? "";
            return c;
        }
    }

    // ------------------------------------------------------------- monitors
    public static class Monitors
    {
        // screens left-to-right, numbered from 1 as shown to the user
        public static Screen[] Sorted()
        {
            return Screen.AllScreens.OrderBy(s => s.Bounds.X).ThenBy(s => s.Bounds.Y).ToArray();
        }

        public static Screen Find(string device)
        {
            if (string.IsNullOrEmpty(device)) return null;
            return Screen.AllScreens.FirstOrDefault(s => string.Equals(s.DeviceName, device, StringComparison.OrdinalIgnoreCase));
        }

        public static int Number(string device)
        {
            var all = Sorted();
            for (int i = 0; i < all.Length; i++) if (string.Equals(all[i].DeviceName, device, StringComparison.OrdinalIgnoreCase)) return i + 1;
            return 0;
        }

        public static string Label(Screen s)
        {
            return "Monitor " + Number(s.DeviceName) + "  (" + s.Bounds.Width + "x" + s.Bounds.Height + (s.Primary ? ", main" : "") + ")";
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DEVMODE
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
            public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
            public int dmFields, dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
            public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
            public short dmLogPixels;
            public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
            public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
        }
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern bool EnumDisplaySettings(string device, int mode, ref DEVMODE dm);

        // real pixel rectangle of a monitor on the desktop (independent of Windows scaling)
        public static Rectangle PhysicalBounds(Screen s)
        {
            var dm = new DEVMODE();
            dm.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
            if (EnumDisplaySettings(s.DeviceName, -1 /*ENUM_CURRENT_SETTINGS*/, ref dm) && dm.dmPelsWidth > 0)
                return new Rectangle(dm.dmPositionX, dm.dmPositionY, dm.dmPelsWidth, dm.dmPelsHeight);
            return s.Bounds;
        }

        // which monitor (physical coordinates) holds this point
        public static Screen FromPhysicalPoint(Point p)
        {
            foreach (var s in Screen.AllScreens) if (PhysicalBounds(s).Contains(p)) return s;
            return null;
        }

        // big number on each given screen for a few seconds (like Windows "Identify")
        public static void Identify(IEnumerable<Screen> screens, Func<Screen, string> caption)
        {
            float k;
            using (var tmp = new Form()) using (var g = tmp.CreateGraphics()) k = g.DpiX / 96f;
            foreach (var s in screens)
            {
                var f = new Form
                {
                    FormBorderStyle = FormBorderStyle.None, ShowInTaskbar = false, TopMost = true,
                    StartPosition = FormStartPosition.Manual, BackColor = Color.FromArgb(32, 32, 36),
                    Size = new Size((int)(340 * k), (int)(210 * k))
                };
                f.Location = new Point(s.Bounds.X + (s.Bounds.Width - f.Width) / 2, s.Bounds.Y + (s.Bounds.Height - f.Height) / 2);
                f.Controls.Add(new Label
                {
                    Text = Number(s.DeviceName).ToString(), ForeColor = Color.White, Font = new Font("Segoe UI", 64f, FontStyle.Bold),
                    Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter
                });
                f.Controls.Add(new Label
                {
                    Text = caption(s), ForeColor = Color.FromArgb(150, 210, 255), Font = new Font("Segoe UI", 11f),
                    Dock = DockStyle.Bottom, Height = (int)(46 * k), TextAlign = ContentAlignment.MiddleCenter
                });
                var t = new System.Windows.Forms.Timer { Interval = 2500 };
                t.Tick += delegate { t.Stop(); t.Dispose(); f.Close(); };
                f.Click += delegate { f.Close(); };
                f.Show();
                t.Start();
            }
        }

        public static string Describe(string device)
        {
            if (string.IsNullOrEmpty(device)) return "default";
            var s = Find(device);
            return s == null ? "default (" + device + " not connected)" : Label(s);
        }

        // fills a combo: item 0 = default, then each screen; Tag-less, uses index -> device list
        public static List<string> FillCombo(ComboBox c, string selected, string defaultText)
        {
            var devices = new List<string> { "" };
            c.Items.Clear();
            c.Items.Add(defaultText);
            foreach (var s in Sorted()) { c.Items.Add(Label(s)); devices.Add(s.DeviceName); }
            if (!string.IsNullOrEmpty(selected) && Find(selected) == null) { c.Items.Add(selected + " (not connected)"); devices.Add(selected); }
            int idx = devices.FindIndex(d => string.Equals(d, selected ?? "", StringComparison.OrdinalIgnoreCase));
            c.SelectedIndex = idx < 0 ? 0 : idx;
            return devices;
        }
    }

    static class Storage
    {
        public static string FilePath;

        public static void Resolve()
        {
            string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
            string local = Path.Combine(exeDir, "RemoteAdmin.xml");
            if (File.Exists(local) || CanWrite(exeDir)) { FilePath = local; return; }
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RemoteAdmin");
            Directory.CreateDirectory(dir);
            FilePath = Path.Combine(dir, "RemoteAdmin.xml");
        }

        static bool CanWrite(string dir)
        {
            try
            {
                string t = Path.Combine(dir, ".ra_write_test");
                File.WriteAllText(t, "x");
                File.Delete(t);
                return true;
            }
            catch { return false; }
        }

        public static AppData Load(string path)
        {
            if (!File.Exists(path)) return new AppData();
            var xs = new XmlSerializer(typeof(AppData));
            using (var fs = File.OpenRead(path)) return (AppData)xs.Deserialize(fs);
        }

        public static void Save(AppData d, string path)
        {
            var xs = new XmlSerializer(typeof(AppData));
            string tmp = path + ".tmp";
            using (var fs = File.Create(tmp)) xs.Serialize(fs, d);
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }
    }

    // ------------------------------------------------- RDCMan (.rdg) import
    public static class RdgImport
    {
        // .rdg files RDCMan remembers in its settings (files it had open)
        public static List<string> KnownFiles()
        {
            var r = new List<string>();
            try
            {
                string s = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Microsoft\\Remote Desktop Connection Manager\\RDCMan.settings");
                if (!File.Exists(s)) return r;
                var doc = new XmlDocument();
                doc.Load(s);
                foreach (XmlNode n in doc.SelectNodes("//item"))
                {
                    string p = n.InnerText.Trim();
                    if (p.EndsWith(".rdg", StringComparison.OrdinalIgnoreCase) && File.Exists(p) && !r.Contains(p)) r.Add(p);
                }
            }
            catch { }
            return r;
        }

        public static List<ServerEntry> Parse(string path, List<string> groups)
        {
            var doc = new XmlDocument();
            doc.Load(path);
            var file = doc.SelectSingleNode("/RDCMan/file");
            if (file == null) throw new InvalidDataException("Not an RDCMan file: " + path);
            var result = new List<ServerEntry>();
            string root = Text(file, "properties/name");
            if (root.Length == 0) root = Path.GetFileNameWithoutExtension(path);
            Walk(file, root, result, groups);
            return result;
        }

        static void Walk(XmlNode node, string group, List<ServerEntry> result, List<string> groups)
        {
            if (!groups.Contains(group)) groups.Add(group);
            foreach (XmlNode c in node.ChildNodes)
            {
                if (c.Name == "group")
                {
                    string g = Text(c, "properties/name");
                    Walk(c, g.Length == 0 ? group : g, result, groups);
                }
                else if (c.Name == "server")
                {
                    var s = new ServerEntry();
                    s.Host = Text(c, "properties/name");
                    if (s.Host.Length == 0) continue;
                    string display = Text(c, "properties/displayName");
                    s.Name = display == s.Host ? "" : display;
                    s.Notes = Text(c, "properties/comment");
                    int port;
                    if (int.TryParse(Text(c, "connectionSettings/port"), out port) && port > 0) s.Port = port;
                    string user = Text(c, "logonCredentials/userName");
                    string domain = Text(c, "logonCredentials/domain");
                    if (user.Length > 0) s.User = domain.Length > 0 && !user.Contains("\\") ? domain + "\\" + user : user;
                    s.Group = group;
                    s.Admin = true;
                    result.Add(s);
                }
            }
        }

        static string Text(XmlNode n, string xpath)
        {
            var x = n.SelectSingleNode(xpath);
            return x == null ? "" : x.InnerText.Trim();
        }
    }

    // ------------------------------------------------- Windows Credential Manager
    static class Creds
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct CREDENTIAL
        {
            public int Flags;
            public int Type;
            public string TargetName;
            public string Comment;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
            public int CredentialBlobSize;
            public IntPtr CredentialBlob;
            public int Persist;
            public int AttributeCount;
            public IntPtr Attributes;
            public string TargetAlias;
            public string UserName;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool CredWrite(ref CREDENTIAL cred, int flags);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool CredDelete(string target, int type, int flags);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool CredRead(string target, int type, int flags, out IntPtr cred);
        [DllImport("advapi32.dll")]
        static extern void CredFree(IntPtr buffer);

        const int CRED_TYPE_GENERIC = 1;
        const int CRED_PERSIST_LOCAL_MACHINE = 2;

        static string Target(string host) { return "TERMSRV/" + host; }

        public static void Save(string host, string user, string password)
        {
            byte[] blob = Encoding.Unicode.GetBytes(password);
            var c = new CREDENTIAL();
            c.Type = CRED_TYPE_GENERIC;
            c.TargetName = Target(host);
            c.UserName = user;
            c.Persist = CRED_PERSIST_LOCAL_MACHINE;
            c.CredentialBlobSize = blob.Length;
            c.CredentialBlob = Marshal.AllocHGlobal(blob.Length);
            try
            {
                Marshal.Copy(blob, 0, c.CredentialBlob, blob.Length);
                if (!CredWrite(ref c, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            finally
            {
                Marshal.Copy(new byte[blob.Length], 0, c.CredentialBlob, blob.Length);
                Marshal.FreeHGlobal(c.CredentialBlob);
            }
        }

        public static bool Exists(string host)
        {
            IntPtr p;
            if (!CredRead(Target(host), CRED_TYPE_GENERIC, 0, out p)) return false;
            CredFree(p);
            return true;
        }

        public static bool Delete(string host) { return CredDelete(Target(host), CRED_TYPE_GENERIC, 0); }
    }

    // ------------------------------------------------------------ connection
    static class Rdp
    {
        public static string MstscPath()
        {
            string sys = Environment.GetFolderPath(Environment.SpecialFolder.System);
            string p = Path.Combine(sys, "mstsc.exe");
            if (File.Exists(p)) return p;
            string native = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Sysnative\\mstsc.exe");
            if (File.Exists(native)) return native;
            return "mstsc.exe";
        }

        public static string BuildArgs(ServerEntry s, out string rdpFile, bool writeFile)
        {
            rdpFile = null;
            var a = new List<string>();
            // the target monitor is ignored with /multimon (that already spans all screens)
            Screen screen = s.MultiMon ? null : Monitors.Find(s.Monitor);
            if (!string.IsNullOrEmpty(s.User) || screen != null)
            {
                // username and window position can only be set through an .rdp file
                string dir = Path.Combine(Path.GetTempPath(), "RemoteAdmin");
                rdpFile = Path.Combine(dir, SafeName(s.DisplayName) + ".rdp");
                if (writeFile)
                {
                    Directory.CreateDirectory(dir);
                    var sb = new StringBuilder();
                    sb.AppendLine("full address:s:" + s.Address);
                    if (!string.IsNullOrEmpty(s.User)) sb.AppendLine("username:s:" + s.User);
                    sb.AppendLine("screen mode id:i:" + (s.FullScreen ? 2 : 1));
                    // physical pixels: correct even when monitors use different scaling (100% / 125% / 150%)
                    if (screen != null) sb.AppendLine("winposstr:s:" + WindowPos(Monitors.PhysicalBounds(screen), s));
                    if (s.Width > 0 && s.Height > 0)
                    {
                        sb.AppendLine("desktopwidth:i:" + s.Width);
                        sb.AppendLine("desktopheight:i:" + s.Height);
                    }
                    sb.AppendLine("use multimon:i:" + (s.MultiMon ? 1 : 0));
                    sb.AppendLine("administrative session:i:" + (s.Admin ? 1 : 0));
                    sb.AppendLine("prompt for credentials:i:0");
                    File.WriteAllText(rdpFile, sb.ToString(), Encoding.Unicode);
                }
                a.Add("\"" + rdpFile + "\"");
            }
            else
            {
                a.Add("/v:" + s.Address);
            }
            if (s.Admin) a.Add("/admin");
            // with a target monitor, full screen and size come only from the .rdp file:
            // /f, /w, /h on the command line make mstsc ignore the window position and open on the main monitor
            if (screen == null)
            {
                if (s.FullScreen) a.Add("/f");
                if (s.Width > 0 && s.Height > 0 && !s.FullScreen) { a.Add("/w:" + s.Width); a.Add("/h:" + s.Height); }
            }
            if (s.MultiMon) a.Add("/multimon");
            if (s.Public) a.Add("/public");
            return string.Join(" ", a.ToArray());
        }

        // "0,showCmd,left,top,right,bottom": mstsc opens (and goes full screen) on the monitor holding this rectangle
        static string WindowPos(Rectangle area, ServerEntry s)
        {
            int w = s.Width > 0 && s.Height > 0 && !s.FullScreen ? s.Width + 16 : area.Width * 3 / 4;
            int h = s.Width > 0 && s.Height > 0 && !s.FullScreen ? s.Height + 39 : area.Height * 3 / 4;
            w = Math.Min(w, area.Width); h = Math.Min(h, area.Height);
            int l = area.X + (area.Width - w) / 2, t = area.Y + (area.Height - h) / 2;
            return "0,1," + l + "," + t + "," + (l + w) + "," + (t + h);
        }

        public static string Preview(ServerEntry s)
        {
            string f;
            string r = "mstsc " + BuildArgs(s, out f, false);
            if (!s.MultiMon && Monitors.Find(s.Monitor) != null) r += "   [on " + Monitors.Describe(s.Monitor) + "]";
            return r;
        }

        public static Process Connect(ServerEntry s)
        {
            string f;
            string args = BuildArgs(s, out f, true);
            var psi = new ProcessStartInfo(MstscPath(), args);
            psi.UseShellExecute = false;
            return Process.Start(psi);
        }

        static string SafeName(string n)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) n = n.Replace(c, '_');
            return n.Length == 0 ? "server" : n;
        }

        public static bool ParseAddress(string text, out string host, out int port)
        {
            host = (text ?? "").Trim();
            port = 3389;
            if (host.Length == 0) return false;
            if (host.StartsWith("["))
            {
                int e = host.IndexOf(']');
                if (e > 0 && e + 1 < host.Length && host[e + 1] == ':')
                {
                    int.TryParse(host.Substring(e + 2), out port);
                    host = host.Substring(0, e + 1);
                }
                return port > 0;
            }
            int i = host.LastIndexOf(':');
            if (i > 0 && host.IndexOf(':') == i)
            {
                if (!int.TryParse(host.Substring(i + 1), out port) || port <= 0 || port > 65535) return false;
                host = host.Substring(0, i);
            }
            return host.Length > 0;
        }

        // TCP probe; returns latency in ms or -1
        public static int Probe(string host, int port, int timeoutMs)
        {
            try
            {
                string h = host.Trim('[', ']');
                var sw = Stopwatch.StartNew();
                using (var c = new TcpClient())
                {
                    var ar = c.BeginConnect(h, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) return -1;
                    c.EndConnect(ar);
                    return (int)sw.ElapsedMilliseconds;
                }
            }
            catch { return -1; }
        }
    }

    // -------------------------------------------------------------- icons
    static class Icons
    {
        public static Bitmap Monitor(Color screen)
        {
            var b = new Bitmap(16, 16);
            using (var g = Graphics.FromImage(b))
            {
                g.SmoothingMode = SmoothingMode.None;
                g.FillRectangle(Brushes.DimGray, 1, 2, 14, 10);
                using (var br = new SolidBrush(screen)) g.FillRectangle(br, 2, 3, 12, 8);
                g.FillRectangle(Brushes.DimGray, 6, 12, 4, 2);
                g.FillRectangle(Brushes.DimGray, 4, 14, 8, 1);
            }
            return b;
        }

        public static Bitmap Folder(bool open)
        {
            var b = new Bitmap(16, 16);
            using (var g = Graphics.FromImage(b))
            {
                var dark = Color.FromArgb(200, 150, 30);
                var light = Color.FromArgb(250, 210, 90);
                using (var bd = new SolidBrush(dark)) g.FillRectangle(bd, 1, 3, 6, 2);
                using (var bd = new SolidBrush(dark)) g.FillRectangle(bd, 1, 4, 14, 10);
                using (var bl = new SolidBrush(light)) g.FillRectangle(bl, open ? 3 : 2, 6, open ? 12 : 12, 7);
            }
            return b;
        }

        public static Bitmap Plus()
        {
            var b = Monitor(Color.FromArgb(70, 130, 200));
            using (var g = Graphics.FromImage(b))
            {
                g.FillRectangle(Brushes.White, 8, 6, 8, 10);
                g.FillRectangle(Brushes.ForestGreen, 11, 7, 2, 8);
                g.FillRectangle(Brushes.ForestGreen, 8, 10, 8, 2);
            }
            return b;
        }

        public static Bitmap FolderPlus()
        {
            var b = Folder(false);
            using (var g = Graphics.FromImage(b))
            {
                g.FillRectangle(Brushes.ForestGreen, 11, 7, 2, 8);
                g.FillRectangle(Brushes.ForestGreen, 8, 10, 8, 2);
            }
            return b;
        }

        public static Bitmap Edit()
        {
            var b = new Bitmap(16, 16);
            using (var g = Graphics.FromImage(b))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var p = new Pen(Color.FromArgb(60, 60, 60), 3)) g.DrawLine(p, 3, 13, 12, 4);
                using (var p = new Pen(Color.Goldenrod, 2)) g.DrawLine(p, 4, 12, 11, 5);
                g.FillRectangle(Brushes.IndianRed, 11, 2, 3, 3);
            }
            return b;
        }

        public static Bitmap Delete()
        {
            var b = new Bitmap(16, 16);
            using (var g = Graphics.FromImage(b))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var p = new Pen(Color.Firebrick, 3)) { g.DrawLine(p, 3, 3, 13, 13); g.DrawLine(p, 13, 3, 3, 13); }
            }
            return b;
        }

        public static Bitmap Connect()
        {
            var b = new Bitmap(16, 16);
            using (var g = Graphics.FromImage(b))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.FillPolygon(Brushes.ForestGreen, new[] { new Point(3, 2), new Point(14, 8), new Point(3, 14) });
            }
            return b;
        }

        public static Bitmap Shield()
        {
            var b = new Bitmap(16, 16);
            using (var g = Graphics.FromImage(b))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var pts = new[] { new Point(8, 1), new Point(14, 3), new Point(13, 10), new Point(8, 15), new Point(3, 10), new Point(2, 3) };
                using (var br = new LinearGradientBrush(new Rectangle(0, 0, 16, 16), Color.RoyalBlue, Color.Gold, 0f))
                    g.FillPolygon(br, pts);
                g.DrawPolygon(Pens.DarkSlateBlue, pts);
            }
            return b;
        }

        public static Bitmap Refresh()
        {
            var b = new Bitmap(16, 16);
            using (var g = Graphics.FromImage(b))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var p = new Pen(Color.SteelBlue, 2)) g.DrawArc(p, 3, 3, 10, 10, 40, 290);
                g.FillPolygon(Brushes.SteelBlue, new[] { new Point(10, 1), new Point(15, 5), new Point(10, 7) });
            }
            return b;
        }

        public static Bitmap Dot(Color c)
        {
            var b = new Bitmap(16, 16);
            using (var g = Graphics.FromImage(b))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var br = new SolidBrush(c)) g.FillEllipse(br, 3, 3, 10, 10);
                using (var p = new Pen(ControlPaint.Dark(c))) g.DrawEllipse(p, 3, 3, 10, 10);
            }
            return b;
        }
    }

    // ------------------------------------------------------- server dialog
    class ServerDialog : Form
    {
        TextBox tName = new TextBox(), tHost = new TextBox(), tUser = new TextBox(), tPass = new TextBox(), tNotes = new TextBox();
        NumericUpDown nPort = new NumericUpDown(), nW = new NumericUpDown(), nH = new NumericUpDown();
        ComboBox cGroup = new ComboBox();
        CheckBox chAdmin = new CheckBox(), chFull = new CheckBox(), chMulti = new CheckBox(), chPublic = new CheckBox(), chSavePass = new CheckBox();
        CheckBox chInherit = new CheckBox();
        ComboBox cMonitor = new ComboBox();
        List<string> monitorDevices;
        Label groupHint = new Label();
        AppData appData;
        TextBox tPreview = new TextBox();
        public ServerEntry Result;
        public string Password;

        public ServerDialog(ServerEntry s, IEnumerable<string> groups, AppData appData, bool isNew)
        {
            this.appData = appData;
            Text = isNew ? "Add Server" : "Server Properties - " + s.DisplayName;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Segoe UI", 9f);
            ClientSize = new Size(470, 520);
            Result = s.Clone();

            var tabs = new TabControl { Location = new Point(10, 10), Size = new Size(450, 420) };
            var pGen = new TabPage("General");
            var pDisp = new TabPage("Display");
            tabs.TabPages.Add(pGen); tabs.TabPages.Add(pDisp);
            Controls.Add(tabs);

            int y = 14;
            AddRow(pGen, "Display name:", tName, ref y);
            AddRow(pGen, "Host / IP:", tHost, ref y);
            nPort.Minimum = 1; nPort.Maximum = 65535; nPort.Width = 90;
            AddRow(pGen, "Port:", nPort, ref y);
            cGroup.DropDownStyle = ComboBoxStyle.DropDown;
            foreach (var g in groups) cGroup.Items.Add(g);
            AddRow(pGen, "Group:", cGroup, ref y);
            chInherit.Text = "Use the group's settings (/admin, display, monitor, user)";
            chInherit.AutoSize = true; chInherit.Location = new Point(120, y - 4);
            pGen.Controls.Add(chInherit); y += 22;
            groupHint.AutoSize = true; groupHint.ForeColor = SystemColors.GrayText; groupHint.Location = new Point(137, y - 4);
            groupHint.MaximumSize = new Size(300, 0);
            pGen.Controls.Add(groupHint); y += 30;
            AddRow(pGen, "User name:", tUser, ref y);
            var hint = new Label { Text = "e.g. DOMAIN\\Administrator or .\\admin (leave empty to be asked)", ForeColor = SystemColors.GrayText, AutoSize = true, Location = new Point(120, y - 6) };
            pGen.Controls.Add(hint); y += 16;
            tPass.UseSystemPasswordChar = true;
            AddRow(pGen, "Password:", tPass, ref y);
            chSavePass.Text = "Save password in Windows Credential Manager (not in the file)";
            chSavePass.AutoSize = true; chSavePass.Location = new Point(120, y - 4);
            pGen.Controls.Add(chSavePass); y += 26;
            chAdmin.Text = "Connect to console / admin session  (mstsc /admin)";
            chAdmin.AutoSize = true; chAdmin.Location = new Point(14, y);
            chAdmin.Font = new Font(Font, FontStyle.Bold);
            pGen.Controls.Add(chAdmin); y += 28;
            var ln = new Label { Text = "Notes:", AutoSize = true, Location = new Point(14, y + 3) };
            pGen.Controls.Add(ln);
            tNotes.Multiline = true; tNotes.ScrollBars = ScrollBars.Vertical;
            tNotes.Location = new Point(120, y); tNotes.Size = new Size(300, 60);
            pGen.Controls.Add(tNotes);

            y = 14;
            chFull.Text = "Full screen  (/f)"; chFull.AutoSize = true; chFull.Location = new Point(14, y); pDisp.Controls.Add(chFull); y += 28;
            chMulti.Text = "Use all monitors  (/multimon)"; chMulti.AutoSize = true; chMulti.Location = new Point(14, y); pDisp.Controls.Add(chMulti); y += 28;
            chPublic.Text = "Public mode, don't cache data  (/public)"; chPublic.AutoSize = true; chPublic.Location = new Point(14, y); pDisp.Controls.Add(chPublic); y += 36;
            nW.Maximum = 8192; nH.Maximum = 8192; nW.Width = 90; nH.Width = 90;
            AddRow(pDisp, "Width (0 = auto):", nW, ref y);
            AddRow(pDisp, "Height (0 = auto):", nH, ref y);
            y += 8;
            cMonitor.DropDownStyle = ComboBoxStyle.DropDownList;
            AddRow(pDisp, "Open on:", cMonitor, ref y);
            cMonitor.Width = 225;
            var btnShow = new Button { Text = "Show", Location = new Point(350, y - 31), Size = new Size(70, 25) };
            btnShow.Click += delegate { ShowMonitor(); };
            new ToolTip().SetToolTip(btnShow, "Show on screen which monitor Remote Desktop will open on");
            pDisp.Controls.Add(btnShow);
            pDisp.Controls.Add(new Label { Text = "Monitor where the Remote Desktop window opens (also in full screen).\n\"Default\" = the monitor chosen on the toolbar.", ForeColor = SystemColors.GrayText, AutoSize = true, MaximumSize = new Size(310, 0), Location = new Point(120, y - 4) });

            var lp = new Label { Text = "Command line:", AutoSize = true, Location = new Point(12, 440) };
            Controls.Add(lp);
            tPreview.ReadOnly = true; tPreview.Font = new Font("Consolas", 9f);
            tPreview.Location = new Point(12, 458); tPreview.Size = new Size(446, 22);
            Controls.Add(tPreview);

            bar = new ApplyBar(this, 488, Snapshot, Commit, delegate
            {
                if (OnApplied != null) OnApplied();
                Password = null; tPass.Text = ""; chSavePass.Checked = false;
            });

            tName.Text = s.Name; tHost.Text = s.Host; nPort.Value = Math.Max(1, Math.Min(65535, s.Port));
            cGroup.Text = s.Group; tUser.Text = s.User; tNotes.Text = s.Notes;
            chAdmin.Checked = s.Admin; chFull.Checked = s.FullScreen; chMulti.Checked = s.MultiMon; chPublic.Checked = s.Public;
            nW.Value = Math.Min(8192, Math.Max(0, s.Width)); nH.Value = Math.Min(8192, Math.Max(0, s.Height));
            monitorDevices = Monitors.FillCombo(cMonitor, s.Monitor, "Default");
            chInherit.Checked = s.InheritGroup;
            chInherit.CheckedChanged += delegate { UpdateInherit(); };
            cGroup.TextChanged += delegate { UpdateInherit(); };
            UpdateInherit();
            if (!isNew && s.Host.Length > 0 && Creds.Exists(s.Host)) tPass.Text = "";
            tPass.TextChanged += delegate { if (tPass.Text.Length > 0) chSavePass.Checked = true; };

            EventHandler upd = delegate { UpdatePreview(); };
            cMonitor.SelectedIndexChanged += upd;
            chInherit.CheckedChanged += upd;
            foreach (Control c in new Control[] { tHost, tUser, nPort, nW, nH, chAdmin, chFull, chMulti, chPublic, cGroup })
            {
                c.TextChanged += upd;
                var cb = c as CheckBox; if (cb != null) cb.CheckedChanged += upd;
                var nu = c as NumericUpDown; if (nu != null) nu.ValueChanged += upd;
            }
            UpdatePreview();
            bar.Init(this);
        }

        ApplyBar bar;
        // called by Apply after Result is filled in; the main window saves it
        public Action OnApplied;
        public bool EverApplied { get { return bar.EverApplied; } }

        string Snapshot()
        {
            var r = Result.Clone();
            Collect(r);
            return string.Join("|", new object[] { r.Name, r.Host, r.Port, r.User, r.Group, r.Admin, r.FullScreen, r.MultiMon, r.Public,
                r.Width, r.Height, r.Monitor, r.InheritGroup, r.Notes, tPass.Text.Length > 0 && chSavePass.Checked });
        }

        void ShowMonitor()
        {
            var r = Result.Clone();
            Collect(r);
            var e = appData.Effective(r);
            if (e.MultiMon) { Monitors.Identify(Screen.AllScreens, s => "Session uses all monitors"); return; }
            var target = Monitors.Find(e.Monitor);
            if (target != null) Monitors.Identify(new[] { target }, s => "Remote Desktop opens here");
            else Monitors.Identify(Screen.AllScreens, s => "No monitor chosen: Windows decides");
        }

        void AddRow(Control parent, string label, Control box, ref int y)
        {
            parent.Controls.Add(new Label { Text = label, AutoSize = true, Location = new Point(14, y + 3) });
            box.Location = new Point(120, y);
            if (!(box is NumericUpDown)) box.Width = 300;
            parent.Controls.Add(box);
            y += 30;
        }

        void Collect(ServerEntry r)
        {
            string host; int port;
            string raw = tHost.Text.Trim();
            bool hasPort = raw.Contains("]:") || (!raw.StartsWith("[") && raw.Count(ch => ch == ':') == 1);
            if (hasPort && Rdp.ParseAddress(raw, out host, out port))
            {
                r.Host = host; r.Port = port;
            }
            else { r.Host = raw; r.Port = (int)nPort.Value; }
            r.Name = tName.Text.Trim();
            r.Group = cGroup.Text.Trim();
            r.User = tUser.Text.Trim();
            r.Notes = tNotes.Text;
            r.Admin = chAdmin.Checked; r.FullScreen = chFull.Checked; r.MultiMon = chMulti.Checked; r.Public = chPublic.Checked;
            r.Width = (int)nW.Value; r.Height = (int)nH.Value;
            r.Monitor = cMonitor.SelectedIndex > 0 ? monitorDevices[cMonitor.SelectedIndex] : "";
            r.InheritGroup = chInherit.Checked && r.Group.Length > 0;
        }

        void UpdateInherit()
        {
            var g = appData.FindGroup(cGroup.Text.Trim());
            chInherit.Enabled = cGroup.Text.Trim().Length > 0;
            bool on = chInherit.Checked && chInherit.Enabled;
            foreach (Control c in new Control[] { chAdmin, chFull, chMulti, chPublic, nW, nH, cMonitor }) c.Enabled = !on;
            if (!chInherit.Enabled) groupHint.Text = "";
            else if (g == null) groupHint.Text = "This group has no settings yet (right-click the group > Group Settings).";
            else groupHint.Text = "Group: " + (g.Admin ? "/admin" : "normal") + (g.FullScreen ? ", full screen" : "")
                + (g.MultiMon ? ", all monitors" : ", " + Monitors.Describe(g.Monitor)) + (g.User.Length > 0 ? ", user " + g.User : "");
        }

        void UpdatePreview()
        {
            var r = Result.Clone();
            Collect(r);
            tPreview.Text = r.Host.Length == 0 ? "" : Rdp.Preview(appData.Effective(r));
        }

        bool Commit()
        {
            var r = Result.Clone();
            Collect(r);
            if (r.Host.Length == 0)
            {
                MessageBox.Show(this, "Enter a host name or IP address.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                tHost.Focus(); return false;
            }
            if (chSavePass.Checked && tPass.Text.Length > 0 && r.User.Length == 0)
            {
                MessageBox.Show(this, "A user name is required to save a password.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                tUser.Focus(); return false;
            }
            Collect(Result);
            Password = chSavePass.Checked && tPass.Text.Length > 0 ? tPass.Text : null;
            return true;
        }
    }

    // ------------------------------------------- OK / Cancel / Apply + unsaved-changes check
    class ApplyBar
    {
        public Button Ok, Cancel, Apply;
        public Label State;
        public bool EverApplied;
        readonly Form form;
        readonly Func<string> snap;
        readonly Func<bool> commit;
        readonly Action applied;
        string saved;

        // snap: text that changes whenever a setting changes; commit: validate + copy fields to the result (false = invalid)
        public ApplyBar(Form f, int y, Func<string> snap, Func<bool> commit, Action applied)
        {
            form = f; this.snap = snap; this.commit = commit; this.applied = applied;
            int w = f.ClientSize.Width;
            State = new Label { AutoSize = false, Location = new Point(12, y + 5), Size = new Size(w - 12 - 3 * 86 - 8, 20) };
            Ok = new Button { Text = "OK", Location = new Point(w - 3 * 86, y), Size = new Size(80, 26) };
            Cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Location = new Point(w - 2 * 86, y), Size = new Size(80, 26) };
            Apply = new Button { Text = "Apply", Location = new Point(w - 86, y), Size = new Size(80, 26), Enabled = false };
            f.Controls.AddRange(new Control[] { State, Ok, Cancel, Apply });
            f.AcceptButton = Ok; f.CancelButton = Cancel;

            Ok.Click += delegate { if (commit()) { f.DialogResult = DialogResult.OK; } };
            Apply.Click += delegate
            {
                if (!commit()) return;
                applied();
                EverApplied = true;
                saved = snap();
                Refresh();
                State.Text = "✓ Changes applied and saved";
                State.ForeColor = Color.ForestGreen;
            };
            f.FormClosing += OnClosing;
        }

        public bool Dirty { get { return snap() != saved; } }

        // call after the dialog has filled its controls
        public void Init(Control root)
        {
            saved = snap();
            Watch(root);
            Refresh();
        }

        void Watch(Control c)
        {
            foreach (Control x in c.Controls)
            {
                if (x == State) continue;
                x.TextChanged += delegate { Refresh(); };
                var cb = x as CheckBox; if (cb != null) cb.CheckedChanged += delegate { Refresh(); };
                var nu = x as NumericUpDown; if (nu != null) nu.ValueChanged += delegate { Refresh(); };
                var co = x as ComboBox; if (co != null) co.SelectedIndexChanged += delegate { Refresh(); };
                Watch(x);
            }
        }

        public void Refresh()
        {
            if (saved == null) return;
            bool d = Dirty;
            Apply.Enabled = d;
            if (d) { State.Text = "● Unsaved changes"; State.ForeColor = Color.DarkOrange; }
            else if (!EverApplied) State.Text = "";
        }

        void OnClosing(object sender, FormClosingEventArgs e)
        {
            if (form.DialogResult == DialogResult.OK || !Dirty) return;
            var r = MessageBox.Show(form, "Save the changes you made?", form.Text, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (r == DialogResult.Yes)
            {
                if (commit()) form.DialogResult = DialogResult.OK;
                else { e.Cancel = true; form.DialogResult = DialogResult.None; }
            }
            else if (r == DialogResult.Cancel) { e.Cancel = true; form.DialogResult = DialogResult.None; }
        }
    }

    // -------------------------------------------------------- group dialog
    class GroupDialog : Form
    {
        TextBox tUser = new TextBox(), tPass = new TextBox();
        CheckBox chAdmin = new CheckBox(), chFull = new CheckBox(), chMulti = new CheckBox(), chPublic = new CheckBox(), chApply = new CheckBox();
        NumericUpDown nW = new NumericUpDown(), nH = new NumericUpDown();
        ComboBox cMonitor = new ComboBox();
        List<string> monitorDevices;
        public GroupSettings Result;
        public string Password;
        public bool ApplyToAll;

        public GroupDialog(GroupSettings g, int serverCount, int inheriting)
        {
            Text = "Group Settings - " + g.Name;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false; ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            AutoScaleDimensions = new SizeF(96F, 96F); AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Segoe UI", 9f);
            ClientSize = new Size(470, 470);
            Result = new GroupSettings { Name = g.Name };

            var box = new GroupBox { Text = "Connection settings for servers in \"" + g.Name + "\"", Location = new Point(10, 10), Size = new Size(450, 330) };
            Controls.Add(box);
            int y = 26;
            Row(box, "User name:", tUser, ref y);
            box.Controls.Add(new Label { Text = "Empty = each server keeps its own user name", ForeColor = SystemColors.GrayText, AutoSize = true, Location = new Point(120, y - 6) });
            y += 16;
            tPass.UseSystemPasswordChar = true;
            Row(box, "Password:", tPass, ref y);
            box.Controls.Add(new Label { Text = "Optional: saved in Credential Manager for each server", ForeColor = SystemColors.GrayText, AutoSize = true, Location = new Point(120, y - 6) });
            y += 22;
            chAdmin.Text = "Admin / console session  (mstsc /admin)"; chAdmin.Font = new Font(Font, FontStyle.Bold);
            Check(box, chAdmin, ref y);
            chFull.Text = "Full screen  (/f)"; Check(box, chFull, ref y);
            chMulti.Text = "Use all monitors  (/multimon)"; Check(box, chMulti, ref y);
            chPublic.Text = "Public mode  (/public)"; Check(box, chPublic, ref y);
            nW.Maximum = 8192; nH.Maximum = 8192; nW.Width = 80; nH.Width = 80;
            box.Controls.Add(new Label { Text = "Size (0 = auto):", AutoSize = true, Location = new Point(14, y + 3) });
            nW.Location = new Point(120, y); nH.Location = new Point(220, y);
            box.Controls.Add(nW); box.Controls.Add(new Label { Text = "x", AutoSize = true, Location = new Point(205, y + 3) }); box.Controls.Add(nH);
            y += 32;
            cMonitor.DropDownStyle = ComboBoxStyle.DropDownList;
            Row(box, "Open on:", cMonitor, ref y);
            cMonitor.Width = 235;
            var btnShow = new Button { Text = "Show", Location = new Point(360, y - 31), Size = new Size(70, 25) };
            btnShow.Click += delegate
            {
                var t = Monitors.Find(cMonitor.SelectedIndex > 0 ? monitorDevices[cMonitor.SelectedIndex] : "");
                if (chMulti.Checked) Monitors.Identify(Screen.AllScreens, s => "Session uses all monitors");
                else if (t != null) Monitors.Identify(new[] { t }, s => "Remote Desktop opens here");
                else Monitors.Identify(Screen.AllScreens, s => "Default: monitor from the toolbar");
            };
            new ToolTip().SetToolTip(btnShow, "Show on screen which monitor Remote Desktop will open on");
            box.Controls.Add(btnShow);

            chApply.Text = "All " + serverCount + " servers of this group use these settings";
            chApply.AutoSize = true; chApply.Location = new Point(14, 352);
            chApply.Checked = serverCount == 0 || inheriting > 0;
            Controls.Add(chApply);
            Controls.Add(new Label { Text = inheriting + " of " + serverCount + " servers use group settings now. Unchecked = servers keep their own\nsettings; a single server can still opt in/out in its Properties.", ForeColor = SystemColors.GrayText, AutoSize = true, Location = new Point(31, 374) });

            bar = new ApplyBar(this, 432, Snapshot, Commit, delegate
            {
                if (OnApplied != null) OnApplied();
                Password = null; tPass.Text = "";
            });

            tUser.Text = g.User; chAdmin.Checked = g.Admin; chFull.Checked = g.FullScreen; chMulti.Checked = g.MultiMon; chPublic.Checked = g.Public;
            nW.Value = Math.Min(8192, Math.Max(0, g.Width)); nH.Value = Math.Min(8192, Math.Max(0, g.Height));
            monitorDevices = Monitors.FillCombo(cMonitor, g.Monitor, "Default (toolbar)");
            chMulti.CheckedChanged += delegate { cMonitor.Enabled = !chMulti.Checked; };
            cMonitor.Enabled = !chMulti.Checked;
            bar.Init(this);
        }

        ApplyBar bar;
        public Action OnApplied;
        public bool EverApplied { get { return bar.EverApplied; } }

        string Snapshot()
        {
            return string.Join("|", new object[] { tUser.Text.Trim(), chAdmin.Checked, chFull.Checked, chMulti.Checked, chPublic.Checked,
                nW.Value, nH.Value, cMonitor.SelectedIndex, chApply.Checked, tPass.Text.Length > 0 });
        }

        void Row(Control p, string label, Control c, ref int y)
        {
            p.Controls.Add(new Label { Text = label, AutoSize = true, Location = new Point(14, y + 3) });
            c.Location = new Point(120, y); c.Width = 310;
            p.Controls.Add(c); y += 30;
        }

        void Check(Control p, CheckBox c, ref int y)
        {
            c.AutoSize = true; c.Location = new Point(14, y); p.Controls.Add(c); y += 26;
        }

        bool Commit()
        {
            if (tPass.Text.Length > 0 && tUser.Text.Trim().Length == 0)
            {
                MessageBox.Show(this, "Enter a user name to save a password for the group.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                tUser.Focus(); return false;
            }
            Result.User = tUser.Text.Trim();
            Result.Admin = chAdmin.Checked; Result.FullScreen = chFull.Checked; Result.MultiMon = chMulti.Checked; Result.Public = chPublic.Checked;
            Result.Width = (int)nW.Value; Result.Height = (int)nH.Value;
            Result.Monitor = cMonitor.SelectedIndex > 0 ? monitorDevices[cMonitor.SelectedIndex] : "";
            Password = tPass.Text.Length > 0 ? tPass.Text : null;
            ApplyToAll = chApply.Checked;
            return true;
        }
    }

    // ---------------------------------------------------------- main form
    class MainForm : Form
    {
        AppData data;
        TreeView tree = new TreeView();
        ListView list = new ListView();
        TextBox details = new TextBox();
        SplitContainer split = new SplitContainer();
        SplitContainer rightSplit = new SplitContainer();
        StatusStrip status = new StatusStrip();
        ToolStripStatusLabel stCount = new ToolStripStatusLabel(), stFile = new ToolStripStatusLabel(), stMsg = new ToolStripStatusLabel(), stVerify = new ToolStripStatusLabel();
        ToolStripTextBox quickBox = new ToolStripTextBox();
        ToolStripButton quickAdmin;
        ToolStripTextBox filterBox = new ToolStripTextBox();
        ToolStripDropDownButton monitorButton = new ToolStripDropDownButton();
        ImageList treeImages = new ImageList(), listImages = new ImageList();
        Dictionary<string, int> probe = new Dictionary<string, int>(); // id -> ms, -1 down, -2 checking
        const string ALL = "\u0001all";
        const string UNGROUPED = "\u0001none";

        public MainForm()
        {
            Text = "RemoteAdmin - Remote Desktop Manager";
            Font = new Font("Segoe UI", 9f);
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            KeyPreview = true;
            using (var g = CreateGraphics()) dpiScale = g.DpiX / 96f;

            Storage.Resolve();
            try { data = Storage.Load(Storage.FilePath); }
            catch (Exception ex)
            {
                MessageBox.Show("Could not read " + Storage.FilePath + ":\n" + ex.Message + "\n\nStarting with an empty list.", "RemoteAdmin", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                data = new AppData();
            }

            treeImages.ColorDepth = ColorDepth.Depth32Bit; listImages.ColorDepth = ColorDepth.Depth32Bit;
            treeImages.Images.Add("all", Icons.Monitor(Color.FromArgb(70, 130, 200)));
            treeImages.Images.Add("folder", Icons.Folder(false));
            treeImages.Images.Add("folderopen", Icons.Folder(true));
            listImages.Images.Add("unknown", Icons.Monitor(Color.FromArgb(70, 130, 200)));
            listImages.Images.Add("up", Icons.Monitor(Color.FromArgb(60, 170, 80)));
            listImages.Images.Add("down", Icons.Monitor(Color.FromArgb(200, 60, 50)));
            listImages.Images.Add("check", Icons.Monitor(Color.FromArgb(230, 180, 40)));

            BuildMenu();
            BuildToolbar();
            BuildBody();
            BuildStatus();
            split.BringToFront();
            toolStrip.SendToBack();
            menuStrip.SendToBack();
            status.SendToBack();

            if (data.WinX >= 0 && SystemInformation.VirtualScreen.Contains(data.WinX + 50, data.WinY + 20))
            {
                StartPosition = FormStartPosition.Manual;
                Location = new Point(data.WinX, data.WinY);
            }
            else StartPosition = FormStartPosition.CenterScreen;
            MinimumSize = new Size(Px(560), Px(340));
            Size = new Size(Math.Max(Px(560), data.WinW), Math.Max(Px(340), data.WinH));
            if (data.WinMax) WindowState = FormWindowState.Maximized;

            Load += delegate
            {
                split.SplitterDistance = Math.Max(Px(110), Math.Min(Px(500), data.Splitter));
                SetCue(quickBox, "Quick connect: host or IP");
                SetCue(filterBox, "Filter");
                FitPanels();
                FitColumns();
                AdaptToolbar();
            };
            Shown += delegate
            {
                AdaptToolbar();
                RefreshTree(ALL);
                list.Focus();
                ProbeAll();
            };
            FormClosing += delegate { SaveWindow(); };
        }

        // ---------------- layout
        void BuildMenu()
        {
            var ms = new MenuStrip();
            var file = new ToolStripMenuItem("&File");
            file.DropDownItems.Add(new ToolStripMenuItem("&Import...", null, delegate { ImportFile(); }));
            file.DropDownItems.Add(new ToolStripMenuItem("&Export...", null, delegate { ExportFile(); }));
            file.DropDownItems.Add(new ToolStripMenuItem("Import from &RDCMan (.rdg)...", null, delegate { ImportRdcman(); }));
            file.DropDownItems.Add(new ToolStripMenuItem("Import from &.rdp files...", null, delegate { ImportRdp(); }));
            file.DropDownItems.Add(new ToolStripSeparator());
            file.DropDownItems.Add(new ToolStripMenuItem("Open data &folder", null, delegate { Process.Start("explorer.exe", "/select,\"" + Storage.FilePath + "\""); }));
            file.DropDownItems.Add(new ToolStripSeparator());
            file.DropDownItems.Add(new ToolStripMenuItem("E&xit", null, delegate { Close(); }));

            var edit = new ToolStripMenuItem("&Edit");
            edit.DropDownItems.Add(new ToolStripMenuItem("Add &Server...", Icons.Plus(), delegate { AddServer(); }) { ShortcutKeys = Keys.Control | Keys.N });
            edit.DropDownItems.Add(new ToolStripMenuItem("Add &Group...", Icons.FolderPlus(), delegate { AddGroup(); }) { ShortcutKeys = Keys.Control | Keys.G });
            edit.DropDownItems.Add(new ToolStripMenuItem("&Properties...", Icons.Edit(), delegate { EditSelected(); }) { ShortcutKeys = Keys.F2 });
            edit.DropDownItems.Add(new ToolStripMenuItem("D&uplicate", null, delegate { DuplicateSelected(); }) { ShortcutKeys = Keys.Control | Keys.D });
            edit.DropDownItems.Add(new ToolStripMenuItem("&Delete", Icons.Delete(), delegate { DeleteSelected(); }) { ShortcutKeyDisplayString = "Del" });
            edit.DropDownItems.Add(new ToolStripSeparator());
            edit.DropDownItems.Add(new ToolStripMenuItem("&Find", null, delegate { filterBox.Focus(); }) { ShortcutKeys = Keys.Control | Keys.F });

            var sess = new ToolStripMenuItem("&Session");
            sess.DropDownItems.Add(new ToolStripMenuItem("&Connect", Icons.Connect(), delegate { ConnectSelected(null); }) { ShortcutKeyDisplayString = "Enter" });
            sess.DropDownItems.Add(new ToolStripMenuItem("Connect as &Admin  (mstsc /admin)", Icons.Shield(), delegate { ConnectSelected(true); }) { ShortcutKeyDisplayString = "Ctrl+Enter" });
            sess.DropDownItems.Add(new ToolStripMenuItem("Connect &normal session", null, delegate { ConnectSelected(false); }) { ShortcutKeyDisplayString = "Shift+Enter" });
            var sessOnMon = new ToolStripMenuItem("Connect on &monitor");
            sessOnMon.DropDownItems.Add("(loading)");
            sessOnMon.DropDownOpening += delegate { FillMonitorMenu(sessOnMon.DropDownItems, null, false, dev => ConnectSelected(null, dev)); };
            sess.DropDownItems.Add(sessOnMon);
            sess.DropDownItems.Add(new ToolStripMenuItem("&Group Settings...", Icons.Edit(), delegate { EditGroup(); }));
            sess.DropDownItems.Add(new ToolStripSeparator());
            sess.DropDownItems.Add(new ToolStripMenuItem("&Test RDP port", Icons.Refresh(), delegate { ProbeSelected(); }) { ShortcutKeys = Keys.F5 });
            sess.DropDownItems.Add(new ToolStripMenuItem("Test &all", null, delegate { ProbeAll(); }) { ShortcutKeys = Keys.Control | Keys.F5 });
            sess.DropDownItems.Add(new ToolStripSeparator());
            sess.DropDownItems.Add(new ToolStripMenuItem("Copy command &line", null, delegate { CopyCommand(); }) { ShortcutKeys = Keys.Control | Keys.Shift | Keys.C });
            sess.DropDownItems.Add(new ToolStripMenuItem("&Forget saved password", null, delegate { ForgetPassword(); }));
            sess.DropDownItems.Add(new ToolStripMenuItem("Open plain &Remote Desktop", null, delegate { Process.Start(Rdp.MstscPath()); }));

            var help = new ToolStripMenuItem("&Help");
            help.DropDownItems.Add(new ToolStripMenuItem("&About RemoteAdmin", null, delegate { About(); }) { ShortcutKeys = Keys.F1 });

            ms.Items.AddRange(new ToolStripItem[] { file, edit, sess, help });
            MainMenuStrip = ms;
            Controls.Add(ms);
            menuStrip = ms;
        }
        MenuStrip menuStrip; ToolStrip toolStrip;

        void BuildToolbar()
        {
            var ts = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden, ImageScalingSize = new Size(16, 16), Padding = new Padding(4, 2, 4, 2) };
            ts.Items.Add(new ToolStripButton("", Icons.Plus(), delegate { AddServer(); }) { ToolTipText = "Add server (Ctrl+N)" });
            ts.Items.Add(new ToolStripButton("", Icons.FolderPlus(), delegate { AddGroup(); }) { ToolTipText = "Add group (Ctrl+G)" });
            ts.Items.Add(new ToolStripButton("", Icons.Edit(), delegate { EditSelected(); }) { ToolTipText = "Properties (F2)" });
            ts.Items.Add(new ToolStripButton("", Icons.Delete(), delegate { DeleteSelected(); }) { ToolTipText = "Delete (Del)" });
            ts.Items.Add(new ToolStripSeparator());
            btnConnect = new ToolStripButton("Connect", Icons.Connect(), delegate { ConnectSelected(null); }) { ToolTipText = "Connect with the server's settings (Enter)" };
            btnAdmin = new ToolStripButton("/admin", Icons.Shield(), delegate { ConnectSelected(true); }) { ToolTipText = "Connect with mstsc /admin (Ctrl+Enter)" };
            ts.Items.Add(btnConnect);
            ts.Items.Add(btnAdmin);
            ts.Items.Add(new ToolStripButton("", Icons.Refresh(), delegate { ProbeAll(); }) { ToolTipText = "Test RDP port on all servers (Ctrl+F5)" });
            monitorButton.Image = Icons.Monitor(Color.FromArgb(60, 170, 80));
            monitorButton.DropDownOpening += delegate { FillMonitorMenu(monitorButton.DropDownItems, data.DefaultMonitor, true, SetDefaultMonitor); };
            monitorButton.DropDownItems.Add("(loading)");
            UpdateMonitorButton();
            ts.Items.Add(monitorButton);
            ts.Items.Add(new ToolStripSeparator());
            lblQuick = new ToolStripLabel("Quick connect:");
            ts.Items.Add(lblQuick);
            quickBox.AutoSize = false;
            quickBox.Width = 170; quickBox.ToolTipText = "host, host:port or IP - press Enter";
            quickBox.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; QuickConnect(); } };
            ts.Items.Add(quickBox);
            quickAdmin = new ToolStripButton("/admin") { CheckOnClick = true, Checked = data.QuickAdmin, ToolTipText = "Use /admin for quick connect", DisplayStyle = ToolStripItemDisplayStyle.Text };
            quickAdmin.CheckedChanged += delegate { data.QuickAdmin = quickAdmin.Checked; Save(); };
            ts.Items.Add(quickAdmin);
            btnGo = new ToolStripButton("Go", Icons.Connect(), delegate { QuickConnect(); }) { ToolTipText = "Quick connect (Enter)" };
            ts.Items.Add(btnGo);

            var filterLbl = new ToolStripLabel("Filter:") { Alignment = ToolStripItemAlignment.Right };
            lblFilter = filterLbl;
            filterBox.Alignment = ToolStripItemAlignment.Right;
            filterBox.AutoSize = false;
            filterBox.Width = 140; filterBox.ToolTipText = "Filter by name, host, user (Ctrl+F)";
            filterBox.TextChanged += delegate { RefreshList(); };
            filterBox.KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) { filterBox.Text = ""; list.Focus(); } else if (e.KeyCode == Keys.Down) { list.Focus(); } };
            ts.Items.Add(filterBox);
            ts.Items.Add(filterLbl);
            Controls.Add(ts);
            toolStrip = ts;
            ts.SizeChanged += delegate { AdaptToolbar(); };
        }

        // ---------------- responsive layout
        ToolStripButton btnConnect, btnAdmin, btnGo;
        ToolStripLabel lblQuick, lblFilter;
        float dpiScale = 1f;
        bool adapting;
        int detailsHeight = -1;

        int Px(int v) { return (int)(v * dpiScale); }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, string lParam);

        static void SetCue(ToolStripTextBox box, string text)
        {
            // grey hint text shown while the box is empty (EM_SETCUEBANNER)
            SendMessage(box.TextBox.Handle, 0x1501, (IntPtr)1, text);
        }

        int ItemWidth(ToolStripItem it)
        {
            if (!it.Available) return 0;
            if (it is ToolStripTextBox) return 0; // sized separately
            return it.GetPreferredSize(Size.Empty).Width + it.Margin.Horizontal;
        }

        // shrink the toolbar step by step instead of pushing items into the overflow menu:
        // 1) full labels, 2) no "Quick connect:" / "Filter:" labels (grey hints instead), 3) icon-only buttons
        void AdaptToolbar()
        {
            if (toolStrip == null || adapting || !IsHandleCreated) return;
            adapting = true;
            toolStrip.SuspendLayout();
            try
            {
                int avail = toolStrip.ClientSize.Width - toolStrip.Padding.Horizontal - Px(14);
                int minBoxes = Px(110) + Px(80) + quickBox.Margin.Horizontal + filterBox.Margin.Horizontal;
                int stage, fixedW = 0;
                for (stage = 0; stage < 3; stage++)
                {
                    ApplyToolbarStage(stage);
                    fixedW = 0;
                    foreach (ToolStripItem it in toolStrip.Items) fixedW += ItemWidth(it);
                    if (fixedW + minBoxes <= avail) break;
                }
                if (stage == 3) stage = 2;
                int free = Math.Max(0, avail - fixedW - quickBox.Margin.Horizontal - filterBox.Margin.Horizontal);
                int q = Math.Max(Px(80), Math.Min(Px(240), free * 55 / 100));
                int f = Math.Max(Px(60), Math.Min(Px(200), free - q));
                quickBox.Width = q;
                filterBox.Width = f;
            }
            finally
            {
                toolStrip.ResumeLayout();
                adapting = false;
            }
        }

        void ApplyToolbarStage(int stage)
        {
            lblQuick.Available = stage == 0;
            lblFilter.Available = stage == 0;
            var style = stage >= 2 ? ToolStripItemDisplayStyle.Image : ToolStripItemDisplayStyle.ImageAndText;
            btnConnect.DisplayStyle = style; btnAdmin.DisplayStyle = style; btnGo.DisplayStyle = style; monitorButton.DisplayStyle = style;
        }

        // columns: minimum width and share of the extra space
        static readonly int[] ColMin = { 110, 100, 48, 100, 70, 75, 85, 115, 60 };
        static readonly int[] ColWeight = { 30, 25, 0, 22, 10, 6, 7, 0, 0 };
        // when the list is too narrow these columns are hidden first (Monitor, Last connected, Group, Port, Mode)
        static readonly int[] ColHideOrder = { 8, 7, 4, 2, 5 };

        void FitColumns()
        {
            if (adapting || list.Columns.Count != ColMin.Length) return;
            adapting = true;
            try
            {
                int avail = list.ClientSize.Width - 2;
                var hidden = new bool[ColMin.Length];
                int minSum = 0, wSum = 0;
                for (int i = 0; i < ColMin.Length; i++) minSum += Px(ColMin[i]);
                foreach (int h in ColHideOrder)
                {
                    if (minSum <= avail) break;
                    hidden[h] = true; minSum -= Px(ColMin[h]);
                }
                for (int i = 0; i < ColMin.Length; i++) if (!hidden[i]) wSum += ColWeight[i];
                int extra = Math.Max(0, avail - minSum);
                int used = 0, last = -1;
                list.BeginUpdate();
                for (int i = 0; i < ColMin.Length; i++)
                {
                    int w = hidden[i] ? 0 : Px(ColMin[i]) + (wSum > 0 ? extra * ColWeight[i] / wSum : 0);
                    list.Columns[i].Width = w;
                    used += w;
                    if (ColWeight[i] > 0 && !hidden[i]) last = i;
                }
                // give rounding leftovers to the last stretchable column so there is no gap on the right
                if (extra > 0 && last >= 0 && used < avail) list.Columns[last].Width += avail - used;
                list.EndUpdate();
            }
            finally { adapting = false; }
        }

        // keeps the details pane at the height the user chose, but never more than a third of the space
        void FitPanels()
        {
            if (rightSplit.Height <= 0 || split.Width <= 0) return;
            if (detailsHeight < 0) detailsHeight = Px(110);
            int maxDetails = Math.Max(Px(50), rightSplit.Height / 3);
            int h = Math.Max(Px(50), Math.Min(detailsHeight, maxDetails));
            int dist = rightSplit.Height - h - rightSplit.SplitterWidth;
            if (dist > rightSplit.Panel1MinSize && dist != rightSplit.SplitterDistance) { inPanelFit = true; rightSplit.SplitterDistance = dist; inPanelFit = false; }

            int maxTree = Math.Max(Px(110), split.Width * 35 / 100);
            if (split.SplitterDistance > maxTree) split.SplitterDistance = maxTree;
        }
        bool inPanelFit;

        void BuildBody()
        {
            split.Dock = DockStyle.Fill;
            split.FixedPanel = FixedPanel.Panel1;
            split.SplitterWidth = 4;

            tree.Dock = DockStyle.Fill;
            tree.ImageList = treeImages;
            tree.HideSelection = false;
            tree.ShowLines = true; tree.ShowRootLines = false;
            tree.LabelEdit = true;
            tree.BorderStyle = BorderStyle.None;
            tree.AllowDrop = true;
            tree.AfterSelect += delegate { RefreshList(); };
            tree.BeforeLabelEdit += (s, e) => { if (e.Node.Tag as string == ALL || e.Node.Tag as string == UNGROUPED) e.CancelEdit = true; };
            tree.AfterLabelEdit += OnRenameGroup;
            tree.DragOver += (s, e) =>
            {
                var n = tree.GetNodeAt(tree.PointToClient(new Point(e.X, e.Y)));
                e.Effect = (n != null && e.Data.GetDataPresent(typeof(List<ServerEntry>)) && n.Tag as string != ALL) ? DragDropEffects.Move : DragDropEffects.None;
            };
            tree.DragDrop += OnTreeDrop;
            tree.NodeMouseClick += (s, e) => { if (e.Button == MouseButtons.Right) tree.SelectedNode = e.Node; };
            var treeMenu = new ContextMenuStrip();
            var miGroup = new ToolStripMenuItem("Group Settings...", Icons.Edit(), delegate { EditGroup(); });
            miGroup.Font = new Font(treeMenu.Font, FontStyle.Bold);
            treeMenu.Items.Add(miGroup);
            treeMenu.Items.Add(new ToolStripSeparator());
            treeMenu.Opening += delegate { var n = tree.SelectedNode; miGroup.Enabled = n != null && IsUserGroup(n); };
            treeMenu.Items.Add("Add server...", Icons.Plus(), delegate { AddServer(); });
            treeMenu.Items.Add("Add group...", Icons.FolderPlus(), delegate { AddGroup(); });
            treeMenu.Items.Add("Rename group", null, delegate { var n = tree.SelectedNode; if (n != null && IsUserGroup(n)) n.BeginEdit(); });
            treeMenu.Items.Add("Delete group", Icons.Delete(), delegate { DeleteGroup(); });
            treeMenu.Items.Add(new ToolStripSeparator());
            treeMenu.Items.Add("Test all in group", Icons.Refresh(), delegate { ProbeVisible(); });
            tree.ContextMenuStrip = treeMenu;
            split.Panel1.Controls.Add(tree);

            rightSplit.Dock = DockStyle.Fill;
            rightSplit.Orientation = Orientation.Horizontal;
            rightSplit.FixedPanel = FixedPanel.Panel2;
            rightSplit.SplitterWidth = 4;

            list.Dock = DockStyle.Fill;
            list.View = View.Details;
            list.FullRowSelect = true;
            list.GridLines = true;
            list.HideSelection = false;
            list.SmallImageList = listImages;
            list.BorderStyle = BorderStyle.None;
            list.Columns.Add("Name", 170);
            list.Columns.Add("Host", 150);
            list.Columns.Add("Port", 55, HorizontalAlignment.Right);
            list.Columns.Add("User", 130);
            list.Columns.Add("Group", 100);
            list.Columns.Add("Mode", 70);
            list.Columns.Add("RDP port", 80);
            list.Columns.Add("Last connected", 125);
            list.Columns.Add("Monitor", 60);
            tree.NodeMouseDoubleClick += (s, e) => { if (IsUserGroup(e.Node)) EditGroup(); };
            list.DoubleClick += delegate { ConnectSelected(null); };
            list.SelectedIndexChanged += delegate { UpdateDetails(); };
            list.ItemDrag += delegate { var sel = Selected(); if (sel.Count > 0) list.DoDragDrop(sel, DragDropEffects.Move); };
            list.ColumnClick += OnColumnClick;
            list.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter && e.Modifiers == Keys.None) { e.SuppressKeyPress = true; ConnectSelected(null); }
                else if (e.KeyCode == Keys.Delete) { e.SuppressKeyPress = true; DeleteSelected(); }
                else if (e.KeyCode == Keys.A && e.Control) { foreach (ListViewItem i in list.Items) i.Selected = true; }
            };
            var lm = new ContextMenuStrip();
            var miConnect = new ToolStripMenuItem("Connect", Icons.Connect(), delegate { ConnectSelected(null); });
            miConnect.Font = new Font(lm.Font, FontStyle.Bold);
            lm.Items.Add(miConnect);
            lm.Items.Add("Connect as Admin  (mstsc /admin)", Icons.Shield(), delegate { ConnectSelected(true); });
            lm.Items.Add("Connect normal session", null, delegate { ConnectSelected(false); });
            var miOnMon = new ToolStripMenuItem("Connect on monitor", Icons.Monitor(Color.FromArgb(60, 170, 80)));
            miOnMon.DropDownItems.Add("(loading)");
            miOnMon.DropDownOpening += delegate { FillMonitorMenu(miOnMon.DropDownItems, null, false, dev => ConnectSelected(null, dev)); };
            lm.Items.Add(miOnMon);
            lm.Items.Add(new ToolStripSeparator());
            lm.Items.Add("Test RDP port", Icons.Refresh(), delegate { ProbeSelected(); });
            lm.Items.Add("Copy command line", null, delegate { CopyCommand(); });
            lm.Items.Add("Copy host", null, delegate { var s = Selected(); if (s.Count > 0) Clipboard.SetText(string.Join(Environment.NewLine, s.Select(x => x.Address).ToArray())); });
            lm.Items.Add(new ToolStripSeparator());
            lm.Items.Add("Properties...", Icons.Edit(), delegate { EditSelected(); });
            lm.Items.Add("Duplicate", null, delegate { DuplicateSelected(); });
            lm.Items.Add("Delete", Icons.Delete(), delegate { DeleteSelected(); });
            list.ContextMenuStrip = lm;
            rightSplit.Panel1.Controls.Add(list);

            details.Dock = DockStyle.Fill;
            details.Multiline = true;
            details.ReadOnly = true;
            details.BackColor = SystemColors.Window;
            details.BorderStyle = BorderStyle.None;
            details.Font = new Font("Consolas", 9f);
            details.ScrollBars = ScrollBars.Vertical;
            rightSplit.Panel2.Controls.Add(details);
            rightSplit.Panel2.Padding = new Padding(6, 4, 4, 4);
            rightSplit.Panel2.BackColor = SystemColors.Window;

            split.Panel2.Controls.Add(rightSplit);
            Controls.Add(split);
            split.BringToFront();

            rightSplit.Panel1MinSize = 40;
            rightSplit.Panel2MinSize = 40;
            split.Panel1MinSize = 100;
            split.Panel2MinSize = 250;
            rightSplit.SplitterMoved += delegate { if (!inPanelFit && rightSplit.Height > 0) detailsHeight = rightSplit.Height - rightSplit.SplitterDistance - rightSplit.SplitterWidth; };
            rightSplit.SizeChanged += delegate { FitPanels(); };
            split.SizeChanged += delegate { FitPanels(); };
            list.ClientSizeChanged += delegate { FitColumns(); };
        }

        void BuildStatus()
        {
            stMsg.Spring = true; stMsg.TextAlign = ContentAlignment.MiddleLeft;
            stFile.ForeColor = SystemColors.GrayText;
            status.Items.AddRange(new ToolStripItem[] { stCount, new ToolStripSeparator(), stMsg, stVerify, stFile });
            stVerify.Font = new Font(status.Font, FontStyle.Bold);
            Controls.Add(status);
            stFile.Text = "Data: " + Path.GetFileName(Storage.FilePath);
            stFile.ToolTipText = Storage.FilePath;
            status.ShowItemToolTips = true;
        }

        // ---------------- tree / list
        bool IsUserGroup(TreeNode n) { var t = n.Tag as string; return t != null && t != ALL && t != UNGROUPED; }

        IEnumerable<string> AllGroups()
        {
            return data.Groups.Concat(data.Servers.Select(s => s.Group)).Where(g => !string.IsNullOrEmpty(g))
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(g => g, StringComparer.CurrentCultureIgnoreCase);
        }

        string CurrentGroup()
        {
            var n = tree.SelectedNode;
            return n == null ? ALL : (string)n.Tag;
        }

        void RefreshTree(string select)
        {
            tree.BeginUpdate();
            tree.Nodes.Clear();
            var root = new TreeNode("All servers (" + data.Servers.Count + ")") { Tag = ALL, ImageKey = "all", SelectedImageKey = "all" };
            tree.Nodes.Add(root);
            TreeNode sel = root;
            foreach (var g in AllGroups())
            {
                int c = data.Servers.Count(s => string.Equals(s.Group, g, StringComparison.OrdinalIgnoreCase));
                var n = new TreeNode(g) { Tag = g, ImageKey = "folder", SelectedImageKey = "folderopen", ToolTipText = c + " server(s)" };
                root.Nodes.Add(n);
                if (string.Equals(g, select, StringComparison.OrdinalIgnoreCase)) sel = n;
            }
            if (data.Servers.Any(s => string.IsNullOrEmpty(s.Group)) && root.Nodes.Count > 0)
            {
                var n = new TreeNode("(no group)") { Tag = UNGROUPED, ImageKey = "folder", SelectedImageKey = "folderopen", ForeColor = SystemColors.GrayText };
                root.Nodes.Add(n);
                if (select == UNGROUPED) sel = n;
            }
            root.Expand();
            tree.EndUpdate();
            tree.SelectedNode = sel;
            RefreshList();
        }

        int sortCol = 0; bool sortAsc = true;

        void RefreshList()
        {
            var keep = new HashSet<string>(Selected().Select(s => s.Id));
            string g = CurrentGroup();
            string f = filterBox.Text.Trim();
            IEnumerable<ServerEntry> q = data.Servers;
            if (g == UNGROUPED) q = q.Where(s => string.IsNullOrEmpty(s.Group));
            else if (g != ALL) q = q.Where(s => string.Equals(s.Group, g, StringComparison.OrdinalIgnoreCase));
            if (f.Length > 0)
                q = q.Where(s => (s.Name + "\n" + s.Host + "\n" + s.User + "\n" + s.Notes + "\n" + s.Group).IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0);
            var items = q.ToList();
            Comparison<ServerEntry> cmp;
            switch (sortCol)
            {
                case 1: cmp = (a, b) => string.Compare(a.Host, b.Host, StringComparison.OrdinalIgnoreCase); break;
                case 2: cmp = (a, b) => a.Port.CompareTo(b.Port); break;
                case 3: cmp = (a, b) => string.Compare(a.User, b.User, StringComparison.OrdinalIgnoreCase); break;
                case 4: cmp = (a, b) => string.Compare(a.Group, b.Group, StringComparison.OrdinalIgnoreCase); break;
                case 5: cmp = (a, b) => a.Admin.CompareTo(b.Admin); break;
                case 6: cmp = (a, b) => ProbeVal(a).CompareTo(ProbeVal(b)); break;
                case 7: cmp = (a, b) => a.LastConnected.CompareTo(b.LastConnected); break;
                default: cmp = (a, b) => string.Compare(a.DisplayName, b.DisplayName, StringComparison.CurrentCultureIgnoreCase); break;
            }
            items.Sort(sortAsc ? cmp : (a, b) => cmp(b, a));

            list.BeginUpdate();
            list.Items.Clear();
            foreach (var s in items)
            {
                var e = data.Effective(s);
                var it = new ListViewItem(s.DisplayName) { Tag = s };
                it.SubItems.Add(s.Host);
                it.SubItems.Add(s.Port.ToString());
                it.SubItems.Add(e.User);
                it.SubItems.Add(s.Group);
                it.SubItems.Add((e.Admin ? "/admin" : "normal") + (s.InheritGroup && data.FindGroup(s.Group) != null ? " (group)" : ""));
                it.SubItems.Add(ProbeText(s));
                it.SubItems.Add(s.LastConnected == DateTime.MinValue ? "" : s.LastConnected.ToString("yyyy-MM-dd HH:mm"));
                it.SubItems.Add(e.MultiMon ? "all" : Monitors.Find(e.Monitor) != null ? Monitors.Number(e.Monitor).ToString() : "");
                it.ImageKey = ProbeKey(s);
                if (e.Admin) it.SubItems[5].ForeColor = Color.DarkBlue;
                it.UseItemStyleForSubItems = false;
                int p = ProbeVal(s);
                if (p == -1) it.SubItems[6].ForeColor = Color.Firebrick;
                else if (p >= 0) it.SubItems[6].ForeColor = Color.ForestGreen;
                if (keep.Contains(s.Id)) it.Selected = true;
                list.Items.Add(it);
            }
            list.EndUpdate();
            stCount.Text = items.Count + " of " + data.Servers.Count + " server(s)";
            UpdateDetails();
        }

        int ProbeVal(ServerEntry s) { int v; return probe.TryGetValue(s.Id, out v) ? v : -3; }
        string ProbeText(ServerEntry s)
        {
            int v = ProbeVal(s);
            if (v == -3) return "";
            if (v == -2) return "checking...";
            if (v == -1) return "no response";
            return "open " + v + " ms";
        }
        string ProbeKey(ServerEntry s)
        {
            int v = ProbeVal(s);
            return v == -2 ? "check" : v == -1 ? "down" : v >= 0 ? "up" : "unknown";
        }

        void OnColumnClick(object sender, ColumnClickEventArgs e)
        {
            if (sortCol == e.Column) sortAsc = !sortAsc; else { sortCol = e.Column; sortAsc = true; }
            RefreshList();
        }

        void UpdateDetails()
        {
            var sel = Selected();
            if (sel.Count == 0)
            {
                details.Text = data.Servers.Count == 0
                    ? "No servers yet. Press Ctrl+N to add one, or type a host in Quick connect and press Enter."
                    : "Select a server. Enter = connect, Ctrl+Enter = connect with /admin, F2 = properties, F5 = test port.";
                return;
            }
            if (sel.Count > 1) { details.Text = sel.Count + " servers selected."; return; }
            var s = data.Effective(sel[0]);
            var sb = new StringBuilder();
            bool fromGroup = sel[0].InheritGroup && data.FindGroup(sel[0].Group) != null;
            sb.AppendLine(s.DisplayName + "   [" + s.Address + "]" + (fromGroup ? "   - settings from group \"" + s.Group + "\"" : ""));
            sb.AppendLine("Monitor:  " + (s.MultiMon ? "all monitors (/multimon)" : Monitors.Describe(s.Monitor)));
            sb.AppendLine("User:     " + (s.User.Length == 0 ? "(prompt)" : s.User) + (Creds.Exists(s.Host) ? "   - password saved in Credential Manager" : ""));
            sb.AppendLine("Session:  " + (s.Admin ? "console / admin (/admin)" : "normal") + (s.FullScreen ? ", full screen" : "") + (s.MultiMon ? ", multimon" : "")
                + (s.Width > 0 && s.Height > 0 ? ", " + s.Width + "x" + s.Height : ""));
            sb.AppendLine("Command:  " + Rdp.Preview(s));
            if (!string.IsNullOrEmpty(s.Notes)) sb.AppendLine("Notes:    " + s.Notes.Replace("\r\n", "\r\n          "));
            details.Text = sb.ToString();
        }

        List<ServerEntry> Selected()
        {
            var r = new List<ServerEntry>();
            foreach (ListViewItem i in list.SelectedItems) r.Add((ServerEntry)i.Tag);
            return r;
        }

        // ---------------- actions
        void Save()
        {
            try { Storage.Save(data, Storage.FilePath); stMsg.Text = ""; }
            catch (Exception ex) { stMsg.Text = "Save failed: " + ex.Message; }
        }

        void SaveWindow()
        {
            data.WinMax = WindowState == FormWindowState.Maximized;
            var b = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            data.WinX = b.X; data.WinY = b.Y; data.WinW = b.Width; data.WinH = b.Height;
            data.Splitter = split.SplitterDistance;
            Save();
        }

        void AddServer()
        {
            var s = new ServerEntry();
            string g = CurrentGroup();
            if (g != ALL && g != UNGROUPED) { s.Group = g; s.InheritGroup = data.FindGroup(g) != null; }
            string q = quickBox.Text.Trim();
            if (q.Length > 0) { string h; int p; if (Rdp.ParseAddress(q, out h, out p)) { s.Host = h; s.Port = p; } }
            using (var d = new ServerDialog(s, AllGroups(), data, true))
            {
                d.OnApplied = delegate { CommitServer(d, null); };
                if (d.ShowDialog(this) == DialogResult.OK) CommitServer(d, null);
            }
        }

        // saves the dialog's server (new or edited); used by both OK and Apply
        void CommitServer(ServerDialog d, ServerEntry original)
        {
            int idx = original == null ? -1 : data.Servers.IndexOf(original);
            if (idx >= 0)
            {
                d.Result.LastConnected = original.LastConnected;
                data.Servers[idx] = d.Result;
            }
            else if (!data.Servers.Contains(d.Result)) data.Servers.Add(d.Result);
            probe.Remove(d.Result.Id);
            StorePassword(d);
            Save();
            RefreshTree(CurrentGroup());
            SelectServer(d.Result);
            stMsg.Text = "Saved: " + d.Result.DisplayName;
        }

        void StorePassword(ServerDialog d)
        {
            if (d.Password == null) return;
            try { Creds.Save(d.Result.Host, d.Result.User, d.Password); stMsg.Text = "Password saved in Windows Credential Manager for TERMSRV/" + d.Result.Host; }
            catch (Exception ex) { MessageBox.Show(this, "Could not save password: " + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }

        void SelectServer(ServerEntry s)
        {
            foreach (ListViewItem i in list.Items)
            {
                i.Selected = i.Tag == s;
                if (i.Selected) { i.Focused = true; i.EnsureVisible(); }
            }
            list.Focus();
        }

        void EditSelected()
        {
            var sel = Selected();
            if (sel.Count == 0)
            {
                EditGroup();
                return;
            }
            var s = sel[0];
            using (var d = new ServerDialog(s, AllGroups(), data, false))
            {
                d.OnApplied = delegate { CommitServer(d, s); };
                if (d.ShowDialog(this) == DialogResult.OK) CommitServer(d, s);
            }
        }

        void DuplicateSelected()
        {
            var sel = Selected();
            if (sel.Count == 0) return;
            var c = sel[0].Clone();
            c.Id = Guid.NewGuid().ToString("N");
            c.Name = sel[0].DisplayName + " (copy)";
            c.LastConnected = DateTime.MinValue;
            data.Servers.Add(c);
            Save();
            RefreshTree(CurrentGroup());
            SelectServer(c);
        }

        void DeleteSelected()
        {
            var sel = Selected();
            if (sel.Count == 0) { if (tree.Focused) DeleteGroup(); return; }
            string what = sel.Count == 1 ? "\"" + sel[0].DisplayName + "\"" : sel.Count + " servers";
            if (MessageBox.Show(this, "Delete " + what + "?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            foreach (var s in sel) { data.Servers.Remove(s); probe.Remove(s.Id); }
            Save();
            RefreshTree(CurrentGroup());
        }

        void AddGroup()
        {
            string name = Prompt("Add Group", "Group name:", "");
            if (string.IsNullOrEmpty(name)) return;
            if (!AllGroups().Contains(name, StringComparer.OrdinalIgnoreCase)) data.Groups.Add(name);
            Save();
            RefreshTree(name);
        }

        void DeleteGroup()
        {
            var n = tree.SelectedNode;
            if (n == null || !IsUserGroup(n)) return;
            string g = (string)n.Tag;
            int c = data.Servers.Count(s => string.Equals(s.Group, g, StringComparison.OrdinalIgnoreCase));
            string msg = "Delete group \"" + g + "\"?" + (c > 0 ? "\n\nIts " + c + " server(s) will be kept and moved to (no group)." : "");
            if (MessageBox.Show(this, msg, Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            data.Groups.RemoveAll(x => string.Equals(x, g, StringComparison.OrdinalIgnoreCase));
            data.GroupOptions.RemoveAll(x => string.Equals(x.Name, g, StringComparison.OrdinalIgnoreCase));
            foreach (var s in data.Servers) if (string.Equals(s.Group, g, StringComparison.OrdinalIgnoreCase)) { s.Group = ""; s.InheritGroup = false; }
            Save();
            RefreshTree(ALL);
        }

        void OnRenameGroup(object sender, NodeLabelEditEventArgs e)
        {
            if (e.Label == null) return;
            string nn = e.Label.Trim();
            string old = (string)e.Node.Tag;
            if (nn.Length == 0 || string.Equals(nn, old)) { e.CancelEdit = true; return; }
            e.CancelEdit = true;
            for (int i = 0; i < data.Groups.Count; i++) if (string.Equals(data.Groups[i], old, StringComparison.OrdinalIgnoreCase)) data.Groups[i] = nn;
            if (!data.Groups.Contains(nn, StringComparer.OrdinalIgnoreCase)) data.Groups.Add(nn);
            foreach (var s in data.Servers) if (string.Equals(s.Group, old, StringComparison.OrdinalIgnoreCase)) s.Group = nn;
            foreach (var gs in data.GroupOptions) if (string.Equals(gs.Name, old, StringComparison.OrdinalIgnoreCase)) gs.Name = nn;
            Save();
            BeginInvoke(new Action(() => RefreshTree(nn)));
        }

        void OnTreeDrop(object sender, DragEventArgs e)
        {
            var n = tree.GetNodeAt(tree.PointToClient(new Point(e.X, e.Y)));
            var items = e.Data.GetData(typeof(List<ServerEntry>)) as List<ServerEntry>;
            if (n == null || items == null || n.Tag as string == ALL) return;
            string g = n.Tag as string == UNGROUPED ? "" : (string)n.Tag;
            foreach (var s in items) s.Group = g;
            Save();
            RefreshTree(CurrentGroup());
            stMsg.Text = items.Count + " server(s) moved to " + (g.Length == 0 ? "(no group)" : g);
        }

        void ConnectSelected(bool? admin) { ConnectSelected(admin, null); }

        // monitor: null = use settings, "" = default, device name = this monitor only for this launch
        void ConnectSelected(bool? admin, string monitor)
        {
            var sel = Selected();
            if (sel.Count == 0) { if (quickBox.Text.Trim().Length > 0) QuickConnect(); return; }
            if (sel.Count > 5 && MessageBox.Show(this, "Open " + sel.Count + " Remote Desktop windows?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            foreach (var s in sel)
            {
                var c = data.Effective(s);
                if (admin.HasValue) c.Admin = admin.Value;
                if (monitor != null) { c.Monitor = monitor; c.MultiMon = false; }
                if (Launch(c)) s.LastConnected = DateTime.Now;
            }
            Save();
            RefreshList();
        }

        // ---------------- group settings
        void EditGroup()
        {
            var n = tree.SelectedNode;
            if (n == null || !IsUserGroup(n)) { stMsg.Text = "Select a group (folder) on the left first."; return; }
            string name = (string)n.Tag;
            var current = data.FindGroup(name) ?? new GroupSettings { Name = name };
            var members = data.Servers.Where(s => string.Equals(s.Group, name, StringComparison.OrdinalIgnoreCase)).ToList();
            using (var d = new GroupDialog(current, members.Count, members.Count(s => s.InheritGroup)))
            {
                d.OnApplied = delegate { CommitGroup(d, name, members); };
                if (d.ShowDialog(this) == DialogResult.OK) CommitGroup(d, name, members);
            }
        }

        // saves group settings; used by both OK and Apply
        void CommitGroup(GroupDialog d, string name, List<ServerEntry> members)
        {
            data.GroupOptions.RemoveAll(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            data.GroupOptions.Add(d.Result);
            foreach (var s in members) s.InheritGroup = d.ApplyToAll;
            int saved = 0;
            if (d.Password != null)
            {
                foreach (var s in members)
                {
                    try { Creds.Save(s.Host, d.Result.User, d.Password); saved++; }
                    catch (Exception ex) { MessageBox.Show(this, "Could not save password for " + s.Host + ": " + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); break; }
                }
            }
            Save();
            RefreshList();
            stMsg.Text = "Group \"" + name + "\" saved" + (d.ApplyToAll ? ", used by " + members.Count + " server(s)" : "") + (saved > 0 ? ", password stored for " + saved + " server(s)" : "") + ".";
        }

        // fills a menu with "Default" + one item per monitor; click -> action(device)
        void FillMonitorMenu(ToolStripItemCollection items, string current, bool withDefault, Action<string> pick)
        {
            items.Clear();
            if (withDefault)
            {
                var d = new ToolStripMenuItem("Default (whatever Windows picks)", null, delegate { pick(""); });
                d.Checked = string.IsNullOrEmpty(current);
                items.Add(d);
                items.Add(new ToolStripSeparator());
            }
            foreach (var s in Monitors.Sorted())
            {
                string dev = s.DeviceName;
                var it = new ToolStripMenuItem(Monitors.Label(s), Icons.Monitor(s.Primary ? Color.FromArgb(70, 130, 200) : Color.FromArgb(60, 170, 80)), delegate { pick(dev); });
                it.Checked = string.Equals(current, dev, StringComparison.OrdinalIgnoreCase);
                items.Add(it);
            }
            items.Add(new ToolStripSeparator());
            items.Add(new ToolStripMenuItem("Identify monitors (show numbers)", null, delegate { Monitors.Identify(Screen.AllScreens, s => Monitors.Label(s)); }));
        }

        // ---------------- checking which monitor the Remote Desktop window really opened on
        delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hWnd, StringBuilder name, int max);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] static extern bool IsWindow(IntPtr hWnd);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int w, int h, uint flags);
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }

        // the Remote Desktop session window of this mstsc process (class TscShellContainerClass), visible
        static IntPtr FindRdpWindow(int pid)
        {
            IntPtr found = IntPtr.Zero;
            EnumWindows((h, l) =>
            {
                uint p;
                GetWindowThreadProcessId(h, out p);
                if (p != pid || !IsWindowVisible(h)) return true;
                var sb = new StringBuilder(64);
                GetClassName(h, sb, sb.Capacity);
                if (sb.ToString() == "TscShellContainerClass") { found = h; return false; }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        void VerifyMonitor(Process proc, ServerEntry s)
        {
            if (proc == null) return;
            string expected = !s.MultiMon && Monitors.Find(s.Monitor) != null ? s.Monitor : null;
            string name = s.DisplayName;
            var target = expected == null ? null : Monitors.Find(expected);
            SetVerify(target != null ? "Waiting for " + name + " to open on " + Monitors.Describe(expected) + "..." : "", SystemColors.GrayText);
            var th = new Thread(delegate()
            {
                // work in real pixels for every monitor, whatever their Windows scaling
                try { SetThreadDpiAwarenessContext((IntPtr)(-4)); } catch (EntryPointNotFoundException) { }
                IntPtr h = IntPtr.Zero;
                var sw = Stopwatch.StartNew();
                // the session window becomes visible only after logging in: wait up to 5 minutes
                while (sw.Elapsed.TotalSeconds < 300)
                {
                    try { if (proc.HasExited) { UI(() => SetVerify("", SystemColors.ControlText)); return; } } catch { return; }
                    h = FindRdpWindow(proc.Id);
                    if (h != IntPtr.Zero) break;
                    Thread.Sleep(100);
                }
                if (h == IntPtr.Zero) { UI(() => SetVerify("Could not find the window of " + name + " to check the monitor", Color.DarkOrange)); return; }

                if (target == null)
                {
                    Thread.Sleep(1000);
                    var on = MonitorOf(h);
                    if (on != null) UI(() => SetVerify(name + " opened on Monitor " + Monitors.Number(on.DeviceName), SystemColors.ControlText));
                    return;
                }

                // keep it on the target monitor while mstsc settles (it may switch to full screen a moment later)
                int moves = 0;
                var settle = Stopwatch.StartNew();
                while (settle.Elapsed.TotalSeconds < 8 && IsWindow(h))
                {
                    var on = MonitorOf(h);
                    if (on != null && !string.Equals(on.DeviceName, target.DeviceName, StringComparison.OrdinalIgnoreCase) && moves < 5)
                    {
                        MoveToMonitor(h, on, target);
                        moves++;
                    }
                    Thread.Sleep(on != null && string.Equals(on.DeviceName, target.DeviceName, StringComparison.OrdinalIgnoreCase) ? 400 : 150);
                }
                if (!IsWindow(h)) return;
                var final = MonitorOf(h);
                string tn = "Monitor " + Monitors.Number(target.DeviceName);
                bool ok = final != null && string.Equals(final.DeviceName, target.DeviceName, StringComparison.OrdinalIgnoreCase);
                if (ok && moves == 0) UI(() => SetVerify("✓ " + name + " opened on " + tn, Color.ForestGreen));
                else if (ok) UI(() => SetVerify("✓ " + name + " is on " + tn + " (moved automatically)", Color.ForestGreen));
                else UI(() => SetVerify("✗ " + name + " could not be moved to " + tn, Color.Firebrick));
            });
            th.IsBackground = true;
            th.Start();
        }

        [DllImport("user32.dll")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr ctx);

        // monitor holding the centre of the window (physical pixels)
        static Screen MonitorOf(IntPtr h)
        {
            RECT rc;
            if (!GetWindowRect(h, out rc)) return null;
            return Monitors.FromPhysicalPoint(new Point((rc.Left + rc.Right) / 2, (rc.Top + rc.Bottom) / 2));
        }

        // full-screen windows fill the target monitor; normal windows keep their size and are centred
        static void MoveToMonitor(IntPtr h, Screen from, Screen to)
        {
            RECT rc;
            if (!GetWindowRect(h, out rc)) return;
            var src = Monitors.PhysicalBounds(from);
            var dst = Monitors.PhysicalBounds(to);
            int w = rc.Right - rc.Left, hh = rc.Bottom - rc.Top;
            bool full = w >= src.Width && hh >= src.Height;
            if (full) SetWindowPos(h, IntPtr.Zero, dst.X, dst.Y, dst.Width, dst.Height, 0x0004 | 0x0010 /*NOZORDER|NOACTIVATE*/);
            else
            {
                w = Math.Min(w, dst.Width); hh = Math.Min(hh, dst.Height);
                SetWindowPos(h, IntPtr.Zero, dst.X + (dst.Width - w) / 2, dst.Y + (dst.Height - hh) / 2, w, hh, 0x0004 | 0x0010);
            }
        }

        void UI(Action a)
        {
            try { if (!IsDisposed) BeginInvoke(a); } catch (InvalidOperationException) { }
        }

        void SetVerify(string text, Color c)
        {
            stVerify.Text = text;
            stVerify.ForeColor = c;
        }


        void SetDefaultMonitor(string dev)
        {
            data.DefaultMonitor = dev;
            Save();
            UpdateMonitorButton();
            RefreshList();
            stMsg.Text = "Remote Desktop windows will open on: " + Monitors.Describe(dev);
        }

        void UpdateMonitorButton()
        {
            int n = Monitors.Number(data.DefaultMonitor);
            monitorButton.Text = n > 0 ? "Monitor " + n : "Monitor: auto";
            monitorButton.ToolTipText = "Monitor where Remote Desktop opens by default (servers can override)\nNow: " + Monitors.Describe(data.DefaultMonitor);
        }

        bool Launch(ServerEntry s)
        {
            try
            {
                var proc = Rdp.Connect(s);
                stMsg.Text = "Started: " + Rdp.Preview(s);
                VerifyMonitor(proc, s);
                return true;
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Could not start mstsc.exe:\n" + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
        }

        void QuickConnect()
        {
            string h; int p;
            if (!Rdp.ParseAddress(quickBox.Text, out h, out p))
            {
                stMsg.Text = "Enter a host name, IP or host:port in Quick connect.";
                quickBox.Focus();
                return;
            }
            var existing = data.Servers.FirstOrDefault(x => string.Equals(x.Host, h, StringComparison.OrdinalIgnoreCase) && x.Port == p);
            var s = existing != null ? data.Effective(existing) : data.Effective(new ServerEntry { Host = h, Port = p });
            s.Admin = quickAdmin.Checked;
            if (Launch(s) && existing != null) { existing.LastConnected = DateTime.Now; Save(); RefreshList(); }
        }

        void CopyCommand()
        {
            var sel = Selected();
            if (sel.Count == 0) return;
            Clipboard.SetText(string.Join(Environment.NewLine, sel.Select(s => Rdp.Preview(s)).ToArray()));
            stMsg.Text = "Command line copied to clipboard.";
        }

        void ForgetPassword()
        {
            var sel = Selected();
            int n = 0;
            foreach (var s in sel) if (Creds.Delete(s.Host)) n++;
            stMsg.Text = n + " saved password(s) removed from Credential Manager.";
            UpdateDetails();
        }

        // ---------------- port probing
        void ProbeAll() { ProbeList(data.Servers.ToList()); }
        void ProbeSelected() { ProbeList(Selected()); }
        void ProbeVisible() { var l = new List<ServerEntry>(); foreach (ListViewItem i in list.Items) l.Add((ServerEntry)i.Tag); ProbeList(l); }

        void ProbeList(List<ServerEntry> items)
        {
            if (items.Count == 0) return;
            foreach (var s in items) probe[s.Id] = -2;
            RefreshList();
            stMsg.Text = "Testing RDP port on " + items.Count + " server(s)...";
            int left = items.Count;
            foreach (var s0 in items)
            {
                var s = s0;
                ThreadPool.QueueUserWorkItem(delegate
                {
                    int ms = Rdp.Probe(s.Host, s.Port <= 0 ? 3389 : s.Port, 2500);
                    try
                    {
                        BeginInvoke(new Action(() =>
                        {
                            probe[s.Id] = ms;
                            UpdateRow(s);
                            if (Interlocked.Decrement(ref left) == 0)
                                stMsg.Text = "Port test done: " + items.Count(x => ProbeVal(x) >= 0) + " reachable, " + items.Count(x => ProbeVal(x) == -1) + " not responding.";
                        }));
                    }
                    catch (InvalidOperationException) { }
                });
            }
        }

        void UpdateRow(ServerEntry s)
        {
            foreach (ListViewItem it in list.Items)
            {
                if (it.Tag != s) continue;
                it.SubItems[6].Text = ProbeText(s);
                int p = ProbeVal(s);
                it.SubItems[6].ForeColor = p == -1 ? Color.Firebrick : p >= 0 ? Color.ForestGreen : SystemColors.WindowText;
                it.ImageKey = ProbeKey(s);
            }
        }

        // ---------------- import / export
        void ExportFile()
        {
            using (var d = new SaveFileDialog { Filter = "RemoteAdmin list (*.xml)|*.xml", FileName = "RemoteAdmin-export.xml" })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                try { Storage.Save(data, d.FileName); stMsg.Text = "Exported " + data.Servers.Count + " server(s)."; }
                catch (Exception ex) { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error); }
            }
        }

        void ImportFile()
        {
            using (var d = new OpenFileDialog { Filter = "RemoteAdmin list (*.xml)|*.xml" })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    var other = Storage.Load(d.FileName);
                    int added = 0;
                    foreach (var g in other.Groups) if (!data.Groups.Contains(g, StringComparer.OrdinalIgnoreCase)) data.Groups.Add(g);
                    foreach (var s in other.Servers)
                    {
                        if (data.Servers.Any(x => x.Id == s.Id || (string.Equals(x.Host, s.Host, StringComparison.OrdinalIgnoreCase) && x.Port == s.Port && x.User == s.User))) continue;
                        data.Servers.Add(s); added++;
                    }
                    Save(); RefreshTree(ALL);
                    stMsg.Text = "Imported " + added + " new server(s).";
                }
                catch (Exception ex) { MessageBox.Show(this, "Import failed: " + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error); }
            }
        }

        void ImportRdcman()
        {
            var known = RdgImport.KnownFiles();
            using (var d = new OpenFileDialog { Filter = "RDCMan files (*.rdg)|*.rdg", Multiselect = true, Title = "Import from RDCMan" })
            {
                if (known.Count > 0)
                {
                    d.InitialDirectory = Path.GetDirectoryName(known[0]);
                    d.FileName = Path.GetFileName(known[0]);
                }
                else d.InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                if (d.ShowDialog(this) != DialogResult.OK) return;
                int added = 0, skipped = 0;
                foreach (var f in d.FileNames)
                {
                    try
                    {
                        var groups = new List<string>();
                        foreach (var s in RdgImport.Parse(f, groups))
                        {
                            if (data.Servers.Any(x => string.Equals(x.Host, s.Host, StringComparison.OrdinalIgnoreCase) && x.Port == s.Port)) { skipped++; continue; }
                            data.Servers.Add(s); added++;
                        }
                        foreach (var g in groups) if (!data.Groups.Contains(g, StringComparer.OrdinalIgnoreCase)) data.Groups.Add(g);
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show(this, "Could not read " + f + ":\n" + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                }
                Save(); RefreshTree(ALL);
                stMsg.Text = "RDCMan import: " + added + " added, " + skipped + " already in the list.";
                if (added > 0) ProbeAll();
            }
        }

        void ImportRdp()
        {
            using (var d = new OpenFileDialog { Filter = "Remote Desktop files (*.rdp)|*.rdp", Multiselect = true })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                int added = 0;
                foreach (var f in d.FileNames)
                {
                    try
                    {
                        var s = new ServerEntry { Name = Path.GetFileNameWithoutExtension(f), Admin = false };
                        foreach (var line in File.ReadAllLines(f))
                        {
                            var parts = line.Split(new[] { ':' }, 3);
                            if (parts.Length < 3) continue;
                            string k = parts[0].Trim().ToLowerInvariant(), v = parts[2].Trim();
                            if (k == "full address") { string h; int p; if (Rdp.ParseAddress(v, out h, out p)) { s.Host = h; s.Port = p; } }
                            else if (k == "username") s.User = v;
                            else if (k == "administrative session") s.Admin = v == "1";
                            else if (k == "screen mode id") s.FullScreen = v == "2";
                            else if (k == "use multimon") s.MultiMon = v == "1";
                        }
                        if (s.Host.Length == 0) continue;
                        string g = CurrentGroup(); if (g != ALL && g != UNGROUPED) s.Group = g;
                        data.Servers.Add(s); added++;
                    }
                    catch { }
                }
                Save(); RefreshTree(CurrentGroup());
                stMsg.Text = "Imported " + added + " server(s) from .rdp files.";
            }
        }

        // ---------------- misc
        string Prompt(string title, string label, string value)
        {
            using (var f = new Form())
            {
                f.AutoScaleDimensions = new SizeF(96F, 96F); f.AutoScaleMode = AutoScaleMode.Dpi;
                f.Text = title; f.Font = Font; f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.MinimizeBox = f.MaximizeBox = false; f.ShowInTaskbar = false; f.StartPosition = FormStartPosition.CenterParent;
                f.ClientSize = new Size(320, 100);
                var l = new Label { Text = label, AutoSize = true, Location = new Point(12, 12) };
                var t = new TextBox { Text = value, Location = new Point(12, 32), Width = 296 };
                var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Location = new Point(146, 66), Size = new Size(78, 26) };
                var cn = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Location = new Point(230, 66), Size = new Size(78, 26) };
                f.Controls.AddRange(new Control[] { l, t, ok, cn });
                f.AcceptButton = ok; f.CancelButton = cn;
                return f.ShowDialog(this) == DialogResult.OK ? t.Text.Trim() : null;
            }
        }

        void About()
        {
            MessageBox.Show(this,
                "RemoteAdmin v1.0\nPortable Remote Desktop connection manager.\n\n" +
                "Launches the built-in Windows client:  mstsc /admin /v:host\n\n" +
                "Keys:\n  Enter\tconnect\n  Ctrl+Enter\tconnect with /admin\n  Shift+Enter\tconnect normal session\n  Ctrl+N\tadd server\n  F2\tproperties\n  F5\ttest RDP port\n  Ctrl+F\tfilter\n\n" +
                "Data file:\n" + Storage.FilePath,
                "About RemoteAdmin", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == (Keys.Control | Keys.Enter) && !quickBox.Focused) { ConnectSelected(true); return true; }
            if (keyData == (Keys.Shift | Keys.Enter) && !quickBox.Focused) { ConnectSelected(false); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }
    }

    static class Program
    {
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main()
        {
            try { if (Environment.OSVersion.Version.Major >= 6) SetProcessDPIAware(); } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }
}
