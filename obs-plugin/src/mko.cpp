// Maple Key Overlay - OBS 플러그인 (C++17, MSVC)
//
// exe 버전(helper/Program.cs)과 같은 일을 OBS 프로세스 안에서 한다.
//   1) Raw Input(RIDEV_INPUTSINK)으로 키 누름/뗌 이벤트만 읽는다. 훅/주입/키 전송 없음.
//   2) (선택) 포그라운드 창이 지정한 게임 창일 때만 이벤트를 내보낸다.
//   3) 127.0.0.1 로컬 서버로 오버레이(/overlay)와 제어 웹앱(/)을 서빙하고, WebSocket(/ws)으로 키 이벤트를 전달한다.
// libobs 를 링크하지 않는다. OBS 가 모듈을 불러올 때 필요한 내보내기 함수만 직접 정의한다.
// 입력은 이 PC 밖으로 나가지 않는다. 외부 사이트가 로컬 서버를 읽지 못하도록 Host/Origin 을 검사한다.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>
#include <tlhelp32.h>
#include <dwmapi.h>
#include <bcrypt.h>
#include <wincrypt.h>
#include <shlobj.h>

#include <algorithm>
#include <atomic>
#include <chrono>
#include <condition_variable>
#include <cstdint>
#include <deque>
#include <filesystem>
#include <fstream>
#include <map>
#include <memory>
#include <mutex>
#include <regex>
#include <set>
#include <sstream>
#include <string>
#include <thread>
#include <unordered_map>
#include <vector>

#include <nlohmann/json.hpp>

#ifndef MKO_VERSION
#define MKO_VERSION "0.0.0-dev"
#endif
#ifndef MKO_REPO
#define MKO_REPO ""
#endif

using json = nlohmann::json;
namespace fs = std::filesystem;

// ------------------------------------------------------------------ 공통
static std::atomic<bool> g_stop{false};
static int g_port = 8765;
static fs::path g_webDir, g_dataDir, g_presetDir, g_stateFile, g_logFile;
static HMODULE g_self = nullptr;
static std::mutex g_logMu;

static std::string W2U(const std::wstring& w)
{
    if (w.empty()) return std::string();
    int n = WideCharToMultiByte(CP_UTF8, 0, w.data(), (int)w.size(), nullptr, 0, nullptr, nullptr);
    std::string s(n, '\0');
    WideCharToMultiByte(CP_UTF8, 0, w.data(), (int)w.size(), &s[0], n, nullptr, nullptr);
    return s;
}

// 상태 메시지만 기록한다. 누른 키 같은 입력 내용은 절대 기록하지 않는다.
static void Log(const std::string& msg)
{
    std::string line = "[MapleKeyOverlay] " + msg + "\n";
    OutputDebugStringA(line.c_str());
    std::lock_guard<std::mutex> lk(g_logMu);
    if (g_logFile.empty()) return;
    std::ofstream f(g_logFile, std::ios::app | std::ios::binary);
    if (f) f << line;
}

static std::string ToLower(std::string s)
{
    std::transform(s.begin(), s.end(), s.begin(), [](unsigned char c) { return (char)std::tolower(c); });
    return s;
}

static bool EqualsNoCase(const std::string& a, const std::string& b) { return ToLower(a) == ToLower(b); }

static bool StartsWithNoCase(const std::string& s, const char* prefix)
{
    size_t n = std::char_traits<char>::length(prefix);
    return s.size() >= n && EqualsNoCase(s.substr(0, n), std::string(prefix));
}

static bool ReadFileAll(const fs::path& p, std::string& out, size_t maxBytes)
{
    std::ifstream f(p, std::ios::binary);
    if (!f) return false;
    std::ostringstream ss; ss << f.rdbuf();
    out = ss.str();
    return out.size() <= maxBytes;
}

static bool WriteFileAll(const fs::path& p, const std::string& data)
{
    fs::path tmp = p; tmp += ".tmp";
    {
        std::ofstream f(tmp, std::ios::binary | std::ios::trunc);
        if (!f) return false;
        f.write(data.data(), (std::streamsize)data.size());
        if (!f) return false;
    }
    std::error_code ec;
    fs::rename(tmp, p, ec);
    if (ec) { fs::remove(p, ec); fs::rename(tmp, p, ec); }
    return !ec;
}

// ------------------------------------------------------------------ 상태
struct State
{
    bool enabled = true;
    bool autoUpdate = true;
    bool gate = true;
    std::vector<std::string> matchers{ "win:MapleStoryClass|MapleStory.exe" };
    std::string activePreset;
    json style = json::object();
};

static State g_state;
static std::mutex g_stateMu;
static std::atomic<bool> g_gameFocused{false};
static std::atomic<bool> g_gateChanged{false};

static json StateObject(bool runtime)
{
    json o = json::object();
    {
        std::lock_guard<std::mutex> lk(g_stateMu);
        o["enabled"] = g_state.enabled;
        o["gate"] = g_state.gate;
        o["autoUpdate"] = g_state.autoUpdate;
        o["matchers"] = g_state.matchers;
        o["activePreset"] = g_state.activePreset;
        o["style"] = g_state.style;
    }
    if (runtime)
    {
        o["gameFocused"] = g_gameFocused.load();
        o["port"] = g_port;
        json u = json::object();
        u["version"] = std::string(MKO_VERSION) + " (OBS 플러그인)";
        u["configured"] = false;
        u["status"] = "OBS 플러그인 버전은 자동 업데이트를 하지 않습니다. 다운로드 페이지에서 새 버전을 받아 주세요.";
        u["latest"] = "";
        u["pending"] = false;
        std::string repo = MKO_REPO;
        u["url"] = repo.empty() ? std::string() : "https://github.com/" + repo + "/releases/latest";
        o["update"] = u;
    }
    return o;
}

static void SaveState()
{
    try { WriteFileAll(g_stateFile, StateObject(false).dump()); } catch (...) {}
}

