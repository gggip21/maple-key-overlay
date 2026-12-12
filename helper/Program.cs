// Maple Key Overlay - helper (C# 5 / .NET Framework 4.x, csc 로 바로 컴파일 가능)
//
// 역할(작게 유지):
//   1) Raw Input(RIDEV_INPUTSINK)으로 키 누름/뗌 이벤트만 읽는다. 훅/주입/키 전송 없음.
//   2) (선택) 포그라운드 창이 지정한 게임 창일 때만 이벤트를 내보낸다.
//   3) 127.0.0.1 로컬 서버로 오버레이(/overlay)와 제어 웹앱(/)을 서빙하고, WebSocket(/ws)으로 키 이벤트를 전달한다.
// 입력은 이 PC 밖으로 나가지 않는다. 외부 사이트가 로컬 서버를 읽지 못하도록 Host/Origin 을 검사한다.
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace MapleKeyOverlay
{
    static class Program
    {
        public static string[] Args = new string[0];
        public static string UpdatedTo;
        [STAThread]
        static void Main(string[] args)
        {
            int port = 8765;
            bool openUi = true;
            string dataOverride = null;
            int waitPid = 0;
            Args = args;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--port" && i + 1 < args.Length) int.TryParse(args[i + 1], out port);
                if (args[i] == "--no-open") openUi = false;
                if (args[i] == "--data" && i + 1 < args.Length) dataOverride = args[i + 1];
                if (args[i] == "--wait-pid" && i + 1 < args.Length) int.TryParse(args[i + 1], out waitPid);
                if (args[i] == "--updated" && i + 1 < args.Length && Regex.IsMatch(args[i + 1], @"^[A-Za-z0-9.\-]{1,30}$")) UpdatedTo = args[i + 1];
            }
            // 업데이트 직후 재시작된 경우: 이전 프로세스가 끝날 때까지 잠깐 기다린다
            if (waitPid > 0) { try { Process.GetProcessById(waitPid).WaitForExit(15000); } catch { } }
            try { string old = Application.ExecutablePath + ".old"; if (File.Exists(old)) File.Delete(old); } catch { }
            bool created;
            // 포트별로 1개만 실행 (다른 포트의 테스트 인스턴스는 허용)
            using (var mutex = new Mutex(true, "Local\\MapleKeyOverlaySingleton_" + port, out created))
            {
                if (!created)
                {
                    // 이미 실행 중이면 새로 띄우지 않고 제어판만 다시 열어 준다
                    if (openUi) { try { Process.Start("http://127.0.0.1:" + port + "/"); } catch { } }
                    return;
                }
                Application.EnableVisualStyles();
                var app = new TrayApp(port, openUi, dataOverride);
                if (!app.Start()) return;
                Application.Run(app);
            }
        }
    }

    // ------------------------------------------------------------------ 자동 업데이트
    // GitHub Release 에서 새 버전을 확인하고, 압축 파일의 SHA256 을 SHA256SUMS.txt 와 대조한 뒤에만 교체한다.
    // 보내는 정보는 없다(공개 API 를 읽기만 함). Version / Repo 는 릴리스 빌드(GitHub Actions)에서 채워진다.
    // 내려받은 파일은 디스크에 임시로 두지 않고 메모리에만 보관하다가 적용한다 (관리자 권한 실행 파일이므로).
    class Updater
    {
        public const string Current = "0.0.0-dev";
        public const string Repo = "";

        public volatile string Status = "";
        public volatile string Latest = "";
        public event Action Changed;
        readonly JavaScriptSerializer ser = new JavaScriptSerializer();
        readonly object gate = new object();
        bool busy;
        byte[] pending; string pendingVer = "";
        public bool Enabled { get { return Repo.Length > 0; } }
        public bool HasPending { get { lock (gate) { return pending != null; } } }
        public string PendingVersion { get { lock (gate) { return pendingVer; } } }
        public string ReleasesUrl { get { return Repo.Length > 0 ? "https://github.com/" + Repo + "/releases/latest" : ""; } }

        void Set(string status) { Status = status; var h = Changed; if (h != null) h(); }

        static Version ParseVer(string s)
        {
            if (s == null) return null;
            var m = Regex.Match(s.Trim(), @"^v?(\d+)\.(\d+)\.(\d+)(?:-.*)?$");
            if (!m.Success) return null;
            return new Version(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value));
        }

        byte[] Get(string url, int max)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "MapleKeyOverlay-updater"; req.Timeout = 20000; req.ReadWriteTimeout = 30000;
            req.Accept = "application/vnd.github+json, application/octet-stream, */*";
            using (var res = (HttpWebResponse)req.GetResponse())
            using (var s = res.GetResponseStream())
            using (var ms = new MemoryStream())
            {
                var buf = new byte[65536]; int n;
                while ((n = s.Read(buf, 0, buf.Length)) > 0)
                {
                    ms.Write(buf, 0, n);
                    if (ms.Length > max) throw new InvalidDataException("too large");
                }
                return ms.ToArray();
            }
        }

        // download=true 면 새 버전을 내려받아 검증까지 해 둔다. false 면 있는지만 확인.
        public void Check(bool download)
        {
            lock (gate) { if (busy) return; busy = true; }
            try
            {
                if (!Enabled) { Set("업데이트 서버가 아직 설정되지 않았습니다."); return; }
                Set("확인 중...");
                ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;   // TLS 1.2
                var d = ser.DeserializeObject(Encoding.UTF8.GetString(Get("https://api.github.com/repos/" + Repo + "/releases/latest", 1 << 20))) as Dictionary<string, object>;
                string tag = d != null && d.ContainsKey("tag_name") ? d["tag_name"] as string : null;
                Version nv = ParseVer(tag), cur = ParseVer(Current);
                if (nv == null || cur == null) { Set("버전 정보를 확인하지 못했습니다."); return; }
                Latest = tag;
                if (nv <= cur) { Set("최신 버전입니다. (" + Current + ")"); return; }
                if (!download) { Set("새 버전 " + tag + " 이 있습니다. 다운로드 페이지에서 받을 수 있습니다."); return; }
                lock (gate) { if (pending != null && pendingVer == tag) { Set("새 버전 " + tag + " 준비 완료. 오버레이를 끄면 자동으로 적용됩니다."); return; } }

                string zipName = "MapleKeyOverlay-" + tag + ".zip", zipUrl = null, sumUrl = null;
                string prefix = "https://github.com/" + Repo + "/releases/download/";
                var assets = d.ContainsKey("assets") ? d["assets"] as System.Collections.IEnumerable : null;
                if (assets != null)
                    foreach (object a in assets)
                    {
                        var ad = a as Dictionary<string, object>; if (ad == null) continue;
                        string name = ad.ContainsKey("name") ? ad["name"] as string : null, url = ad.ContainsKey("browser_download_url") ? ad["browser_download_url"] as string : null;
                        if (name == null || url == null || !url.StartsWith(prefix, StringComparison.Ordinal)) continue;
                        if (name == zipName) zipUrl = url; else if (name == "SHA256SUMS.txt") sumUrl = url;
                    }
                if (zipUrl == null || sumUrl == null) { Set("릴리스에 업데이트 파일이 없습니다."); return; }

                Set("새 버전 " + tag + " 내려받는 중...");
                string want = null;
                foreach (string line in Encoding.UTF8.GetString(Get(sumUrl, 1 << 16)).Split('\n'))
                {
                    var parts = line.Trim().Split(new[] { ' ', '*' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 2 && parts[1] == zipName) want = parts[0].ToLowerInvariant();
                }
                if (want == null || !Regex.IsMatch(want, "^[0-9a-f]{64}$")) { Set("검증 값(SHA256)을 찾지 못해 업데이트하지 않았습니다."); return; }
                byte[] zip = Get(zipUrl, 60 << 20);
                string got;
                using (var sha = System.Security.Cryptography.SHA256.Create()) got = BitConverter.ToString(sha.ComputeHash(zip)).Replace("-", "").ToLowerInvariant();
                if (got != want) { Set("검증에 실패해 업데이트하지 않았습니다. (SHA256 불일치)"); return; }
                if (ReadPackage(zip) == null) { Set("업데이트 파일 구성이 올바르지 않아 적용하지 않았습니다."); return; }
                lock (gate) { pending = zip; pendingVer = tag; }
                Set("새 버전 " + tag + " 준비 완료. 오버레이를 끄면 자동으로 적용됩니다.");
            }
            catch (Exception ex) { Set("업데이트를 확인하지 못했습니다. (" + ex.GetType().Name + ")"); }
            finally { lock (gate) { busy = false; } }
        }

        // 압축 파일에서 필요한 파일만 꺼낸다. 허용 목록 밖의 경로는 무시한다. (exe + web 폴더의 단순 파일명)
        static Dictionary<string, byte[]> ReadPackage(byte[] zip)
        {
            var files = new Dictionary<string, byte[]>();
            long total = 0;
            using (var ms = new MemoryStream(zip))
            using (var za = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Read))
                foreach (var e in za.Entries)
                {
                    string n = e.FullName.Replace('\\', '/');
                    if (n.StartsWith("MapleKeyOverlay/", StringComparison.Ordinal)) n = n.Substring(16);
                    if (n != "MapleKeyOverlay.exe" && !Regex.IsMatch(n, @"^web/[A-Za-z0-9._-]+$")) continue;
                    if (e.Length > 30 << 20 || (total += e.Length) > 60 << 20) return null;
                    using (var s = e.Open()) using (var o = new MemoryStream()) { s.CopyTo(o); files[n] = o.ToArray(); }
                }
            if (!files.ContainsKey("MapleKeyOverlay.exe") || !files.ContainsKey("web/control.html") || !files.ContainsKey("web/overlay.html")) return null;
            byte[] exe = files["MapleKeyOverlay.exe"];
            if (exe.Length < 1024 || exe[0] != 'M' || exe[1] != 'Z') return null;
            return files;
        }

        // 준비된 새 버전으로 파일을 교체한다. 실행 중인 exe 는 이름을 바꿀 수 있으므로 .old 로 옮기고 새 exe 를 놓는다.
        public bool Apply(string exePath, string baseDir)
        {
            byte[] zip; lock (gate) { zip = pending; }
            if (zip == null) return false;
            var files = ReadPackage(zip);
            if (files == null) return false;
            try
            {
                string webDir = Path.Combine(baseDir, "web");
                Directory.CreateDirectory(webDir);
                foreach (var kv in files)
                {
                    if (!kv.Key.StartsWith("web/", StringComparison.Ordinal)) continue;
                    string dest = Path.Combine(webDir, kv.Key.Substring(4)), tmp = dest + ".new";
                    File.WriteAllBytes(tmp, kv.Value);
                    File.Copy(tmp, dest, true); File.Delete(tmp);
                }
                string old = exePath + ".old";
                try { if (File.Exists(old)) File.Delete(old); } catch { }
                File.Move(exePath, old);
                try { File.WriteAllBytes(exePath, files["MapleKeyOverlay.exe"]); }
                catch { try { if (File.Exists(exePath)) File.Delete(exePath); File.Move(old, exePath); } catch { } return false; }
                return true;
            }
            catch { return false; }
        }
    }

    // ------------------------------------------------------------------ 상태
    class AppState
    {
        public bool Enabled = true;
        public bool AutoUpdate = true;
        public bool Gate = true;
        public List<string> Matchers = new List<string> { "win:MapleStoryClass|MapleStory.exe" };
        public string ActivePreset = "";
        public Dictionary<string, object> Style = new Dictionary<string, object>();
    }

    // ------------------------------------------------------------------ 키 이름
    static class KeyNames
    {
        static readonly Dictionary<int, string> normal = new Dictionary<int, string>();
        static readonly Dictionary<int, string> ext = new Dictionary<int, string>();

        static KeyNames()
        {
            string[] r1 = { "1", "2", "3", "4", "5", "6", "7", "8", "9", "0" };
            for (int i = 0; i < r1.Length; i++) normal[0x02 + i] = r1[i];
            string q = "QWERTYUIOP"; for (int i = 0; i < q.Length; i++) normal[0x10 + i] = q[i].ToString();
            string a = "ASDFGHJKL"; for (int i = 0; i < a.Length; i++) normal[0x1E + i] = a[i].ToString();
            string z = "ZXCVBNM"; for (int i = 0; i < z.Length; i++) normal[0x2C + i] = z[i].ToString();
            for (int i = 0; i < 10; i++) normal[0x3B + i] = "F" + (i + 1);
            normal[0x57] = "F11"; normal[0x58] = "F12";
            normal[0x01] = "Esc"; normal[0x0C] = "-"; normal[0x0D] = "="; normal[0x0E] = "Backspace"; normal[0x0F] = "Tab";
            normal[0x1A] = "["; normal[0x1B] = "]"; normal[0x1C] = "Enter"; normal[0x1D] = "CtrlL";
            normal[0x27] = ";"; normal[0x28] = "'"; normal[0x29] = "`"; normal[0x2A] = "ShiftL"; normal[0x2B] = "\\";
            normal[0x33] = ","; normal[0x34] = "."; normal[0x35] = "/"; normal[0x36] = "ShiftR";
            normal[0x37] = "Num*"; normal[0x38] = "AltL"; normal[0x39] = "Space"; normal[0x3A] = "Caps";
            normal[0x45] = "NumLock"; normal[0x46] = "ScrLk";
            normal[0x47] = "Num7"; normal[0x48] = "Num8"; normal[0x49] = "Num9"; normal[0x4A] = "Num-";
            normal[0x4B] = "Num4"; normal[0x4C] = "Num5"; normal[0x4D] = "Num6"; normal[0x4E] = "Num+";
            normal[0x4F] = "Num1"; normal[0x50] = "Num2"; normal[0x51] = "Num3"; normal[0x52] = "Num0"; normal[0x53] = "Num.";
            normal[0x56] = "IntlBackslash";

            ext[0x1C] = "NumEnter"; ext[0x1D] = "CtrlR"; ext[0x35] = "Num/"; ext[0x37] = "PrtSc"; ext[0x38] = "AltR";
            ext[0x47] = "Home"; ext[0x48] = "Up"; ext[0x49] = "PgUp"; ext[0x4B] = "Left"; ext[0x4D] = "Right";
            ext[0x4F] = "End"; ext[0x50] = "Down"; ext[0x51] = "PgDn"; ext[0x52] = "Ins"; ext[0x53] = "Del";
            ext[0x5B] = "WinL"; ext[0x5C] = "WinR"; ext[0x5D] = "Menu";
        }

        public static string Get(ushort make, ushort flags, ushort vkey)
        {
            if (vkey == 0xFF) return null;
            bool e0 = (flags & 2) != 0;
            if (vkey == 0x13) return "Pause";
            if (vkey == 0x15) return "Hangul";
            if (vkey == 0x19) return "Hanja";
            if (e0 && (make == 0x2A || make == 0x36)) return null; // NumLock 때문에 끼어드는 가짜 Shift
            string n;
            if (e0) { if (ext.TryGetValue(make, out n)) return n; return null; }
            if (normal.TryGetValue(make, out n)) return n;
            return null;
        }
    }

    // ------------------------------------------------------------------ Raw Input (숨은 메시지 전용 창)
    class RawInputWindow : NativeWindow
    {
        const int WM_INPUT = 0x00FF;
        const uint RID_INPUT = 0x10000003;
        const uint RIDEV_INPUTSINK = 0x00000100;
        const int HWND_MESSAGE = -3;

        [StructLayout(LayoutKind.Sequential)]
        struct RAWINPUTDEVICE { public ushort usUsagePage; public ushort usUsage; public uint dwFlags; public IntPtr hwndTarget; }
        [StructLayout(LayoutKind.Sequential)]
        struct RAWINPUTHEADER { public uint dwType; public uint dwSize; public IntPtr hDevice; public IntPtr wParam; }
        [StructLayout(LayoutKind.Sequential)]
        struct RAWKEYBOARD { public ushort MakeCode; public ushort Flags; public ushort Reserved; public ushort VKey; public uint Message; public uint ExtraInformation; }

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] devs, uint num, uint size);
        [DllImport("user32.dll")]
        static extern uint GetRawInputData(IntPtr hRaw, uint cmd, IntPtr data, ref uint size, uint headerSize);

        // (키 이름, 눌림 여부, 주입된 입력 여부). hDevice 가 0 이면 SendInput 등으로 만들어 낸 입력(PowerToys 리매핑 등)이다.
        public event Action<string, bool, bool> KeyEvent;
        readonly int headerSize = Marshal.SizeOf(typeof(RAWINPUTHEADER));

        public bool Init()
        {
            var cp = new CreateParams();
            cp.Parent = new IntPtr(HWND_MESSAGE);
            CreateHandle(cp);
            var d = new RAWINPUTDEVICE[1];
            d[0].usUsagePage = 1; d[0].usUsage = 6; d[0].dwFlags = RIDEV_INPUTSINK; d[0].hwndTarget = Handle;
            return RegisterRawInputDevices(d, 1, (uint)Marshal.SizeOf(typeof(RAWINPUTDEVICE)));
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_INPUT)
            {
                try { Handle_Input(m.LParam); } catch { }
            }
            base.WndProc(ref m);
        }

        void Handle_Input(IntPtr hRaw)
        {
            uint size = 0;
            GetRawInputData(hRaw, RID_INPUT, IntPtr.Zero, ref size, (uint)headerSize);
            if (size == 0 || size > 1024) return;
            IntPtr buf = Marshal.AllocHGlobal((int)size);
            try
            {
                if (GetRawInputData(hRaw, RID_INPUT, buf, ref size, (uint)headerSize) != size) return;
                var header = (RAWINPUTHEADER)Marshal.PtrToStructure(buf, typeof(RAWINPUTHEADER));
                if (header.dwType != 1) return; // 키보드만
                var kb = (RAWKEYBOARD)Marshal.PtrToStructure(IntPtr.Add(buf, headerSize), typeof(RAWKEYBOARD));
                string name = KeyNames.Get(kb.MakeCode, kb.Flags, kb.VKey);
                if (name == null) return;
                bool down = (kb.Flags & 1) == 0; // RI_KEY_BREAK = 1
                bool injected = header.hDevice == IntPtr.Zero;
                var h = KeyEvent; if (h != null) h(name, down, injected);
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
    }

    // ------------------------------------------------------------------ 창 정보 (읽기 전용)
    // 다른 프로세스의 핸들을 열지 않는다. exe 이름은 CreateToolhelp32Snapshot 의 프로세스 목록(PID→이름)에서만 가져온다.
    static class Fg
    {
        delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int idx);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder sb, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int val, int size);
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")] static extern bool Process32First(IntPtr snap, ref PROCESSENTRY32 pe);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")] static extern bool Process32Next(IntPtr snap, ref PROCESSENTRY32 pe);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct PROCESSENTRY32
        {
            public uint dwSize; public uint cntUsage; public uint th32ProcessID; public IntPtr th32DefaultHeapID; public uint th32ModuleID;
            public uint cntThreads; public uint th32ParentProcessID; public int pcPriClassBase; public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
        }

        static readonly uint OwnPid = (uint)Process.GetCurrentProcess().Id;

        public static string ClassName(IntPtr h) { var sb = new StringBuilder(256); GetClassName(h, sb, 256); return sb.ToString(); }
        public static string Title(IntPtr h) { var sb = new StringBuilder(512); GetWindowText(h, sb, 512); return sb.ToString(); }
        public static IntPtr Window() { return GetForegroundWindow(); }
        public static uint Pid(IntPtr h) { uint pid; GetWindowThreadProcessId(h, out pid); return pid; }
        public static bool IsOwn(IntPtr h) { return Pid(h) == OwnPid; }

        // PID -> exe 이름 (프로세스 핸들을 열지 않고 시스템 스냅샷에서 읽음)
        public static Dictionary<uint, string> ProcessNames()
        {
            var map = new Dictionary<uint, string>();
            IntPtr snap = CreateToolhelp32Snapshot(2 /* TH32CS_SNAPPROCESS */, 0);
            if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return map;
            try
            {
                var pe = new PROCESSENTRY32(); pe.dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32));
                if (Process32First(snap, ref pe))
                    do { map[pe.th32ProcessID] = pe.szExeFile; } while (Process32Next(snap, ref pe));
            }
            finally { CloseHandle(snap); }
            return map;
        }

        public static string Exe(IntPtr h)
        {
            uint pid = Pid(h); if (pid == 0) return "";
            string n; return ProcessNames().TryGetValue(pid, out n) ? n : "";
        }

        public class WinInfo { public string Cls, Exe, Title; }

        // 보이는 일반 창 목록 (제목 없는 창, 도구 창, 숨겨진 UWP 창, 이 프로그램 자신의 창은 제외)
        public static List<WinInfo> List()
        {
            var names = ProcessNames();
            var res = new List<WinInfo>(); var seen = new HashSet<string>();
            EnumWindows(delegate (IntPtr h, IntPtr l)
            {
                if (!IsWindowVisible(h)) return true;
                if ((GetWindowLong(h, -20) & 0x80) != 0) return true;          // WS_EX_TOOLWINDOW
                int cloaked; if (DwmGetWindowAttribute(h, 13, out cloaked, 4) == 0 && cloaked != 0) return true;
                string title = Title(h); if (title.Trim().Length == 0) return true;
                uint pid = Pid(h); if (pid == OwnPid) return true;
                string exe; if (!names.TryGetValue(pid, out exe)) exe = "";
                var w = new WinInfo { Cls = ClassName(h), Exe = exe, Title = title };
                if (seen.Add(w.Cls + "|" + w.Exe + "|" + w.Title)) res.Add(w);
                return true;
            }, IntPtr.Zero);
            res.Sort(delegate (WinInfo a, WinInfo b) { int c = string.Compare(a.Exe, b.Exe, StringComparison.OrdinalIgnoreCase); return c != 0 ? c : string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase); });
            return res;
        }
    }

    // ------------------------------------------------------------------ WebSocket 허브
    class WsClient
    {
        public WebSocket Socket;
        public BlockingCollection<string> Queue = new BlockingCollection<string>(new ConcurrentQueue<string>(), 2000);
    }

    // ------------------------------------------------------------------ 메인 (트레이 앱)
    class TrayApp : ApplicationContext
    {
        readonly int port;
        readonly bool openUi;
        readonly string webDir;
        readonly string dataDir;
        readonly string presetDir;
        readonly string stateFile;
        readonly JavaScriptSerializer ser = new JavaScriptSerializer();
        readonly object stateLock = new object();
        AppState state = new AppState();
        HttpListener listener;
        NotifyIcon tray;
        ToolStripMenuItem miEnabled;
        RawInputWindow raw;
        readonly List<WsClient> clients = new List<WsClient>();
        readonly HashSet<string> downKeys = new HashSet<string>();
        readonly HashSet<string> emitted = new HashSet<string>();
        System.Windows.Forms.Timer focusTimer, updTimer;
        bool gameFocused;
        readonly Updater updater = new Updater();
        long lastKeyTick = Environment.TickCount;
        int updTicks;
        volatile bool applyNow;
        readonly Regex presetIdRe = new Regex("^[a-z0-9][a-z0-9_-]{0,39}$");

        public TrayApp(int port, bool openUi, string dataOverride)
        {
            this.port = port; this.openUi = openUi;
            ser.MaxJsonLength = int.MaxValue;
            webDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "web");
            dataDir = !string.IsNullOrEmpty(dataOverride) ? dataOverride
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MapleKeyOverlay");
            presetDir = Path.Combine(dataDir, "presets");
            stateFile = Path.Combine(dataDir, "state.json");
        }

        string Url { get { return "http://127.0.0.1:" + port + "/"; } }

        public bool Start()
        {
            Directory.CreateDirectory(presetDir);
            LoadState();

            raw = new RawInputWindow();
            if (!raw.Init())
            {
                MessageBox.Show("Raw Input 장치 등록에 실패했습니다.", "Maple Key Overlay");
                return false;
            }
            raw.KeyEvent += OnKey;

            listener = new HttpListener();
            listener.Prefixes.Add(Url);
            try { listener.Start(); }
            catch (Exception ex)
            {
                MessageBox.Show("로컬 서버를 시작할 수 없습니다 (포트 " + port + " 사용 중?).\n" + ex.Message + "\n\n--port 번호 로 다른 포트를 지정할 수 있습니다.", "Maple Key Overlay");
                return false;
            }
            var t = new Thread(AcceptLoop); t.IsBackground = true; t.Start();

            miEnabled = new ToolStripMenuItem("오버레이 켜기/끄기"); miEnabled.CheckOnClick = false;
            miEnabled.Click += delegate { lock (stateLock) { state.Enabled = !state.Enabled; } SaveState(); BroadcastState(); RefreshTray(); };
            var miOpen = new ToolStripMenuItem("제어판 열기"); miOpen.Click += delegate { OpenUi(); };
            var miCopy = new ToolStripMenuItem("OBS 오버레이 주소 복사"); miCopy.Click += delegate { Clipboard.SetText(Url + "overlay"); };
            var miQuit = new ToolStripMenuItem("종료"); miQuit.Click += delegate { ExitThread(); };
            var menu = new ContextMenuStrip();
            menu.Items.Add(miOpen); menu.Items.Add(miEnabled); menu.Items.Add(miCopy); menu.Items.Add(new ToolStripSeparator()); menu.Items.Add(miQuit);
            tray = new NotifyIcon();
            try { tray.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application; }   // exe 에 넣은 아이콘 사용
            catch { tray.Icon = SystemIcons.Application; }
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += delegate { OpenUi(); };
            tray.Visible = true;
            RefreshTray();

            focusTimer = new System.Windows.Forms.Timer(); focusTimer.Interval = 50;
            focusTimer.Tick += delegate { CheckFocus(); };
            focusTimer.Start();

            // 자동 업데이트: 시작 20초 뒤 확인, 이후 6시간마다. 적용은 오버레이가 꺼져 있을 때(방송 중 끊김 방지).
            updater.Changed += delegate { try { BroadcastState(); } catch { } };
            updTimer = new System.Windows.Forms.Timer(); updTimer.Interval = 10000;
            updTimer.Tick += delegate { UpdateTick(); };
            updTimer.Start();
            if (Program.UpdatedTo != null)
                try { tray.ShowBalloonTip(5000, "Maple Key Overlay", "새 버전(" + Program.UpdatedTo + ")으로 업데이트되었습니다.", ToolTipIcon.Info); } catch { }

            if (openUi) OpenUi();
            return true;
        }

        void OpenUi() { try { Process.Start(Url); } catch { } }

        // ---------------- 자동 업데이트
        void StartCheck()
        {
            bool auto; lock (stateLock) { auto = state.AutoUpdate; }
            ThreadPool.QueueUserWorkItem(delegate { updater.Check(auto); });
        }

        void UpdateTick()
        {
            updTicks++;
            bool auto; lock (stateLock) { auto = state.AutoUpdate; }
            if (updTicks == 2 && auto) StartCheck();                                  // 시작 20초 뒤
            else if (updTicks % 2160 == 0 && auto && !updater.HasPending) StartCheck();   // 6시간마다
            if (!auto || !updater.HasPending) return;
            bool idle; lock (stateLock) { idle = !state.Enabled; }   // 오버레이가 꺼져 있을 때만 자동 적용 (방송 중 끊김 방지)
            if (!applyNow && !idle) return;
            applyNow = false;
            string ver = updater.PendingVersion;
            if (!updater.Apply(Application.ExecutablePath, AppDomain.CurrentDomain.BaseDirectory)) { updater.Status = "업데이트 적용에 실패했습니다. 다운로드 페이지에서 직접 받아 주세요."; BroadcastState(); return; }
            // 같은 인자로 새 프로그램을 띄우고(이 프로세스가 끝날 때까지 대기) 종료한다
            var sb = new StringBuilder();
            foreach (string a in Program.Args) sb.Append('"').Append(a.Replace("\"", "\\\"")).Append("\" ");
            sb.Append("--no-open --wait-pid ").Append(Process.GetCurrentProcess().Id).Append(" --updated ").Append(ver);
            try { Process.Start(new ProcessStartInfo(Application.ExecutablePath, sb.ToString()) { UseShellExecute = false }); } catch { }
            ExitThread();
        }

        void RefreshTray()
        {
            bool en; lock (stateLock) { en = state.Enabled; }
            miEnabled.Checked = en;
            tray.Text = "Maple Key Overlay (" + (en ? "켜짐" : "꺼짐") + ") " + Url;
        }

        protected override void ExitThreadCore()
        {
            try { tray.Visible = false; tray.Dispose(); } catch { }
            try { listener.Stop(); } catch { }
            base.ExitThreadCore();
        }

        // ---------------- 상태 저장/불러오기
        void LoadState()
        {
            try
            {
                if (!File.Exists(stateFile)) return;
                var d = ser.DeserializeObject(File.ReadAllText(stateFile, Encoding.UTF8)) as Dictionary<string, object>;
                if (d == null) return;
                ApplyState(d);
            }
            catch { }
        }

        void SaveState()
        {
            try { File.WriteAllText(stateFile, ser.Serialize(StateObject(false)), Encoding.UTF8); } catch { }
        }

        void ApplyState(Dictionary<string, object> d)
        {
            lock (stateLock)
            {
                object v;
                if (d.TryGetValue("enabled", out v) && v is bool) state.Enabled = (bool)v;
                if (d.TryGetValue("gate", out v) && v is bool) state.Gate = (bool)v;
                if (d.TryGetValue("autoUpdate", out v) && v is bool) state.AutoUpdate = (bool)v;
                if (d.TryGetValue("activePreset", out v) && v is string) state.ActivePreset = (string)v;
                if (d.TryGetValue("matchers", out v) && v is IEnumerable && !(v is string))
                {
                    var list = new List<string>();
                    foreach (object o in (IEnumerable)v) { var s = o as string; if (!string.IsNullOrWhiteSpace(s) && s.Length < 200) list.Add(s.Trim()); }
                    state.Matchers = list;
                }
                if (d.TryGetValue("style", out v) && v is Dictionary<string, object>) state.Style = (Dictionary<string, object>)v;
            }
        }

        Dictionary<string, object> StateObject(bool runtime)
        {
            var o = new Dictionary<string, object>();
            lock (stateLock)
            {
                o["enabled"] = state.Enabled; o["gate"] = state.Gate; o["autoUpdate"] = state.AutoUpdate;
                o["matchers"] = state.Matchers.ToArray(); o["activePreset"] = state.ActivePreset; o["style"] = state.Style;
            }
            if (runtime)
            {
                o["gameFocused"] = gameFocused; o["port"] = port;
                var u = new Dictionary<string, object>();
                u["version"] = Updater.Current; u["configured"] = updater.Enabled; u["status"] = updater.Status;
                u["latest"] = updater.Latest; u["pending"] = updater.HasPending; u["url"] = updater.ReleasesUrl;
                o["update"] = u;
            }
            return o;
        }

        // ---------------- 키 처리
        // 맨 앞 창이 바뀔 때만 클래스명/exe 이름을 다시 확인한다 (같은 창이면 캐시 사용). 창 제목은 읽지 않는다.
        IntPtr fgHwnd; string fgCls = "", fgExe = ""; uint fgPid;
        bool MatchesGame()
        {
            List<string> m; lock (stateLock) { m = new List<string>(state.Matchers); }
            if (m.Count == 0) return false;
            IntPtr h = Fg.Window();
            if (h == IntPtr.Zero) { fgHwnd = IntPtr.Zero; return false; }
            uint pid = Fg.Pid(h);
            if (h != fgHwnd || pid != fgPid) { fgHwnd = h; fgPid = pid; fgCls = Fg.ClassName(h); fgExe = null; }
            if (Fg.IsOwn(h)) return false;                       // 이 프로그램 자신의 창은 판정에서 제외
            foreach (string rule in m)
            {
                // 저장 형식: "win:클래스명|exe이름" (exe 가 비어 있거나 옛 형식 "class:클래스명" 이면 클래스명만 비교)
                string cls, exe = "";
                if (rule.StartsWith("win:", StringComparison.OrdinalIgnoreCase)) { string r = rule.Substring(4); int i = r.IndexOf('|'); cls = i < 0 ? r : r.Substring(0, i); exe = i < 0 ? "" : r.Substring(i + 1); }
                else if (rule.StartsWith("class:", StringComparison.OrdinalIgnoreCase)) cls = rule.Substring(6);
                else continue;
                cls = cls.Trim(); exe = exe.Trim();
                if (cls.Length == 0 || !string.Equals(cls, fgCls, StringComparison.OrdinalIgnoreCase)) continue;
                if (exe.Length == 0) return true;
                if (fgExe == null) fgExe = Fg.Exe(h);
                if (string.Equals(exe, fgExe, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        bool Pass()
        {
            bool en, gate; lock (stateLock) { en = state.Enabled; gate = state.Gate; }
            if (!en) return false;
            return !gate || MatchesGame();
        }

        void OnKey(string name, bool down, bool injected)
        {
            lastKeyTick = Environment.TickCount;
            string inj = injected ? ",\"inj\":1" : "";
            if (down)
            {
                if (!downKeys.Add(name)) return; // 키 반복 무시
                if (Pass()) { emitted.Add(name); Broadcast("{\"t\":\"key\",\"k\":" + ser.Serialize(name) + ",\"d\":1" + inj + "}"); }
            }
            else
            {
                downKeys.Remove(name);
                if (emitted.Remove(name)) Broadcast("{\"t\":\"key\",\"k\":" + ser.Serialize(name) + ",\"d\":0" + inj + "}");
            }
        }

        volatile bool gateChanged;

        void CheckFocus()
        {
            bool gate; lock (stateLock) { gate = state.Gate; }
            if (gateChanged) { gateChanged = false; emitted.Clear(); Broadcast("{\"t\":\"reset\"}"); }
            if (!gate)
            {
                // '항상 표시' 모드: 포그라운드 창을 전혀 조회하지 않는다.
                if (gameFocused) { gameFocused = false; Broadcast("{\"t\":\"focus\",\"v\":false}"); }
                return;
            }
            bool f = MatchesGame();
            if (f != gameFocused)
            {
                gameFocused = f;
                if (!f) { emitted.Clear(); Broadcast("{\"t\":\"reset\"}"); }
                Broadcast("{\"t\":\"focus\",\"v\":" + (f ? "true" : "false") + "}");
            }
        }

        // ---------------- 브로드캐스트
        void Broadcast(string json)
        {
            lock (clients)
            {
                foreach (var c in clients) { c.Queue.TryAdd(json); }
            }
        }
        void BroadcastState() { Broadcast("{\"t\":\"state\",\"state\":" + ser.Serialize(StateObject(true)) + "}"); }

        // ---------------- HTTP
        void AcceptLoop()
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = listener.GetContext(); } catch { break; }
                var c = ctx;
                Task.Run(() => Handle(c));
            }
        }

        bool HostOk(HttpListenerContext ctx)
        {
            string host = ctx.Request.Headers["Host"] ?? "";
            if (host != "127.0.0.1:" + port && host != "localhost:" + port) return false; // DNS rebinding 방지
            string origin = ctx.Request.Headers["Origin"];
            if (!string.IsNullOrEmpty(origin) && origin != "http://" + host) return false; // 다른 사이트의 접근 차단
            return true;
        }

        void Send(HttpListenerContext ctx, int code, string type, byte[] body)
        {
            try
            {
                ctx.Response.StatusCode = code;
                ctx.Response.ContentType = type;
                ctx.Response.Headers["Cache-Control"] = "no-store";
                ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
                ctx.Response.ContentLength64 = body.Length;
                ctx.Response.OutputStream.Write(body, 0, body.Length);
            }
            catch { }
            try { ctx.Response.Close(); } catch { }
        }
        void SendJson(HttpListenerContext ctx, int code, object o) { Send(ctx, code, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(ser.Serialize(o))); }
        void SendText(HttpListenerContext ctx, int code, string s) { Send(ctx, code, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(s)); }

        static string Mime(string f)
        {
            switch (Path.GetExtension(f).ToLowerInvariant())
            {
                case ".html": return "text/html; charset=utf-8";
                case ".js": return "application/javascript; charset=utf-8";
                case ".css": return "text/css; charset=utf-8";
                case ".png": return "image/png";
                case ".svg": return "image/svg+xml";
                case ".json": return "application/json; charset=utf-8";
                default: return "application/octet-stream";
            }
        }

        string ReadBody(HttpListenerContext ctx, int max)
        {
            using (var ms = new MemoryStream())
            {
                var buf = new byte[8192]; int n;
                while ((n = ctx.Request.InputStream.Read(buf, 0, buf.Length)) > 0)
                {
                    ms.Write(buf, 0, n);
                    if (ms.Length > max) throw new InvalidDataException("too large");
                }
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        async void Handle(HttpListenerContext ctx)
        {
            try
            {
                if (!HostOk(ctx)) { SendText(ctx, 403, "forbidden"); return; }
                string path = ctx.Request.Url.AbsolutePath;
                string method = ctx.Request.HttpMethod;

                if (path == "/ws" && ctx.Request.IsWebSocketRequest) { await HandleWs(ctx); return; }

                if (path.StartsWith("/api/"))
                {
                    if (method != "GET" && ctx.Request.Headers["X-MKO"] == null) { SendText(ctx, 403, "missing header"); return; }
                    HandleApi(ctx, path, method);
                    return;
                }

                if (method != "GET") { SendText(ctx, 405, "method not allowed"); return; }
                string file;
                if (path == "/") file = "control.html";
                else if (path == "/overlay") file = "overlay.html";
                else file = path.TrimStart('/');
                if (!Regex.IsMatch(file, "^[A-Za-z0-9._-]+$") || file.Contains("..")) { SendText(ctx, 404, "not found"); return; }
                string full = Path.Combine(webDir, file);
                if (!File.Exists(full)) { SendText(ctx, 404, "not found"); return; }
                Send(ctx, 200, Mime(full), File.ReadAllBytes(full));
            }
            catch (InvalidDataException) { SendText(ctx, 413, "too large"); }
            catch (Exception ex) { try { SendText(ctx, 500, ex.Message); } catch { } }
        }

        void HandleApi(HttpListenerContext ctx, string path, string method)
        {
            if (path == "/api/state")
            {
                if (method == "GET") { SendJson(ctx, 200, StateObject(true)); return; }
                if (method == "POST")
                {
                    var d = ser.DeserializeObject(ReadBody(ctx, 1 << 20)) as Dictionary<string, object>;
                    if (d == null) { SendText(ctx, 400, "bad json"); return; }
                    bool gateBefore; lock (stateLock) { gateBefore = state.Gate; }
                    ApplyState(d);
                    SaveState(); RefreshTray();
                    bool gateAfter; lock (stateLock) { gateAfter = state.Gate; }
                    if (gateBefore != gateAfter) gateChanged = true;
                    BroadcastState();
                    SendJson(ctx, 200, StateObject(true));
                    return;
                }
            }
            if (path == "/api/update/check" && method == "POST") { StartCheck(); SendJson(ctx, 200, StateObject(true)); return; }
            if (path == "/api/update/apply" && method == "POST") { if (updater.HasPending) applyNow = true; SendJson(ctx, 200, StateObject(true)); return; }
            if (path == "/api/windows" && method == "GET")
            {
                // 창 목록 (제목은 화면에 보여 주기 위해서만 읽고 저장하지 않는다)
                var arr = new List<object>();
                foreach (var w in Fg.List())
                {
                    var o = new Dictionary<string, object>();
                    o["cls"] = w.Cls; o["exe"] = w.Exe; o["title"] = w.Title;
                    arr.Add(o);
                }
                SendJson(ctx, 200, arr);
                return;
            }
            if (path == "/api/presets" && method == "GET")
            {
                var list = new List<object>();
                foreach (string f in Directory.GetFiles(presetDir, "*.json"))
                {
                    try
                    {
                        var d = ser.DeserializeObject(File.ReadAllText(f, Encoding.UTF8)) as Dictionary<string, object>;
                        var item = new Dictionary<string, object>();
                        item["id"] = Path.GetFileNameWithoutExtension(f);
                        object nm; item["name"] = (d != null && d.TryGetValue("name", out nm)) ? nm : item["id"];
                        object ks; item["keys"] = (d != null && d.TryGetValue("keys", out ks) && ks is Dictionary<string, object>) ? ((Dictionary<string, object>)ks).Count : 0;
                        object gp; if (d != null && d.TryGetValue("group", out gp) && gp is string && ((string)gp).Length <= 60) item["group"] = gp;
                        object ac, aa;
                        if (d != null && d.TryGetValue("accent", out ac) && ac is string && Regex.IsMatch((string)ac, "^#[0-9a-fA-F]{6}$"))
                        {
                            item["accent"] = ac;
                            int av = 100; if (d.TryGetValue("accentA", out aa) && aa is int) av = Math.Max(0, Math.Min(100, (int)aa));
                            item["accentA"] = av;
                        }
                        list.Add(item);
                    }
                    catch { }
                }
                SendJson(ctx, 200, list);
                return;
            }
            var m = Regex.Match(path, "^/api/presets/([a-z0-9_-]+)$");
            if (m.Success)
            {
                string id = m.Groups[1].Value;
                if (!presetIdRe.IsMatch(id)) { SendText(ctx, 400, "bad id"); return; }
                string f = Path.Combine(presetDir, id + ".json");
                if (method == "GET")
                {
                    if (!File.Exists(f)) { SendText(ctx, 404, "not found"); return; }
                    Send(ctx, 200, "application/json; charset=utf-8", File.ReadAllBytes(f));
                    return;
                }
                if (method == "PUT")
                {
                    string body = ReadBody(ctx, 16 << 20);
                    var d = ser.DeserializeObject(body) as Dictionary<string, object>;
                    if (d == null) { SendText(ctx, 400, "bad json"); return; }
                    File.WriteAllText(f, body, Encoding.UTF8);
                    SendJson(ctx, 200, new Dictionary<string, object> { { "ok", true } });
                    Broadcast("{\"t\":\"presets\"}");
                    return;
                }
                if (method == "DELETE")
                {
                    if (File.Exists(f)) File.Delete(f);
                    bool wasActive; lock (stateLock) { wasActive = state.ActivePreset == id; if (wasActive) state.ActivePreset = ""; }
                    if (wasActive) { SaveState(); BroadcastState(); }
                    SendJson(ctx, 200, new Dictionary<string, object> { { "ok", true } });
                    Broadcast("{\"t\":\"presets\"}");
                    return;
                }
            }
            SendText(ctx, 404, "not found");
        }

        async Task HandleWs(HttpListenerContext ctx)
        {
            if (string.IsNullOrEmpty(ctx.Request.Headers["Origin"])) { SendText(ctx, 403, "origin required"); return; }
            HttpListenerWebSocketContext wsc;
            try { wsc = await ctx.AcceptWebSocketAsync(null); }
            catch { try { ctx.Response.Close(); } catch { } return; }
            var client = new WsClient { Socket = wsc.WebSocket };
            lock (clients) { clients.Add(client); }
            client.Queue.TryAdd("{\"t\":\"state\",\"state\":" + ser.Serialize(StateObject(true)) + "}");
            var sender = Task.Run(async delegate
            {
                try
                {
                    foreach (string msg in client.Queue.GetConsumingEnumerable())
                    {
                        if (client.Socket.State != WebSocketState.Open) break;
                        var bytes = Encoding.UTF8.GetBytes(msg);
                        await client.Socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
                    }
                }
                catch { }
            });
            try
            {
                var buf = new byte[1024];
                while (client.Socket.State == WebSocketState.Open)
                {
                    var r = await client.Socket.ReceiveAsync(new ArraySegment<byte>(buf), CancellationToken.None);
                    if (r.MessageType == WebSocketMessageType.Close) break;
                }
            }
            catch { }
            lock (clients) { clients.Remove(client); }
            client.Queue.CompleteAdding();
            try { client.Socket.Dispose(); } catch { }
        }
    }
}