static void ApplyState(const json& d)
{
    if (!d.is_object()) return;
    std::lock_guard<std::mutex> lk(g_stateMu);
    auto it = d.find("enabled");    if (it != d.end() && it->is_boolean()) g_state.enabled = it->get<bool>();
    it = d.find("gate");            if (it != d.end() && it->is_boolean()) g_state.gate = it->get<bool>();
    it = d.find("autoUpdate");      if (it != d.end() && it->is_boolean()) g_state.autoUpdate = it->get<bool>();
    it = d.find("activePreset");    if (it != d.end() && it->is_string()) g_state.activePreset = it->get<std::string>();
    it = d.find("matchers");
    if (it != d.end() && it->is_array())
    {
        std::vector<std::string> list;
        for (const auto& e : *it)
        {
            if (!e.is_string()) continue;
            std::string s = e.get<std::string>();
            size_t a = s.find_first_not_of(" \t\r\n"), b = s.find_last_not_of(" \t\r\n");
            if (a == std::string::npos) continue;
            s = s.substr(a, b - a + 1);
            if (s.size() < 200) list.push_back(s);
        }
        g_state.matchers = list;
    }
    it = d.find("style");           if (it != d.end() && it->is_object()) g_state.style = *it;
}

static void LoadState()
{
    std::string txt;
    if (!ReadFileAll(g_stateFile, txt, 4u << 20)) return;
    json d = json::parse(txt, nullptr, false);
    if (!d.is_discarded()) ApplyState(d);
}

// ------------------------------------------------------------------ 키 이름 (exe 버전과 같은 표)
static std::unordered_map<int, std::string> g_normal, g_ext;

static void InitKeyNames()
{
    const char* r1[] = { "1", "2", "3", "4", "5", "6", "7", "8", "9", "0" };
    for (int i = 0; i < 10; i++) g_normal[0x02 + i] = r1[i];
    const std::string q = "QWERTYUIOP"; for (size_t i = 0; i < q.size(); i++) g_normal[0x10 + (int)i] = std::string(1, q[i]);
    const std::string a = "ASDFGHJKL";  for (size_t i = 0; i < a.size(); i++) g_normal[0x1E + (int)i] = std::string(1, a[i]);
    const std::string z = "ZXCVBNM";    for (size_t i = 0; i < z.size(); i++) g_normal[0x2C + (int)i] = std::string(1, z[i]);
    for (int i = 0; i < 10; i++) g_normal[0x3B + i] = "F" + std::to_string(i + 1);
    g_normal[0x57] = "F11"; g_normal[0x58] = "F12";
    g_normal[0x01] = "Esc"; g_normal[0x0C] = "-"; g_normal[0x0D] = "="; g_normal[0x0E] = "Backspace"; g_normal[0x0F] = "Tab";
    g_normal[0x1A] = "["; g_normal[0x1B] = "]"; g_normal[0x1C] = "Enter"; g_normal[0x1D] = "CtrlL";
    g_normal[0x27] = ";"; g_normal[0x28] = "'"; g_normal[0x29] = "`"; g_normal[0x2A] = "ShiftL"; g_normal[0x2B] = "\\";
    g_normal[0x33] = ","; g_normal[0x34] = "."; g_normal[0x35] = "/"; g_normal[0x36] = "ShiftR";
    g_normal[0x37] = "Num*"; g_normal[0x38] = "AltL"; g_normal[0x39] = "Space"; g_normal[0x3A] = "Caps";
    g_normal[0x45] = "NumLock"; g_normal[0x46] = "ScrLk";
    g_normal[0x47] = "Num7"; g_normal[0x48] = "Num8"; g_normal[0x49] = "Num9"; g_normal[0x4A] = "Num-";
    g_normal[0x4B] = "Num4"; g_normal[0x4C] = "Num5"; g_normal[0x4D] = "Num6"; g_normal[0x4E] = "Num+";
    g_normal[0x4F] = "Num1"; g_normal[0x50] = "Num2"; g_normal[0x51] = "Num3"; g_normal[0x52] = "Num0"; g_normal[0x53] = "Num.";
    g_normal[0x56] = "IntlBackslash";

    g_ext[0x1C] = "NumEnter"; g_ext[0x1D] = "CtrlR"; g_ext[0x35] = "Num/"; g_ext[0x37] = "PrtSc"; g_ext[0x38] = "AltR";
    g_ext[0x47] = "Home"; g_ext[0x48] = "Up"; g_ext[0x49] = "PgUp"; g_ext[0x4B] = "Left"; g_ext[0x4D] = "Right";
    g_ext[0x4F] = "End"; g_ext[0x50] = "Down"; g_ext[0x51] = "PgDn"; g_ext[0x52] = "Ins"; g_ext[0x53] = "Del";
    g_ext[0x5B] = "WinL"; g_ext[0x5C] = "WinR"; g_ext[0x5D] = "Menu";
}

static bool KeyName(USHORT make, USHORT flags, USHORT vkey, std::string& out)
{
    if (vkey == 0xFF) return false;
    bool e0 = (flags & 2) != 0;
    if (vkey == 0x13) { out = "Pause"; return true; }
    if (vkey == 0x15) { out = "Hangul"; return true; }
    if (vkey == 0x19) { out = "Hanja"; return true; }
    if (e0 && (make == 0x2A || make == 0x36)) return false;   // NumLock 때문에 끼어드는 가짜 Shift
    const auto& m = e0 ? g_ext : g_normal;
    auto it = m.find((int)make);
    if (it == m.end()) return false;
    out = it->second;
    return true;
}

// ------------------------------------------------------------------ 창 정보 (읽기 전용)
// 다른 프로세스의 핸들을 열지 않는다. exe 이름은 CreateToolhelp32Snapshot 의 프로세스 목록(PID→이름)에서만 가져온다.
static std::map<DWORD, std::string> ProcessNames()
{
    std::map<DWORD, std::string> map;
    HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    if (snap == INVALID_HANDLE_VALUE) return map;
    PROCESSENTRY32W pe; pe.dwSize = sizeof(pe);
    if (Process32FirstW(snap, &pe))
        do { map[pe.th32ProcessID] = W2U(pe.szExeFile); } while (Process32NextW(snap, &pe));
    CloseHandle(snap);
    return map;
}

static std::string WinClass(HWND h)
{
    wchar_t buf[256] = {};
    int n = GetClassNameW(h, buf, 256);
    return W2U(std::wstring(buf, n > 0 ? n : 0));
}

static std::string WinTitle(HWND h)
{
    wchar_t buf[512] = {};
    int n = GetWindowTextW(h, buf, 512);
    return W2U(std::wstring(buf, n > 0 ? n : 0));
}

static DWORD WinPid(HWND h) { DWORD pid = 0; GetWindowThreadProcessId(h, &pid); return pid; }

static std::string ExeOf(HWND h)
{
    DWORD pid = WinPid(h);
    if (!pid) return "";
    auto names = ProcessNames();
    auto it = names.find(pid);
    return it == names.end() ? std::string() : it->second;
}

struct WinInfo { std::string cls, exe, title; };

// 보이는 일반 창 목록 (제목 없는 창, 도구 창, 숨겨진 UWP 창, OBS 자신의 창은 제외)
static std::vector<WinInfo> ListWindows()
{
    struct Ctx { std::map<DWORD, std::string> names; std::vector<WinInfo> res; std::set<std::string> seen; DWORD own; } c;
    c.names = ProcessNames(); c.own = GetCurrentProcessId();
    EnumWindows([](HWND h, LPARAM l) -> BOOL
    {
        Ctx* c = (Ctx*)l;
        if (!IsWindowVisible(h)) return TRUE;
        if ((GetWindowLongW(h, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0) return TRUE;
        int cloaked = 0;
        if (DwmGetWindowAttribute(h, DWMWA_CLOAKED, &cloaked, sizeof(cloaked)) == S_OK && cloaked != 0) return TRUE;
        std::string title = WinTitle(h);
        if (title.find_first_not_of(" \t\r\n") == std::string::npos) return TRUE;
        DWORD pid = WinPid(h);
        if (pid == c->own) return TRUE;
        WinInfo w; w.cls = WinClass(h); w.title = title;
        auto it = c->names.find(pid); w.exe = it == c->names.end() ? std::string() : it->second;
        if (c->seen.insert(w.cls + "|" + w.exe + "|" + w.title).second) c->res.push_back(w);
        return TRUE;
    }, (LPARAM)&c);
    std::sort(c.res.begin(), c.res.end(), [](const WinInfo& a, const WinInfo& b)
    {
        int x = _stricmp(a.exe.c_str(), b.exe.c_str());
        if (x != 0) return x < 0;
        return _stricmp(a.title.c_str(), b.title.c_str()) < 0;
    });
    return c.res;
}

// ------------------------------------------------------------------ WebSocket 허브
struct WsClient
{
    SOCKET s = INVALID_SOCKET;
    std::mutex m;
    std::condition_variable cv;
    std::deque<std::string> q;
    bool closed = false;
};

static std::mutex g_clientsMu;
static std::vector<std::shared_ptr<WsClient>> g_clients;

static void Broadcast(const std::string& msg)
{
    std::lock_guard<std::mutex> lk(g_clientsMu);
    for (auto& c : g_clients)
    {
        std::lock_guard<std::mutex> l2(c->m);
        if (c->q.size() < 2000) c->q.push_back(msg);
        c->cv.notify_one();
    }
}

static void BroadcastState() { Broadcast("{\"t\":\"state\",\"state\":" + StateObject(true).dump() + "}"); }

// ------------------------------------------------------------------ 키 처리
static std::set<std::string> g_downKeys, g_emitted;   // 입력 스레드에서만 접근

static std::mutex g_fgMu;
static HWND g_fgHwnd = nullptr; static std::string g_fgCls, g_fgExe; static bool g_fgExeKnown = false; static DWORD g_fgPid = 0;

static bool MatchesGame()
{
    std::vector<std::string> m;
    { std::lock_guard<std::mutex> lk(g_stateMu); m = g_state.matchers; }
    if (m.empty()) return false;
    HWND h = GetForegroundWindow();
    std::lock_guard<std::mutex> lk(g_fgMu);
    if (!h) { g_fgHwnd = nullptr; return false; }
    DWORD pid = WinPid(h);
    if (h != g_fgHwnd || pid != g_fgPid) { g_fgHwnd = h; g_fgPid = pid; g_fgCls = WinClass(h); g_fgExeKnown = false; g_fgExe.clear(); }
    if (pid == GetCurrentProcessId()) return false;   // OBS 자신의 창은 판정에서 제외
    for (const std::string& rule : m)
    {
        // 저장 형식: "win:클래스명|exe이름" (exe 가 비어 있거나 옛 형식 "class:클래스명" 이면 클래스명만 비교)
        std::string cls, exe;
        if (StartsWithNoCase(rule, "win:"))
        {
            std::string r = rule.substr(4); size_t i = r.find('|');
            cls = i == std::string::npos ? r : r.substr(0, i);
            exe = i == std::string::npos ? std::string() : r.substr(i + 1);
        }
        else if (StartsWithNoCase(rule, "class:")) cls = rule.substr(6);
        else continue;
        auto trim = [](std::string s) { size_t a = s.find_first_not_of(" \t"), b = s.find_last_not_of(" \t"); return a == std::string::npos ? std::string() : s.substr(a, b - a + 1); };
        cls = trim(cls); exe = trim(exe);
        if (cls.empty() || !EqualsNoCase(cls, g_fgCls)) continue;
        if (exe.empty()) return true;
        if (!g_fgExeKnown) { g_fgExe = ExeOf(h); g_fgExeKnown = true; }
        if (EqualsNoCase(exe, g_fgExe)) return true;
    }
    return false;
}

static bool Pass()
{
    bool en, gate;
    { std::lock_guard<std::mutex> lk(g_stateMu); en = g_state.enabled; gate = g_state.gate; }
    if (!en) return false;
    return !gate || MatchesGame();
}

static std::string JsonStr(const std::string& s) { return json(s).dump(); }

static void OnKey(const std::string& name, bool down, bool injected)
{
    std::string inj = injected ? ",\"inj\":1" : "";
    if (down)
    {
        if (!g_downKeys.insert(name).second) return;   // 키 반복 무시
        if (Pass()) { g_emitted.insert(name); Broadcast("{\"t\":\"key\",\"k\":" + JsonStr(name) + ",\"d\":1" + inj + "}"); }
    }
    else
    {
        g_downKeys.erase(name);
        if (g_emitted.erase(name)) Broadcast("{\"t\":\"key\",\"k\":" + JsonStr(name) + ",\"d\":0" + inj + "}");
    }
}

// ------------------------------------------------------------------ Raw Input (숨은 메시지 전용 창, 전용 스레드)
static std::thread g_inputThread;
static std::atomic<DWORD> g_inputThreadId{0};
static std::atomic<int> g_inputReady{0};   // 0 대기, 1 성공, -1 실패

static LRESULT CALLBACK RawWndProc(HWND h, UINT msg, WPARAM w, LPARAM l)
{
    if (msg == WM_INPUT)
    {
        UINT size = 0;
        GetRawInputData((HRAWINPUT)l, RID_INPUT, nullptr, &size, sizeof(RAWINPUTHEADER));
        if (size > 0 && size <= 1024)
        {
            std::vector<uint64_t> buf((size + 7) / 8);   // RAWINPUT 정렬을 맞추기 위해 8바이트 단위로 잡는다
            if (GetRawInputData((HRAWINPUT)l, RID_INPUT, buf.data(), &size, sizeof(RAWINPUTHEADER)) == size)
            {
                const RAWINPUT* ri = (const RAWINPUT*)buf.data();
                if (ri->header.dwType == RIM_TYPEKEYBOARD)
                {
                    std::string name;
                    if (KeyName(ri->data.keyboard.MakeCode, ri->data.keyboard.Flags, ri->data.keyboard.VKey, name))
                    {
                        bool down = (ri->data.keyboard.Flags & RI_KEY_BREAK) == 0;
                        bool injected = ri->header.hDevice == nullptr;   // SendInput 등으로 만들어 낸 입력(PowerToys 리매핑 등)
                        OnKey(name, down, injected);
                    }
                }
            }
        }
        return 0;
    }
    return DefWindowProcW(h, msg, w, l);
}

static void InputThreadMain()
{
    WNDCLASSW wc = {};
    wc.lpfnWndProc = RawWndProc; wc.hInstance = g_self; wc.lpszClassName = L"MapleKeyOverlayRawInput";
    RegisterClassW(&wc);
    HWND hwnd = CreateWindowExW(0, wc.lpszClassName, L"", 0, 0, 0, 0, 0, HWND_MESSAGE, nullptr, g_self, nullptr);
    if (!hwnd) { Log("Raw Input 창을 만들지 못했습니다. 오류 " + std::to_string(GetLastError())); g_inputReady = -1; return; }
    RAWINPUTDEVICE d = {};
    d.usUsagePage = 1; d.usUsage = 6; d.dwFlags = RIDEV_INPUTSINK; d.hwndTarget = hwnd;
    if (!RegisterRawInputDevices(&d, 1, sizeof(d)))
    {
        Log("Raw Input 장치 등록에 실패했습니다. 오류 " + std::to_string(GetLastError()));
        DestroyWindow(hwnd); UnregisterClassW(wc.lpszClassName, g_self); g_inputReady = -1; return;
    }
    g_inputThreadId = GetCurrentThreadId();
    g_inputReady = 1;
    Log("Raw Input 등록 완료");

    // 게임 창 포커스 감시도 이 스레드의 타이머(50ms)로 처리한다.
    SetTimer(hwnd, 1, 50, nullptr);
    MSG msg;
    while (GetMessageW(&msg, nullptr, 0, 0) > 0)
    {
        if (msg.message == WM_TIMER && msg.hwnd == hwnd)
        {
            bool gate; { std::lock_guard<std::mutex> lk(g_stateMu); gate = g_state.gate; }
            if (g_gateChanged.exchange(false)) { g_emitted.clear(); Broadcast("{\"t\":\"reset\"}"); }
            if (!gate)
            {
                // '항상 표시' 모드: 포그라운드 창을 전혀 조회하지 않는다.
                if (g_gameFocused.exchange(false)) Broadcast("{\"t\":\"focus\",\"v\":false}");
            }
            else
            {
                bool f = MatchesGame();
                if (f != g_gameFocused.load())
                {
                    g_gameFocused = f;
                    if (!f) { g_emitted.clear(); Broadcast("{\"t\":\"reset\"}"); }
                    Broadcast(std::string("{\"t\":\"focus\",\"v\":") + (f ? "true" : "false") + "}");
                }
            }
            continue;
        }
        TranslateMessage(&msg);
        DispatchMessageW(&msg);
    }
    KillTimer(hwnd, 1);
    RAWINPUTDEVICE off = {};
    off.usUsagePage = 1; off.usUsage = 6; off.dwFlags = RIDEV_REMOVE; off.hwndTarget = nullptr;
    RegisterRawInputDevices(&off, 1, sizeof(off));
    DestroyWindow(hwnd);
    UnregisterClassW(wc.lpszClassName, g_self);
}

// ------------------------------------------------------------------ HTTP / WebSocket 서버
static SOCKET g_listen = INVALID_SOCKET;
static std::thread g_acceptThread;
static std::atomic<int> g_active{0};
static std::mutex g_connMu;
static std::set<SOCKET> g_conns;

struct Request
{
    std::string method, target, path;
    std::map<std::string, std::string> headers;   // 키는 소문자
    std::string body;
    std::string Header(const std::string& k) const { auto it = headers.find(ToLower(k)); return it == headers.end() ? std::string() : it->second; }
    bool Has(const std::string& k) const { return headers.count(ToLower(k)) > 0; }
};

static const char* StatusText(int code)
{
    switch (code)
    {
    case 200: return "OK"; case 101: return "Switching Protocols"; case 400: return "Bad Request"; case 403: return "Forbidden";
    case 404: return "Not Found"; case 405: return "Method Not Allowed"; case 413: return "Payload Too Large";
    default: return "Internal Server Error";
    }
}

static bool SendAll(SOCKET s, const char* data, size_t len)
{
    size_t sent = 0;
    while (sent < len)
    {
        int n = send(s, data + sent, (int)std::min<size_t>(len - sent, 1 << 16), 0);
        if (n <= 0) return false;
        sent += (size_t)n;
    }
    return true;
}

static void SendResponse(SOCKET s, int code, const std::string& type, const std::string& body)
{
    std::ostringstream h;
    h << "HTTP/1.1 " << code << " " << StatusText(code) << "\r\n"
      << "Content-Type: " << type << "\r\n"
      << "Content-Length: " << body.size() << "\r\n"
      << "Cache-Control: no-store\r\n"
      << "X-Content-Type-Options: nosniff\r\n"
      << "Connection: close\r\n\r\n";
    std::string head = h.str();
    if (SendAll(s, head.data(), head.size())) SendAll(s, body.data(), body.size());
}

static void SendJson(SOCKET s, int code, const json& j) { SendResponse(s, code, "application/json; charset=utf-8", j.dump()); }
static void SendText(SOCKET s, int code, const std::string& t) { SendResponse(s, code, "text/plain; charset=utf-8", t); }

static std::string Mime(const std::string& f)
{
    std::string ext = ToLower(fs::path(f).extension().string());
    if (ext == ".html") return "text/html; charset=utf-8";
    if (ext == ".js") return "application/javascript; charset=utf-8";
    if (ext == ".css") return "text/css; charset=utf-8";
    if (ext == ".png") return "image/png";
    if (ext == ".svg") return "image/svg+xml";
    if (ext == ".json") return "application/json; charset=utf-8";
    return "application/octet-stream";
}

// 요청 한 개를 읽는다. 실패하면 false. maxBody 를 넘으면 tooLarge 를 켠다.
static bool ReadRequest(SOCKET s, Request& rq, bool& tooLarge)
{
    tooLarge = false;
    std::string buf; char tmp[8192];
    size_t headEnd = std::string::npos;
    while (headEnd == std::string::npos)
    {
        int n = recv(s, tmp, sizeof(tmp), 0);
        if (n <= 0) return false;
        buf.append(tmp, (size_t)n);
        if (buf.size() > 65536 && buf.find("\r\n\r\n") == std::string::npos) return false;
        headEnd = buf.find("\r\n\r\n");
    }
    std::string head = buf.substr(0, headEnd);
    std::string rest = buf.substr(headEnd + 4);
    std::istringstream is(head);
    std::string line;
    if (!std::getline(is, line)) return false;
    if (!line.empty() && line.back() == '\r') line.pop_back();
    { std::istringstream ls(line); ls >> rq.method >> rq.target; }
    if (rq.method.empty() || rq.target.empty()) return false;
    while (std::getline(is, line))
    {
        if (!line.empty() && line.back() == '\r') line.pop_back();
        size_t c = line.find(':');
        if (c == std::string::npos) continue;
        std::string k = ToLower(line.substr(0, c)), v = line.substr(c + 1);
        size_t a = v.find_first_not_of(" \t"); v = a == std::string::npos ? std::string() : v.substr(a);
        rq.headers[k] = v;
    }
    size_t q = rq.target.find('?');
    rq.path = q == std::string::npos ? rq.target : rq.target.substr(0, q);

    size_t want = 0;
    if (rq.Has("content-length")) { try { want = (size_t)std::stoull(rq.Header("content-length")); } catch (...) { return false; } }
    if (want > (16u << 20)) { tooLarge = true; return true; }
    rq.body = rest;
    while (rq.body.size() < want)
    {
        int n = recv(s, tmp, sizeof(tmp), 0);
        if (n <= 0) return false;
        rq.body.append(tmp, (size_t)n);
        if (rq.body.size() > (16u << 20)) { tooLarge = true; return true; }
    }
    if (rq.body.size() > want) rq.body.resize(want);
    return true;
}

static bool HostOk(const Request& rq)
{
    std::string host = rq.Header("host");
    std::string p = std::to_string(g_port);
    if (host != "127.0.0.1:" + p && host != "localhost:" + p) return false;   // DNS rebinding 방지
    std::string origin = rq.Header("origin");
    if (!origin.empty() && origin != "http://" + host) return false;          // 다른 사이트의 접근 차단
    return true;
}

static const std::regex& PresetIdRe() { static const std::regex r("^[a-z0-9][a-z0-9_-]{0,39}$"); return r; }

static void HandleApi(SOCKET s, const Request& rq)
{
    const std::string& path = rq.path; const std::string& method = rq.method;
    if (path == "/api/state")
    {
        if (method == "GET") { SendJson(s, 200, StateObject(true)); return; }
        if (method == "POST")
        {
            json d = json::parse(rq.body, nullptr, false);
            if (d.is_discarded() || !d.is_object()) { SendText(s, 400, "bad json"); return; }
            bool before; { std::lock_guard<std::mutex> lk(g_stateMu); before = g_state.gate; }
            ApplyState(d);
            SaveState();
            bool after; { std::lock_guard<std::mutex> lk(g_stateMu); after = g_state.gate; }
            if (before != after) g_gateChanged = true;
            BroadcastState();
            SendJson(s, 200, StateObject(true));
            return;
        }
    }
    if ((path == "/api/update/check" || path == "/api/update/apply") && method == "POST") { SendJson(s, 200, StateObject(true)); return; }
    if (path == "/api/windows" && method == "GET")
    {
        // 창 목록 (제목은 화면에 보여 주기 위해서만 읽고 저장하지 않는다)
        json arr = json::array();
        for (const auto& w : ListWindows()) arr.push_back({ { "cls", w.cls }, { "exe", w.exe }, { "title", w.title } });
        SendJson(s, 200, arr);
        return;
    }
    if (path == "/api/presets" && method == "GET")
    {
        json list = json::array();
        std::error_code ec;
        for (const auto& e : fs::directory_iterator(g_presetDir, ec))
        {
            if (!e.is_regular_file() || ToLower(e.path().extension().string()) != ".json") continue;
            std::string txt;
            if (!ReadFileAll(e.path(), txt, 16u << 20)) continue;
            json d = json::parse(txt, nullptr, false);
            if (d.is_discarded()) continue;
            std::string id = e.path().stem().string();
            json item = json::object();
            item["id"] = id;
            item["name"] = (d.is_object() && d.contains("name")) ? d["name"] : json(id);
            item["keys"] = (d.is_object() && d.contains("keys") && d["keys"].is_object()) ? (int)d["keys"].size() : 0;
            if (d.is_object() && d.contains("group") && d["group"].is_string() && d["group"].get<std::string>().size() <= 60) item["group"] = d["group"];
            if (d.is_object() && d.contains("accent") && d["accent"].is_string() &&
                std::regex_match(d["accent"].get<std::string>(), std::regex("^#[0-9a-fA-F]{6}$")))
            {
                item["accent"] = d["accent"];
                int av = 100;
                if (d.contains("accentA") && d["accentA"].is_number_integer()) av = std::max(0, std::min(100, d["accentA"].get<int>()));
                item["accentA"] = av;
            }
            list.push_back(item);
        }
        SendJson(s, 200, list);
        return;
    }
    std::smatch m;
    if (std::regex_match(path, m, std::regex("^/api/presets/([a-z0-9_-]+)$")))
    {
        std::string id = m[1].str();
        if (!std::regex_match(id, PresetIdRe())) { SendText(s, 400, "bad id"); return; }
        fs::path f = g_presetDir / (id + ".json");
        std::error_code ec;
        if (method == "GET")
        {
            std::string txt;
            if (!fs::exists(f, ec) || !ReadFileAll(f, txt, 16u << 20)) { SendText(s, 404, "not found"); return; }
            SendResponse(s, 200, "application/json; charset=utf-8", txt);
            return;
        }
        if (method == "PUT")
        {
            json d = json::parse(rq.body, nullptr, false);
            if (d.is_discarded() || !d.is_object()) { SendText(s, 400, "bad json"); return; }
            if (!WriteFileAll(f, rq.body)) { SendText(s, 500, "write failed"); return; }
            SendJson(s, 200, { { "ok", true } });
            Broadcast("{\"t\":\"presets\"}");
            return;
        }
        if (method == "DELETE")
        {
            fs::remove(f, ec);
            bool wasActive;
            { std::lock_guard<std::mutex> lk(g_stateMu); wasActive = g_state.activePreset == id; if (wasActive) g_state.activePreset.clear(); }
            if (wasActive) { SaveState(); BroadcastState(); }
            SendJson(s, 200, { { "ok", true } });
            Broadcast("{\"t\":\"presets\"}");
            return;
        }
    }
    SendText(s, 404, "not found");
}

static std::string Base64(const BYTE* data, DWORD len)
{
    DWORD n = 0;
    CryptBinaryToStringA(data, len, CRYPT_STRING_BASE64 | CRYPT_STRING_NOCRLF, nullptr, &n);
    std::string out(n, '\0');
    CryptBinaryToStringA(data, len, CRYPT_STRING_BASE64 | CRYPT_STRING_NOCRLF, &out[0], &n);
    while (!out.empty() && out.back() == '\0') out.pop_back();
    return out;
}

static bool Sha1(const std::string& in, BYTE out[20])
{
    BCRYPT_ALG_HANDLE alg = nullptr;
    if (BCryptOpenAlgorithmProvider(&alg, BCRYPT_SHA1_ALGORITHM, nullptr, 0) != 0) return false;
    NTSTATUS st = BCryptHash(alg, nullptr, 0, (PUCHAR)in.data(), (ULONG)in.size(), out, 20);
    BCryptCloseAlgorithmProvider(alg, 0);
    return st == 0;
}

static bool RecvExact(SOCKET s, char* buf, size_t n)
{
    size_t got = 0;
    while (got < n) { int r = recv(s, buf + got, (int)(n - got), 0); if (r <= 0) return false; got += (size_t)r; }
    return true;
}

static bool SendWsFrame(SOCKET s, BYTE opcode, const std::string& payload)
{
    std::string f;
    f.push_back((char)(0x80 | opcode));
    size_t n = payload.size();
    if (n < 126) f.push_back((char)n);
    else if (n < 65536) { f.push_back(126); f.push_back((char)((n >> 8) & 0xFF)); f.push_back((char)(n & 0xFF)); }
    else { f.push_back(127); for (int i = 7; i >= 0; i--) f.push_back((char)(((uint64_t)n >> (8 * i)) & 0xFF)); }
    f += payload;
    return SendAll(s, f.data(), f.size());
}

// 클라이언트가 보낸 프레임 하나를 읽는다. 닫기 요청이거나 오류면 false. (우리는 클라이언트 메시지를 쓰지 않는다)
static bool ReadWsFrame(SOCKET s)
{
    char h[2];
    if (!RecvExact(s, h, 2)) return false;
    BYTE opcode = (BYTE)h[0] & 0x0F; bool masked = ((BYTE)h[1] & 0x80) != 0;
    uint64_t len = (BYTE)h[1] & 0x7F;
    if (len == 126) { char e[2]; if (!RecvExact(s, e, 2)) return false; len = ((uint64_t)(BYTE)e[0] << 8) | (BYTE)e[1]; }
    else if (len == 127) { char e[8]; if (!RecvExact(s, e, 8)) return false; len = 0; for (int i = 0; i < 8; i++) len = (len << 8) | (BYTE)e[i]; }
    if (len > 65536) return false;
    char mask[4] = {};
    if (masked && !RecvExact(s, mask, 4)) return false;
    std::string payload((size_t)len, '\0');
    if (len > 0 && !RecvExact(s, &payload[0], (size_t)len)) return false;
    if (opcode == 8) return false;
    if (opcode == 9) { if (!SendWsFrame(s, 10, payload)) return false; }
    return true;
}

static void HandleWs(SOCKET s, const Request& rq)
{
    std::string key = rq.Header("sec-websocket-key");
    if (rq.Header("origin").empty()) { SendText(s, 403, "origin required"); return; }
    if (key.empty()) { SendText(s, 400, "bad request"); return; }
    BYTE digest[20];
    if (!Sha1(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11", digest)) { SendText(s, 500, "error"); return; }
    std::string resp = "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + Base64(digest, 20) + "\r\n\r\n";
    if (!SendAll(s, resp.data(), resp.size())) return;

    DWORD to = 2000;   // 한 프레임을 읽는 동안만 쓰는 제한 시간
    setsockopt(s, SOL_SOCKET, SO_RCVTIMEO, (const char*)&to, sizeof(to));
    DWORD sto = 5000;
    setsockopt(s, SOL_SOCKET, SO_SNDTIMEO, (const char*)&sto, sizeof(sto));

    auto c = std::make_shared<WsClient>(); c->s = s;
    c->q.push_back("{\"t\":\"state\",\"state\":" + StateObject(true).dump() + "}");
    { std::lock_guard<std::mutex> lk(g_clientsMu); g_clients.push_back(c); }

    while (!g_stop)
    {
        std::deque<std::string> out;
        {
            std::unique_lock<std::mutex> lk(c->m);
            c->cv.wait_for(lk, std::chrono::milliseconds(100), [&] { return !c->q.empty() || c->closed || g_stop.load(); });
            out.swap(c->q);
        }
        bool ok = true;
        for (const std::string& m : out) { if (!SendWsFrame(s, 1, m)) { ok = false; break; } }
        if (!ok) break;
        fd_set rd; FD_ZERO(&rd); FD_SET(s, &rd);
        timeval tv = { 0, 0 };
        if (select(0, &rd, nullptr, nullptr, &tv) > 0) { if (!ReadWsFrame(s)) break; }
    }
    { std::lock_guard<std::mutex> lk(g_clientsMu); g_clients.erase(std::remove(g_clients.begin(), g_clients.end(), c), g_clients.end()); }
}

static void HandleConn(SOCKET s)
{
    struct Guard
    {
        SOCKET s;
        explicit Guard(SOCKET x) : s(x) { g_active++; { std::lock_guard<std::mutex> lk(g_connMu); g_conns.insert(s); } }
        ~Guard() { { std::lock_guard<std::mutex> lk(g_connMu); g_conns.erase(s); } closesocket(s); g_active--; }
    } guard(s);
    try
    {
        DWORD to = 5000;
        setsockopt(s, SOL_SOCKET, SO_RCVTIMEO, (const char*)&to, sizeof(to));
        setsockopt(s, SOL_SOCKET, SO_SNDTIMEO, (const char*)&to, sizeof(to));
        Request rq; bool tooLarge = false;
        if (!ReadRequest(s, rq, tooLarge)) return;
        if (tooLarge) { SendText(s, 413, "too large"); return; }
        if (!HostOk(rq)) { SendText(s, 403, "forbidden"); return; }

        if (rq.path == "/ws" && ToLower(rq.Header("upgrade")) == "websocket") { HandleWs(s, rq); return; }

        if (rq.path.rfind("/api/", 0) == 0)
        {
            if (rq.method != "GET" && !rq.Has("x-mko")) { SendText(s, 403, "missing header"); return; }
            HandleApi(s, rq);
            return;
        }

        if (rq.method != "GET") { SendText(s, 405, "method not allowed"); return; }
        std::string file;
        if (rq.path == "/") file = "control.html";
        else if (rq.path == "/overlay") file = "overlay.html";
        else file = rq.path.substr(1);
        if (!std::regex_match(file, std::regex("^[A-Za-z0-9._-]+$")) || file.find("..") != std::string::npos) { SendText(s, 404, "not found"); return; }
        std::string txt;
        if (!ReadFileAll(g_webDir / file, txt, 32u << 20)) { SendText(s, 404, "not found"); return; }
        SendResponse(s, 200, Mime(file), txt);
    }
    catch (...) {}
}

static void AcceptLoop()
{
    while (!g_stop)
    {
        sockaddr_in ca; int cl = sizeof(ca);
        SOCKET c = accept(g_listen, (sockaddr*)&ca, &cl);
        if (c == INVALID_SOCKET) { if (g_stop) break; Sleep(50); continue; }
        try { std::thread(HandleConn, c).detach(); }
        catch (...) { closesocket(c); }
    }
}

static bool StartServer()
{
    WSADATA wd;
    if (WSAStartup(MAKEWORD(2, 2), &wd) != 0) { Log("WSAStartup 실패"); return false; }
    g_listen = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    if (g_listen == INVALID_SOCKET) { Log("소켓 생성 실패"); return false; }
    sockaddr_in a = {};
    a.sin_family = AF_INET; a.sin_port = htons((u_short)g_port);
    inet_pton(AF_INET, "127.0.0.1", &a.sin_addr);
    if (bind(g_listen, (sockaddr*)&a, sizeof(a)) != 0)
    {
        Log("포트 " + std::to_string(g_port) + " 를 열 수 없습니다. (exe 버전이 실행 중이거나 다른 프로그램이 사용 중) 오류 " + std::to_string(WSAGetLastError()));
        closesocket(g_listen); g_listen = INVALID_SOCKET; return false;
    }
    if (listen(g_listen, 16) != 0) { Log("listen 실패"); closesocket(g_listen); g_listen = INVALID_SOCKET; return false; }
    g_acceptThread = std::thread(AcceptLoop);
    Log("로컬 서버 시작: http://127.0.0.1:" + std::to_string(g_port) + "/");
    return true;
}

// ------------------------------------------------------------------ 시작 / 종료
static fs::path ModuleDir()
{
    wchar_t buf[MAX_PATH * 2] = {};
    GetModuleFileNameW(g_self, buf, (DWORD)(sizeof(buf) / sizeof(buf[0])));
    return fs::path(buf).parent_path();
}

static bool PluginStart()
{
    InitKeyNames();

    PWSTR appData = nullptr;
    if (SHGetKnownFolderPath(FOLDERID_RoamingAppData, 0, nullptr, &appData) != S_OK) return false;
    g_dataDir = fs::path(appData) / L"MapleKeyOverlay";
    CoTaskMemFree(appData);
    g_presetDir = g_dataDir / "presets";
    g_stateFile = g_dataDir / "state.json";
    std::error_code ec;
    fs::create_directories(g_presetDir, ec);
    g_logFile = g_dataDir / "plugin.log";
    { std::lock_guard<std::mutex> lk(g_logMu); std::ofstream f(g_logFile, std::ios::trunc | std::ios::binary); }
    Log(std::string("시작 v") + MKO_VERSION);

    // 화면 파일 위치: 사용자 플러그인 폴더(bin/64bit → ../../data/web) 또는 OBS 설치 폴더(obs-plugins/64bit → ../../data/obs-plugins/maple-key-overlay/web)
    fs::path md = ModuleDir();
    fs::path c1 = md / ".." / ".." / "data" / "web";
    fs::path c2 = md / ".." / ".." / "data" / "obs-plugins" / "maple-key-overlay" / "web";
    if (fs::exists(c1 / "overlay.html", ec)) g_webDir = fs::weakly_canonical(c1, ec);
    else if (fs::exists(c2 / "overlay.html", ec)) g_webDir = fs::weakly_canonical(c2, ec);
    else { Log("web 폴더를 찾지 못했습니다: " + c1.string()); return false; }

    LoadState();

    g_inputThread = std::thread(InputThreadMain);
    for (int i = 0; i < 100 && g_inputReady == 0; i++) Sleep(50);
    if (g_inputReady != 1) { Log("키 입력 감지를 시작하지 못했습니다."); if (g_inputThread.joinable()) g_inputThread.join(); return false; }

    if (!StartServer())
    {
        PostThreadMessageW(g_inputThreadId, WM_QUIT, 0, 0);
        if (g_inputThread.joinable()) g_inputThread.join();
        return false;
    }
    return true;
}

static void PluginStop()
{
    g_stop = true;
    if (g_listen != INVALID_SOCKET) { closesocket(g_listen); g_listen = INVALID_SOCKET; }
    if (g_acceptThread.joinable()) g_acceptThread.join();
    {   // 열린 연결을 모두 끊는다
        std::lock_guard<std::mutex> lk(g_connMu);
        for (SOCKET c : g_conns) shutdown(c, SD_BOTH);
    }
    { std::lock_guard<std::mutex> lk(g_clientsMu); for (auto& c : g_clients) c->cv.notify_all(); }
    for (int i = 0; i < 60 && g_active > 0; i++) Sleep(50);
    DWORD tid = g_inputThreadId;
    if (tid) PostThreadMessageW(tid, WM_QUIT, 0, 0);
    if (g_inputThread.joinable()) g_inputThread.join();
    WSACleanup();
    Log("종료");
}

// ------------------------------------------------------------------ OBS 모듈 내보내기 (libobs 를 링크하지 않고 직접 정의)
static void* g_obsModule = nullptr;
static bool g_started = false;

extern "C"
{
    __declspec(dllexport) void obs_module_set_pointer(void* module) { g_obsModule = module; }
    __declspec(dllexport) void* obs_current_module(void) { return g_obsModule; }
    // OBS 는 모듈이 만들어진 libobs 의 주 버전이 자신보다 높을 때만 거부한다. 28 이상의 OBS 에서 불러올 수 있게 28.0.0 으로 표기한다.
    __declspec(dllexport) uint32_t obs_module_ver(void) { return (28u << 24) | (0u << 16) | 0u; }
    __declspec(dllexport) const char* obs_module_name(void) { return "Maple Key Overlay"; }
    __declspec(dllexport) const char* obs_module_description(void) { return "Maple Key Overlay - 메이플 키 입력 오버레이 (Raw Input)"; }
    __declspec(dllexport) const char* obs_module_author(void) { return "Maple Key Overlay"; }

    __declspec(dllexport) bool obs_module_load(void)
    {
        try { g_started = PluginStart(); }
        catch (...) { g_started = false; Log("시작 중 예외가 발생했습니다."); }
        // 시작하지 못해도 true 를 돌려준다. (OBS 자체에는 영향을 주지 않기 위해. 원인은 plugin.log 에 남는다.)
        return true;
    }

    __declspec(dllexport) void obs_module_unload(void)
    {
        if (g_started) { try { PluginStop(); } catch (...) {} g_started = false; }
    }
}

BOOL APIENTRY DllMain(HMODULE h, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH) { g_self = h; DisableThreadLibraryCalls(h); }
    return TRUE;
}
