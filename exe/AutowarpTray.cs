// AutoWARP tray — troca o IP do Cloudflare WARP e reenvia a continuação quando o limite
// gratuito bate em CLIs da família OpenCode (OpenCode, SpikerCode, Archive Code, forks).
// Compilado como winexe (.NET Framework 4.x): fica em segundo plano, na bandeja do sistema.
// Código em subconjunto C# 5 para compilar também com o csc.exe do Windows.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Cache;
using System.Net.Http;
using System.Net.Security;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("AutoWARP")]
[assembly: System.Reflection.AssemblyProduct("AutoWARP")]
[assembly: System.Reflection.AssemblyDescription("Troca o IP do Cloudflare WARP e reenvia a continuação no limite gratuito")]
[assembly: System.Reflection.AssemblyVersion("4.1.1.0")]
[assembly: System.Reflection.AssemblyFileVersion("4.1.1.0")]
[assembly: System.Reflection.AssemblyInformationalVersion("4.1.1")]

namespace AutoWarp
{
    internal static class Paths
    {
        public static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
        public static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        public static readonly string AppData = NonEmpty(Environment.GetEnvironmentVariable("APPDATA"), Path.Combine(Home, "AppData", "Roaming"));
        public static readonly string LocalAppData = NonEmpty(Environment.GetEnvironmentVariable("LOCALAPPDATA"), Path.Combine(Home, "AppData", "Local"));

        public static string StateDir
        {
            get { return NonEmpty(Environment.GetEnvironmentVariable("AUTOWARP_STATE_DIR"), Path.Combine(LocalAppData, "autowarp")); }
        }
        public static string StateFile { get { return Path.Combine(StateDir, "state.json"); } }
        public static string LogFile { get { return Path.Combine(StateDir, "autowarp.log"); } }
        public static string ConfigFile
        {
            get { return NonEmpty(Environment.GetEnvironmentVariable("AUTOWARP_CONFIG"), Path.Combine(StateDir, "config.json")); }
        }

        static string NonEmpty(string v, string fallback) { return string.IsNullOrEmpty(v) ? fallback : v; }
    }

    internal static class Logger
    {
        static readonly object Gate = new object();
        public static string Dir = Paths.StateDir;

        public static void Write(string msg)
        {
            string line = "[" + DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture) + "] " + msg;
            lock (Gate)
            {
                try
                {
                    Directory.CreateDirectory(Dir);
                    string file = Path.Combine(Dir, "autowarp.log");
                    try
                    {
                        FileInfo fi = new FileInfo(file);
                        if (fi.Exists && fi.Length > 2 * 1024 * 1024)
                        {
                            if (File.Exists(file + ".1")) File.Delete(file + ".1");
                            File.Move(file, file + ".1");
                        }
                    }
                    catch { }
                    File.AppendAllText(file, line + "\r\n", Paths.Utf8NoBom);
                }
                catch { }
            }
        }
    }

    internal sealed class AppConfig
    {
        public string discovery = "auto";
        public int pollMs = 3000;
        public int discoveryTtlMs = 15000;
        public int recentMinutes = 60;
        public int startGraceMinutes = 15;
        public string continuation = "Continue de onde você parou. Retome exatamente a tarefa anterior do ponto em que foi interrompida e siga até concluir.";
        public string ipProbeUrl = "https://www.cloudflare.com/cdn-cgi/trace";
        public string warpCli = "";
        public string[] warpArgs = new string[0];
        public int maxRotateAttempts = 12;
        public int rotateFailWaitMs = 15000;
        public int rotateCooldownMs = 12000;
        public bool ensureTunnelMode = true;
        public string[] serviceFiles = new string[0];
        public string[] limitsFiles = new string[0];
        public string[] patterns = new string[0];
        public string strategy = "warp-then-proxy";
        public string[] proxies = new string[0];
        public int warpAttemptsBeforeProxy = 5;
        public int proxyReturnMinutes = 60;
        // v4: cascata WARP → clean endpoint → Tor → proxy
        public bool cleanEnabled = true;
        public bool torEnabled = true;
        public int warpAttemptsBeforeNext = 5;
        public int cleanAttemptsBeforeNext = 2;
        public int torAttemptsBeforeNext = 2;
        public int burnedTtlMinutes = 0; // 0 = expira no próximo 00:00 UTC
        public bool updateCheckEnabled = true;
        public int updateCheckIntervalHours = 24;
        public string torCli = "";
        public string[] torArgs = new string[0];
        public string[] cleanEndpoints = new string[0];
        public int torHttpPort = 8080;
        public int torSocksPort = 9050;
        public int torControlPortNum = 9051;
        public string torDirCfg = "";

        public static AppConfig Load(string file, JavaScriptSerializer js)
        {
            AppConfig cfg = new AppConfig();
            if (!File.Exists(file)) return cfg;
            try
            {
                Dictionary<string, object> raw = js.DeserializeObject(File.ReadAllText(file, Encoding.UTF8)) as Dictionary<string, object>;
                if (raw == null) throw new Exception("o arquivo precisa ser um objeto JSON");
                bool warpNextSet = false;
                foreach (KeyValuePair<string, object> kv in raw)
                {
                    switch (kv.Key.ToLowerInvariant())
                    {
                        case "discovery": cfg.discovery = S(kv.Value) ?? cfg.discovery; break;
                        case "pollms": cfg.pollMs = I(kv.Value, cfg.pollMs); break;
                        case "discoveryttlms": cfg.discoveryTtlMs = I(kv.Value, cfg.discoveryTtlMs); break;
                        case "recentminutes": cfg.recentMinutes = I(kv.Value, cfg.recentMinutes); break;
                        case "startgracemminutes": cfg.startGraceMinutes = I(kv.Value, cfg.startGraceMinutes); break;
                        case "continuation": cfg.continuation = S(kv.Value) ?? cfg.continuation; break;
                        case "ipprobeurl": cfg.ipProbeUrl = S(kv.Value) ?? cfg.ipProbeUrl; break;
                        case "warpcli": cfg.warpCli = S(kv.Value) ?? cfg.warpCli; break;
                        case "warpargs": cfg.warpArgs = Arr(kv.Value, cfg.warpArgs); break;
                        case "maxrotateattempts": cfg.maxRotateAttempts = I(kv.Value, cfg.maxRotateAttempts); break;
                        case "rotatefailwaitms": cfg.rotateFailWaitMs = I(kv.Value, cfg.rotateFailWaitMs); break;
                        case "rotatecooldownms": cfg.rotateCooldownMs = I(kv.Value, cfg.rotateCooldownMs); break;
                        case "ensuretunnelmode": cfg.ensureTunnelMode = B(kv.Value, cfg.ensureTunnelMode); break;
                        case "servicefiles": cfg.serviceFiles = Arr(kv.Value, cfg.serviceFiles); break;
                        case "limitsfiles": cfg.limitsFiles = Arr(kv.Value, cfg.limitsFiles); break;
                        case "patterns": cfg.patterns = Arr(kv.Value, cfg.patterns); break;
                        case "strategy": cfg.strategy = S(kv.Value) ?? cfg.strategy; break;
                        case "proxies": cfg.proxies = Arr(kv.Value, cfg.proxies); break;
                        case "warpattemptsbeforeproxy": if (!warpNextSet) cfg.warpAttemptsBeforeNext = I(kv.Value, cfg.warpAttemptsBeforeNext); break;
                        case "warpattemptsbeforenext": cfg.warpAttemptsBeforeNext = I(kv.Value, cfg.warpAttemptsBeforeNext); warpNextSet = true; break;
                        case "proxyreturnminutes": cfg.proxyReturnMinutes = I(kv.Value, cfg.proxyReturnMinutes); break;
                        case "cleanenabled": cfg.cleanEnabled = B(kv.Value, cfg.cleanEnabled); break;
                        case "torenabled": cfg.torEnabled = B(kv.Value, cfg.torEnabled); break;
                        case "cleanattemptsbeforenext": cfg.cleanAttemptsBeforeNext = I(kv.Value, cfg.cleanAttemptsBeforeNext); break;
                        case "torattemptsbeforenext": cfg.torAttemptsBeforeNext = I(kv.Value, cfg.torAttemptsBeforeNext); break;
                        case "burnedttlminutes": cfg.burnedTtlMinutes = I(kv.Value, cfg.burnedTtlMinutes); break;
                        case "updatecheckenabled": cfg.updateCheckEnabled = B(kv.Value, cfg.updateCheckEnabled); break;
                        case "updatecheckintervalhours": cfg.updateCheckIntervalHours = I(kv.Value, cfg.updateCheckIntervalHours); break;
                        case "torcli": cfg.torCli = S(kv.Value) ?? cfg.torCli; break;
                        case "torargs": cfg.torArgs = Arr(kv.Value, cfg.torArgs); break;
                        case "cleanendpoints": cfg.cleanEndpoints = Arr(kv.Value, cfg.cleanEndpoints); break;
                        case "tordir": cfg.torDirCfg = S(kv.Value) ?? cfg.torDirCfg; break;
                        case "tor":
                            {
                                Dictionary<string, object> t = kv.Value as Dictionary<string, object>;
                                if (t != null)
                                {
                                    object v;
                                    if (t.TryGetValue("httpPort", out v)) cfg.torHttpPort = I(v, cfg.torHttpPort);
                                    if (t.TryGetValue("socksPort", out v)) cfg.torSocksPort = I(v, cfg.torSocksPort);
                                    if (t.TryGetValue("controlPort", out v)) cfg.torControlPortNum = I(v, cfg.torControlPortNum);
                                    if (t.TryGetValue("dir", out v)) cfg.torDirCfg = S(v) ?? cfg.torDirCfg;
                                }
                                break;
                            }
                    }
                }
                if (cfg.strategy != "warp" && cfg.strategy != "proxy" && cfg.strategy != "warp-then-proxy")
                {
                    Logger.Write("strategy inválida (" + cfg.strategy + "); usando warp-then-proxy");
                    cfg.strategy = "warp-then-proxy";
                }
                List<string> valid = new List<string>();
                foreach (string p in cfg.proxies)
                {
                    string s = (p ?? "").Trim().TrimEnd('/');
                    if (s.Length == 0) continue;
                    if (s.ToLowerInvariant().StartsWith("socks")) { Logger.Write("proxy ignorado (socks não é verificado nesta versão; use http/https): " + s); continue; }
                    Uri u;
                    if (!Uri.TryCreate(s, UriKind.Absolute, out u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps) || u.Host.Length == 0)
                    { Logger.Write("proxy ignorado (URL inválida ou protocolo não suportado): " + s); continue; }
                    valid.Add(s);
                }
                cfg.proxies = valid.ToArray();
                if (cfg.warpAttemptsBeforeNext < 1) cfg.warpAttemptsBeforeNext = 5;
                cfg.warpAttemptsBeforeProxy = cfg.warpAttemptsBeforeNext; // espelho v3 (testes/painel)
                if (cfg.proxyReturnMinutes < 1) cfg.proxyReturnMinutes = 60;
                if (cfg.cleanAttemptsBeforeNext < 1) cfg.cleanAttemptsBeforeNext = 1;
                if (cfg.torAttemptsBeforeNext < 1) cfg.torAttemptsBeforeNext = 1;
                if (cfg.burnedTtlMinutes < 0) cfg.burnedTtlMinutes = 0;
                if (cfg.updateCheckIntervalHours < 1) cfg.updateCheckIntervalHours = 24;
                if (cfg.torHttpPort < 1 || cfg.torHttpPort > 65535) cfg.torHttpPort = 8080;
                if (cfg.torSocksPort < 1 || cfg.torSocksPort > 65535) cfg.torSocksPort = 9050;
                if (cfg.torControlPortNum < 1 || cfg.torControlPortNum > 65535) cfg.torControlPortNum = 9051;
                List<string> eps = new List<string>();
                foreach (string e in cfg.cleanEndpoints)
                {
                    string s = (e ?? "").Trim();
                    if (s.Length == 0) continue;
                    if (s.IndexOf(':') < 0) s = s + ":2408";
                    eps.Add(s);
                }
                cfg.cleanEndpoints = eps.ToArray();
            }
            catch (Exception e) { Logger.Write("config inválida em " + file + ": " + e.Message); }
            return cfg;
        }

        static string S(object v) { return v as string; }
        static int I(object v, int def)
        {
            if (v == null) return def;
            try { return Convert.ToInt32(v, CultureInfo.InvariantCulture); } catch { return def; }
        }
        static bool B(object v, bool def)
        {
            if (v is bool) return (bool)v;
            return def;
        }
        static string[] Arr(object v, string[] def)
        {
            object[] a = v as object[];
            if (a == null)
            {
                string s = v as string;
                if (s != null) return new string[] { s };
                return def;
            }
            List<string> list = new List<string>();
            foreach (object o in a)
            {
                string s = o as string;
                if (s != null) list.Add(s);
            }
            return list.ToArray();
        }
    }

    internal sealed class Service
    {
        public string Origin;
        public string Password;
        public string File;
        public string Label;
        public string Version;
        public int Pid;
        public long WarnedAt;
    }

    internal sealed class EventItem
    {
        public string Key;
        public string Qk;
        public string SessionId;
        public string Title;
        public Service Svc;
        public Dictionary<string, object> Error;
        public long Time;
        public Dictionary<string, object> Model;
    }

    internal sealed class StateEvent
    {
        public long at;
        public string service;
        public string session;
        public string title;
        public string error;
        public string ip;
        public string outcome;
    }

    internal sealed class StateStats
    {
        public int detected;
        public int rotations;
        public int continuations;
        public int failures;
    }

    internal sealed class StateService
    {
        public string label;
        public string origin;
        public string version;
    }

    internal sealed class State
    {
        public int version = 1;
        public Dictionary<string, long> handled = new Dictionary<string, long>();
        public Dictionary<string, int> streaks = new Dictionary<string, int>();
        public List<StateEvent> lastEvents = new List<StateEvent>();
        public StateStats stats = new StateStats();
        public long heartbeat;
        public List<StateService> services = new List<StateService>();
        public ProxyState proxy = new ProxyState();
        public ExitState exit = new ExitState();
    }

    // v4: cascata de saída (warp → clean → tor → proxy). A perna proxy continua espelhada
    // em State.proxy (v3) para compatibilidade de testes e do painel.
    internal sealed class ExitState
    {
        public string leg = "warp";
        public int cleanIdx;
        public int failStreak;
        public string lastEgressIp = "";
        public long lastLimitAt;
        public long since;
        public string updateVersion = "";
        public string updateUrl = "";
        public long updateCheckedAt;
    }

    internal sealed class TraceInfo
    {
        public string IP;
        public bool Warp;
    }

    internal sealed class RotateResult
    {
        public string IP;
        public int Attempts;
    }

    internal sealed class ProxyState
    {
        public string mode = "warp";
        public string url = "";
        public int idx;
        public int failStreak;
        public long since;
        public long lastLimitAt;
    }

    internal sealed class ApiResp
    {
        public bool Ok;
        public int Status;
        public object Json;
        public string Text;
    }

    internal sealed class Cand
    {
        public string Origin;
        public string Password;
        public string File;
    }

    internal sealed class Engine
    {
        public const string Version = "4.1.1";

        static readonly string[] LimitPatterns = new string[] {
            @"provider\.free-limit",
            @"FreeUsageLimitError",
            @"free usage limit",
            @"used today['\u2019]?s free (?:messages|usage)",
            @"free (?:messages|quota|usage)\b[^\n]{0,60}\b(?:limit|reached|exhausted|exceeded)",
            @"limite (?:de uso )?gratuit",
            @"mensagens gratuitas[^\n]{0,40}(?:hoje|limite|esgotad)",
            @"provedor (?:em espera at[e\u00e9]|atingiu um limite)",
        };

        AppConfig _cfg;
        readonly JavaScriptSerializer _js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        readonly HttpClient _http;
        readonly List<Regex> _patterns = new List<Regex>();
        readonly Dictionary<string, Service> _services = new Dictionary<string, Service>(StringComparer.OrdinalIgnoreCase);
        readonly Queue<EventItem> _queue = new Queue<EventItem>();
        readonly HashSet<string> _queued = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly object _stateLock = new object();
        State _state;
        long _startedAt;
        long _lastRotationAt;
        string _lastRotationIp = "";
        public volatile int WatchedServices;

        public event Action<string, string, string> Notify;
        public event Action StatusChanged;

        public Engine(AppConfig cfg, State state)
        {
            _cfg = cfg;
            _state = state;
            if (_state.proxy == null) _state.proxy = new ProxyState();
            if (_state.exit == null) _state.exit = new ExitState();
            HttpClientHandler handler = new HttpClientHandler();
            handler.UseProxy = false;
            _http = new HttpClient(handler);
            _http.Timeout = Timeout.InfiniteTimeSpan;
            foreach (string p in LimitPatterns) _patterns.Add(new Regex(p, RegexOptions.IgnoreCase));
            foreach (string p in cfg.patterns)
            {
                try { _patterns.Add(new Regex(p, RegexOptions.IgnoreCase)); }
                catch (Exception e) { Logger.Write("padrão inválido ignorado (" + p + "): " + e.Message); }
            }
        }

        void RaiseNotify(string title, string text, string kind)
        {
            Action<string, string, string> h = Notify;
            if (h != null) { try { h(title, text, kind); } catch { } }
        }
        void RaiseStatus()
        {
            Action h = StatusChanged;
            if (h != null) { try { h(); } catch { } }
        }

        static long Now() { return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds; }
        static string FmtDateTime(long ms) { return ms > 0 ? new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(ms).ToLocalTime().ToString("g", CultureInfo.GetCultureInfo("pt-BR")) : "-"; }
        static string Truncate(string s, int n) { if (s == null) return ""; return s.Length > n ? s.Substring(0, n) : s; }
        static string ShortTitle(string title, string fallback)
        {
            string t = string.IsNullOrEmpty(title) ? (string.IsNullOrEmpty(fallback) ? "?" : fallback) : title;
            return t.Length > 48 ? t.Substring(0, 48) : t;
        }

        // ---------- JSON helpers ----------
        static object Get(Dictionary<string, object> d, string key)
        {
            if (d == null) return null;
            object v; return d.TryGetValue(key, out v) ? v : null;
        }
        static Dictionary<string, object> AsDict(object o) { return o as Dictionary<string, object>; }
        static object[] AsArr(object o) { return o as object[]; }
        static string AsString(object o) { return o as string; }
        static long ToLong(object o)
        {
            if (o == null) return 0;
            if (o is int) return (int)o;
            if (o is long) return (long)o;
            if (o is double) return (long)(double)o;
            if (o is decimal) return (long)(decimal)o;
            try { return Convert.ToInt64(o, CultureInfo.InvariantCulture); } catch { return 0; }
        }
        static int ToInt(object o) { return (int)ToLong(o); }

        public void ReloadConfig()
        {
            AppConfig fresh = AppConfig.Load(Paths.ConfigFile, _js);
            _cfg.discovery = fresh.discovery;
            _cfg.pollMs = fresh.pollMs;
            _cfg.discoveryTtlMs = fresh.discoveryTtlMs;
            _cfg.recentMinutes = fresh.recentMinutes;
            _cfg.startGraceMinutes = fresh.startGraceMinutes;
            _cfg.continuation = fresh.continuation;
            _cfg.ipProbeUrl = fresh.ipProbeUrl;
            _cfg.warpCli = fresh.warpCli;
            _cfg.warpArgs = fresh.warpArgs;
            _cfg.maxRotateAttempts = fresh.maxRotateAttempts;
            _cfg.rotateFailWaitMs = fresh.rotateFailWaitMs;
            _cfg.rotateCooldownMs = fresh.rotateCooldownMs;
            _cfg.ensureTunnelMode = fresh.ensureTunnelMode;
            _cfg.serviceFiles = fresh.serviceFiles;
            _cfg.limitsFiles = fresh.limitsFiles;
            _cfg.patterns = fresh.patterns;
            _cfg.strategy = fresh.strategy;
            _cfg.proxies = fresh.proxies;
            _cfg.proxyReturnMinutes = fresh.proxyReturnMinutes;
            _cfg.cleanEnabled = fresh.cleanEnabled;
            _cfg.torEnabled = fresh.torEnabled;
            _cfg.warpAttemptsBeforeNext = fresh.warpAttemptsBeforeNext;
            _cfg.warpAttemptsBeforeProxy = fresh.warpAttemptsBeforeProxy;
            _cfg.cleanAttemptsBeforeNext = fresh.cleanAttemptsBeforeNext;
            _cfg.torAttemptsBeforeNext = fresh.torAttemptsBeforeNext;
            _cfg.burnedTtlMinutes = fresh.burnedTtlMinutes;
            _cfg.updateCheckEnabled = fresh.updateCheckEnabled;
            _cfg.updateCheckIntervalHours = fresh.updateCheckIntervalHours;
            _cfg.torCli = fresh.torCli;
            _cfg.torArgs = fresh.torArgs;
            _cfg.cleanEndpoints = fresh.cleanEndpoints;
            _cfg.torHttpPort = fresh.torHttpPort;
            _cfg.torSocksPort = fresh.torSocksPort;
            _cfg.torControlPortNum = fresh.torControlPortNum;
            _cfg.torDirCfg = fresh.torDirCfg;
            _patterns.Clear();
            foreach (string p in LimitPatterns) _patterns.Add(new Regex(p, RegexOptions.IgnoreCase));
            foreach (string p in _cfg.patterns)
            {
                try { _patterns.Add(new Regex(p, RegexOptions.IgnoreCase)); }
                catch (Exception e) { Logger.Write("padrão inválido ignorado (" + p + "): " + e.Message); }
            }
        }

        public void SaveState()
        {
            lock (_stateLock)
            {
                try
                {
                    Directory.CreateDirectory(Paths.StateDir);
                    string json = _js.Serialize(_state);
                    string tmp = Paths.StateFile + "." + Process.GetCurrentProcess().Id + ".tmp";
                    File.WriteAllText(tmp, json, Paths.Utf8NoBom);
                    try { File.Replace(tmp, Paths.StateFile, null, true); }
                    catch (Exception) { File.Copy(tmp, Paths.StateFile, true); try { File.Delete(tmp); } catch { } }
                }
                catch (Exception e) { Logger.Write("aviso: não gravei state.json: " + e.Message); }
            }
        }

        // ---------- HTTP ----------
        static string BasicAuth(string password)
        {
            return Convert.ToBase64String(Encoding.UTF8.GetBytes("opencode:" + password));
        }

        async Task<ApiResp> Api(Service svc, string method, string route, string body, int timeoutMs, CancellationToken t)
        {
            try
            {
                using (CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(t))
                {
                    cts.CancelAfter(timeoutMs);
                    HttpRequestMessage req = new HttpRequestMessage(new HttpMethod(method), svc.Origin + route);
                    try
                    {
                        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", BasicAuth(svc.Password));
                        if (body != null) req.Content = new StringContent(body, Encoding.UTF8, "application/json");
                        using (HttpResponseMessage res = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false))
                        {
                            string text = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                            object json = null;
                            try { json = _js.DeserializeObject(text); } catch { }
                            return new ApiResp { Ok = res.IsSuccessStatusCode, Status = (int)res.StatusCode, Json = json, Text = text };
                        }
                    }
                    finally { req.Dispose(); }
                }
            }
            catch (OperationCanceledException)
            {
                if (t.IsCancellationRequested) throw new OperationCanceledException(t);
                throw new Exception("tempo esgotado falando com o serviço");
            }
        }

        async Task<object[]> LatestMessages(Service svc, string sid, int limit, CancellationToken t)
        {
            ApiResp res = await Api(svc, "GET", "/api/session/" + sid + "/message?order=desc&limit=" + limit, null, 7000, t).ConfigureAwait(false);
            if (res.Json == null) return new object[0];
            object[] arr = res.Json as object[];
            if (arr == null)
            {
                Dictionary<string, object> d = AsDict(res.Json);
                if (d != null) arr = AsArr(Get(d, "data"));
            }
            return arr ?? new object[0];
        }

        // ---------- descoberta ----------
        static string ServiceLabel(string file, string origin)
        {
            string rel;
            try { rel = MakeRelative(Paths.Home, file).Replace('\\', '/'); } catch { rel = file; }
            if (rel.StartsWith("AppData/Roaming/", StringComparison.OrdinalIgnoreCase))
            {
                string rest = rel.Substring("AppData/Roaming/".Length);
                int slash = rest.IndexOf('/');
                if (slash > 0)
                {
                    string app = rest.Substring(0, slash);
                    if (app.StartsWith("ai.", StringComparison.OrdinalIgnoreCase)) app = app.Substring(3);
                    if (app.EndsWith(".desktop", StringComparison.OrdinalIgnoreCase)) app = app.Substring(0, app.Length - ".desktop".Length);
                    return app;
                }
            }
            if (rel.StartsWith(".config/opencode", StringComparison.OrdinalIgnoreCase)) return "opencode (config)";
            if (rel.StartsWith(".local/state/opencode", StringComparison.OrdinalIgnoreCase)) return "opencode (state)";
            return rel.Length > 0 ? rel : origin;
        }

        static string MakeRelative(string root, string path)
        {
            string r = Path.GetFullPath(root).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            string p = Path.GetFullPath(path);
            if (p.StartsWith(r, StringComparison.OrdinalIgnoreCase)) return p.Substring(r.Length);
            return p;
        }

        static void AddServiceDir(List<string> files, HashSet<string> seen, string dir)
        {
            try
            {
                foreach (string f in Directory.GetFiles(dir, "service*.json"))
                    if (seen.Add(f)) files.Add(f);
            }
            catch { }
        }

        List<string> ListServiceCandidates()
        {
            List<string> files = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (_cfg.discovery != "listed")
            {
                AddServiceDir(files, seen, Path.Combine(Paths.Home, ".local", "state", "opencode"));
                AddServiceDir(files, seen, Path.Combine(Paths.Home, ".config", "opencode"));
                string xsh = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
                if (!string.IsNullOrEmpty(xsh)) AddServiceDir(files, seen, Path.Combine(xsh, "opencode"));
                string xch = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
                if (!string.IsNullOrEmpty(xch)) AddServiceDir(files, seen, Path.Combine(xch, "opencode"));
                try
                {
                    foreach (string app in Directory.GetDirectories(Paths.AppData))
                    {
                        AddServiceDir(files, seen, Path.Combine(app, "xdg", "state", "opencode"));
                        AddServiceDir(files, seen, Path.Combine(app, "xdg", "config", "opencode"));
                    }
                }
                catch { }
            }
            foreach (string f in _cfg.serviceFiles)
            {
                if (string.IsNullOrEmpty(f)) continue;
                try { string full = Path.GetFullPath(f); if (seen.Add(full)) files.Add(full); } catch { }
            }
            string env = Environment.GetEnvironmentVariable("AUTOWARP_SERVICE_FILES");
            if (!string.IsNullOrEmpty(env))
            {
                foreach (string part in env.Split(';'))
                {
                    string p = part.Trim();
                    if (p.Length == 0) continue;
                    try { string full = Path.GetFullPath(p); if (seen.Add(full)) files.Add(full); } catch { }
                }
            }
            return files;
        }

        static string NormalizeOrigin(string raw)
        {
            Uri u;
            if (!Uri.TryCreate(raw, UriKind.Absolute, out u)) return "";
            if (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps) return "";
            UriBuilder b = new UriBuilder(u);
            if (string.Equals(u.Host, "0.0.0.0", StringComparison.Ordinal)) b.Host = "127.0.0.1";
            return b.Uri.GetLeftPart(UriPartial.Authority);
        }

        Cand CandidateFromFile(string file)
        {
            try
            {
                Dictionary<string, object> j = _js.DeserializeObject(File.ReadAllText(file, Encoding.UTF8)) as Dictionary<string, object>;
                if (j == null) return null;
                string pw = Get(j, "password") as string;
                if (string.IsNullOrEmpty(pw)) return null;
                string origin = "";
                string url = Get(j, "url") as string;
                if (!string.IsNullOrEmpty(url)) origin = NormalizeOrigin(url);
                else
                {
                    long port = ToLong(Get(j, "port"));
                    if (port > 0 && port < 65536) origin = "http://127.0.0.1:" + port;
                }
                if (origin.Length == 0) return null;
                return new Cand { Origin = origin, Password = pw, File = file };
            }
            catch { return null; }
        }

        async Task<KeyValuePair<Cand, Dictionary<string, object>>> ProbeOne(Cand c, CancellationToken t)
        {
            try
            {
                using (CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(t))
                {
                    cts.CancelAfter(1800);
                    HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Get, c.Origin + "/api/info");
                    try
                    {
                        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", BasicAuth(c.Password));
                        using (HttpResponseMessage res = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false))
                        {
                            if (!res.IsSuccessStatusCode) return new KeyValuePair<Cand, Dictionary<string, object>>(c, null);
                            string text = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                            Dictionary<string, object> j = null;
                            try { j = _js.DeserializeObject(text) as Dictionary<string, object>; } catch { }
                            if (j == null) return new KeyValuePair<Cand, Dictionary<string, object>>(c, null);
                            if (!(Get(j, "version") is string) || !(Get(j, "paths") is Dictionary<string, object>))
                                return new KeyValuePair<Cand, Dictionary<string, object>>(c, null);
                            return new KeyValuePair<Cand, Dictionary<string, object>>(c, j);
                        }
                    }
                    finally { req.Dispose(); }
                }
            }
            catch (OperationCanceledException)
            {
                if (t.IsCancellationRequested) throw new OperationCanceledException(t);
                return new KeyValuePair<Cand, Dictionary<string, object>>(c, null);
            }
            catch { return new KeyValuePair<Cand, Dictionary<string, object>>(c, null); }
        }

        async Task<Dictionary<string, Service>> Discover(CancellationToken t)
        {
            List<Cand> cands = new List<Cand>();
            foreach (string file in ListServiceCandidates())
            {
                Cand c = CandidateFromFile(file);
                if (c == null) continue;
                bool dup = false;
                foreach (Cand x in cands) if (string.Equals(x.Origin, c.Origin, StringComparison.OrdinalIgnoreCase)) { dup = true; break; }
                if (!dup) cands.Add(c);
            }
            List<Task<KeyValuePair<Cand, Dictionary<string, object>>>> probes = new List<Task<KeyValuePair<Cand, Dictionary<string, object>>>>();
            foreach (Cand c in cands) probes.Add(ProbeOne(c, t));
            await Task.WhenAll(probes.ToArray()).ConfigureAwait(false);
            Dictionary<string, Service> byOrigin = new Dictionary<string, Service>(StringComparer.OrdinalIgnoreCase);
            foreach (Task<KeyValuePair<Cand, Dictionary<string, object>>> task in probes)
            {
                KeyValuePair<Cand, Dictionary<string, object>> kv = task.Result;
                if (kv.Value == null) continue;
                if (byOrigin.ContainsKey(kv.Key.Origin)) continue;
                Dictionary<string, object> info = kv.Value;
                Service s = new Service();
                s.Origin = kv.Key.Origin;
                s.Password = kv.Key.Password;
                s.File = kv.Key.File;
                s.Label = ServiceLabel(kv.Key.File, kv.Key.Origin);
                s.Version = Convert.ToString(Get(info, "version"), CultureInfo.InvariantCulture);
                s.Pid = ToInt(Get(info, "pid"));
                byOrigin[kv.Key.Origin] = s;
            }
            return byOrigin;
        }

        // ---------- classificação de limite ----------
        bool IsLimitError(Dictionary<string, object> err)
        {
            if (err == null) return false;
            string type = AsString(Get(err, "type"));
            if (type == "provider.free-limit") return true;
            string msg = AsString(Get(err, "message"));
            Dictionary<string, object> resp = AsDict(Get(err, "response"));
            string body = resp != null ? AsString(Get(resp, "body")) : null;
            List<string> parts = new List<string>();
            if (!string.IsNullOrEmpty(type)) parts.Add(type);
            if (!string.IsNullOrEmpty(msg)) parts.Add(msg);
            if (!string.IsNullOrEmpty(body)) parts.Add(body);
            string text = string.Join("\n", parts.ToArray());
            foreach (Regex re in _patterns) if (re.IsMatch(text)) return true;
            return false;
        }

        // ---------- varredura ----------
        async Task Scan(CancellationToken t)
        {
            long now = Now();
            long recentMs = _cfg.recentMinutes * 60000L;
            foreach (Service svc in _services.Values.ToList())
            {
                ApiResp list;
                try { list = await Api(svc, "GET", "/api/session?limit=40", null, 7000, t).ConfigureAwait(false); }
                catch (Exception e)
                {
                    if (t.IsCancellationRequested) throw new OperationCanceledException(t);
                    if (svc.WarnedAt == 0 || now - svc.WarnedAt > 60000)
                    {
                        Logger.Write("serviço " + svc.Label + " [" + svc.Origin + "] sem resposta: " + e.Message);
                        svc.WarnedAt = now;
                    }
                    continue;
                }
                if (!list.Ok || list.Json == null) continue;
                object[] sessions = list.Json as object[];
                if (sessions == null)
                {
                    Dictionary<string, object> ld = AsDict(list.Json);
                    sessions = ld != null ? AsArr(Get(ld, "data")) : null;
                }
                if (sessions == null) continue;

                foreach (object so in sessions)
                {
                    Dictionary<string, object> s = AsDict(so);
                    if (s == null) continue;
                    string sid = AsString(Get(s, "id"));
                    if (string.IsNullOrEmpty(sid)) continue;
                    Dictionary<string, object> stime = AsDict(Get(s, "time"));
                    long updated = 0;
                    if (stime != null)
                    {
                        updated = ToLong(Get(stime, "updated"));
                        if (updated == 0) updated = ToLong(Get(stime, "created"));
                    }
                    if (now - updated > recentMs) continue;

                    object[] msgs;
                    try { msgs = await LatestMessages(svc, sid, 8, t).ConfigureAwait(false); }
                    catch (Exception)
                    {
                        if (t.IsCancellationRequested) throw new OperationCanceledException(t);
                        continue;
                    }
                    if (msgs.Length == 0) continue;

                    string key = svc.Origin + "|" + sid;
                    long lastEv;
                    if (!_state.handled.TryGetValue(key, out lastEv)) lastEv = 0;

                    int streak;
                    if (_state.streaks.TryGetValue(key, out streak) && streak > 0)
                    {
                        bool succeeded = false;
                        foreach (object mo in msgs)
                        {
                            Dictionary<string, object> md = AsDict(mo);
                            if (md == null) continue;
                            if (AsString(Get(md, "type")) == "idle" && AsString(Get(md, "outcome")) == "succeeded")
                            {
                                Dictionary<string, object> tm = AsDict(Get(md, "time"));
                                long ct = tm != null ? ToLong(Get(tm, "created")) : 0;
                                if (ct > lastEv) { succeeded = true; break; }
                            }
                        }
                        if (succeeded) _state.streaks.Remove(key);
                    }

                    Dictionary<string, object> latest = null;
                    long evTime = 0;
                    foreach (object mo in msgs)
                    {
                        Dictionary<string, object> md = AsDict(mo);
                        if (md == null) continue;
                        Dictionary<string, object> err = AsDict(Get(md, "error"));
                        if (err == null) continue;
                        Dictionary<string, object> tm = AsDict(Get(md, "time"));
                        long ct = tm != null ? ToLong(Get(tm, "created")) : 0;
                        if (ct <= 0) continue;
                        if (latest == null || ct > evTime) { latest = md; evTime = ct; }
                    }
                    if (latest == null) continue;
                    if (evTime <= lastEv) continue;

                    Dictionary<string, object> errDict = AsDict(Get(latest, "error"));
                    if (!IsLimitError(errDict))
                    {
                        _state.handled[key] = evTime;
                        continue;
                    }
                    if (evTime < _startedAt - _cfg.startGraceMinutes * 60000L)
                    {
                        _state.handled[key] = evTime;
                        Logger.Write("limite antigo ignorado (" + FmtDateTime(evTime) + ") em " + svc.Label + " · " + ShortTitle(AsString(Get(s, "title")), sid));
                        continue;
                    }
                    string qk = key + "@" + evTime;
                    if (_queued.Contains(qk)) continue;
                    _queued.Add(qk);
                    _state.stats.detected++;
                    string errType = AsString(Get(errDict, "type"));
                    Logger.Write("limite detectado: " + svc.Label + " · " + ShortTitle(AsString(Get(s, "title")), sid) + " · " + (errType ?? "erro") + " · " + Truncate(AsString(Get(errDict, "message")) ?? "", 90));
                    Dictionary<string, object> model = AsDict(Get(latest, "model"));
                    if (model == null) model = AsDict(Get(s, "model"));
                    if (model == null) model = new Dictionary<string, object>();
                    EventItem ev = new EventItem();
                    ev.Key = key; ev.Qk = qk; ev.Svc = svc; ev.SessionId = sid;
                    ev.Title = AsString(Get(s, "title")) ?? "";
                    ev.Error = errDict; ev.Time = evTime; ev.Model = model;
                    _queue.Enqueue(ev);
                    RaiseNotify("Limite gratuito detectado", svc.Label + " — " + ShortTitle(AsString(Get(s, "title")), sid), "info");
                }
            }
        }

        static bool HasUserAfter(object[] msgs, long time)
        {
            if (msgs == null) return false;
            foreach (object mo in msgs)
            {
                Dictionary<string, object> md = AsDict(mo);
                if (md == null) continue;
                if (AsString(Get(md, "type")) != "user") continue;
                Dictionary<string, object> tm = AsDict(Get(md, "time"));
                long ct = tm != null ? ToLong(Get(tm, "created")) : 0;
                if (ct > time) return true;
            }
            return false;
        }

        void RecordEvent(EventItem ev, string ip, string outcome)
        {
            string errType = ev.Error != null ? AsString(Get(ev.Error, "type")) : null;
            if (string.IsNullOrEmpty(errType)) errType = "limite";
            _state.lastEvents.Add(new StateEvent
            {
                at = Now(),
                service = ev.Svc.Label,
                session = ev.SessionId,
                title = ShortTitle(ev.Title, ev.SessionId),
                error = errType,
                ip = ip ?? "",
                outcome = outcome
            });
            if (_state.lastEvents.Count > 20) _state.lastEvents.RemoveRange(0, _state.lastEvents.Count - 20);
        }

        // ---------- travas de limite do provedor ----------
        List<string> LimitFiles()
        {
            List<string> files = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Action<string> add = delegate(string f)
            {
                if (string.IsNullOrEmpty(f)) return;
                try { string full = Path.GetFullPath(f); if (seen.Add(full)) files.Add(full); } catch { }
            };
            foreach (string f in _cfg.limitsFiles) add(f);
            add(Environment.GetEnvironmentVariable("SPIKERCODE_LIMITS_FILE"));
            string env = Environment.GetEnvironmentVariable("AUTOWARP_LIMITS_FILES");
            if (!string.IsNullOrEmpty(env)) foreach (string part in env.Split(';')) add(part.Trim());
            if (_cfg.discovery != "listed")
            {
                try
                {
                    foreach (string app in Directory.GetDirectories(Paths.AppData))
                    {
                        add(Path.Combine(app, "state", "provider-limits.json"));
                        add(Path.Combine(app, "xdg", "state", "provider-limits.json"));
                    }
                }
                catch { }
                add(Path.Combine(Paths.Home, ".local", "state", "opencode", "provider-limits.json"));
                add(Path.Combine(Paths.Home, ".config", "opencode", "provider-limits.json"));
            }
            List<string> existing = new List<string>();
            foreach (string f in files) { try { if (File.Exists(f)) existing.Add(f); } catch { } }
            return existing;
        }

        void ClearProviderLimits(string providerID)
        {
            if (string.IsNullOrEmpty(providerID)) return;
            long now = Now();
            foreach (string file in LimitFiles())
            {
                try
                {
                    Dictionary<string, object> raw = _js.DeserializeObject(File.ReadAllText(file, Encoding.UTF8)) as Dictionary<string, object>;
                    if (raw == null) continue;
                    if (ToLong(Get(raw, "version")) != 1) continue;
                    object[] providers = AsArr(Get(raw, "providers"));
                    if (providers == null) continue;
                    List<object> keep = new List<object>();
                    foreach (object po in providers)
                    {
                        Dictionary<string, object> p = AsDict(po);
                        bool keepIt = false;
                        if (p != null)
                        {
                            string pid = AsString(Get(p, "providerID"));
                            long until = ToLong(Get(p, "until"));
                            keepIt = !(pid == providerID && until > now);
                        }
                        if (keepIt) keep.Add(po);
                    }
                    if (keep.Count == providers.Length) continue;
                    File.Copy(file, file + ".autowarp-bak", true);
                    raw["providers"] = keep.ToArray();
                    string tmp = file + "." + Process.GetCurrentProcess().Id + ".tmp";
                    File.WriteAllText(tmp, _js.Serialize(raw), Paths.Utf8NoBom);
                    try { File.Replace(tmp, file, null, true); }
                    catch (Exception) { File.Copy(tmp, file, true); try { File.Delete(tmp); } catch { } }
                    int removed = providers.Length - keep.Count;
                    Logger.Write("trava de espera removida em " + file + " (provedor " + providerID + ", " + removed + " registro(s))");
                }
                catch (Exception e) { Logger.Write("aviso: não consegui limpar " + file + ": " + e.Message); }
            }
        }

        // ---------- WARP ----------
        static void AddEnv(List<string> list, string name)
        {
            string v = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrEmpty(v)) list.Add(v);
        }

        string FindWarpCli()
        {
            if (!string.IsNullOrEmpty(_cfg.warpCli)) return _cfg.warpCli;
            List<string> roots = new List<string>();
            AddEnv(roots, "ProgramW6432");
            AddEnv(roots, "ProgramFiles");
            roots.Add(@"C:\Program Files");
            roots.Add(@"C:\Program Files (x86)");
            foreach (string root in roots)
            {
                string file = Path.Combine(root, "Cloudflare", "Cloudflare WARP", "warp-cli.exe");
                if (File.Exists(file)) return file;
            }
            return "";
        }

        // ---------- proxy de saída (v3) ----------
        static readonly string[] ProxyEnvKeys = new string[] { "HTTP_PROXY", "HTTPS_PROXY", "http_proxy", "https_proxy", "NO_PROXY", "no_proxy" };

        ProxyState Px()
        {
            if (_state.proxy == null) _state.proxy = new ProxyState();
            return _state.proxy;
        }

        bool ShouldSwitchToProxy()
        {
            if (_cfg.strategy == "warp") return false;
            if (_cfg.proxies.Length == 0) return false;
            ProxyState p = Px();
            return p.mode != "proxy" && p.failStreak >= _cfg.warpAttemptsBeforeProxy;
        }

        // Túnel CONNECT com TcpClient/SslStream; devolve o IP de saída pelo ipProbeUrl.
        async Task<TraceInfo> ProbeProxyEgress(string proxyUrl, int timeoutMs, CancellationToken t)
        {
            Uri pu = new Uri(proxyUrl);
            Uri tu = new Uri(_cfg.ipProbeUrl);
            int targetPort = tu.Port > 0 ? tu.Port : (tu.Scheme == Uri.UriSchemeHttps ? 443 : 80);
            bool targetTls = tu.Scheme == Uri.UriSchemeHttps;
            int proxyPort = pu.Port > 0 ? pu.Port : (pu.Scheme == Uri.UriSchemeHttps ? 443 : 80);
            bool proxyTls = pu.Scheme == Uri.UriSchemeHttps;

            System.Net.Sockets.TcpClient client = new System.Net.Sockets.TcpClient();
            Stream stream = null;
            try
            {
                using (CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(t))
                {
                    cts.CancelAfter(timeoutMs);
                    await client.ConnectAsync(pu.Host, proxyPort).ConfigureAwait(false);
                    stream = client.GetStream();
                    if (proxyTls)
                    {
                        SslStream tlsStream = new SslStream(stream, false, delegate { return true; });
                        await tlsStream.AuthenticateAsClientAsync(pu.Host).ConfigureAwait(false);
                        stream = tlsStream;
                    }
                    byte[] head = Encoding.ASCII.GetBytes(
                        "CONNECT " + tu.Host + ":" + targetPort + " HTTP/1.1\r\n" +
                        "Host: " + tu.Host + ":" + targetPort + "\r\n" +
                        (!string.IsNullOrEmpty(pu.UserInfo) ? "Proxy-Authorization: Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(Uri.UnescapeDataString(pu.UserInfo))) + "\r\n" : "") +
                        "\r\n");
                    await stream.WriteAsync(head, 0, head.Length, cts.Token).ConfigureAwait(false);
                    string response = "";
                    byte[] buf = new byte[4096];
                    while (response.IndexOf("\r\n\r\n", StringComparison.Ordinal) < 0)
                    {
                        int n = await stream.ReadAsync(buf, 0, buf.Length, cts.Token).ConfigureAwait(false);
                        if (n <= 0) break;
                        response += Encoding.ASCII.GetString(buf, 0, n);
                        if (response.Length > 32768) break;
                    }
                    Match m = Regex.Match(response, @"^HTTP/\d\.\d (\d{3})");
                    int status = m.Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
                    if (status != 200) throw new Exception("proxy recusou o CONNECT (HTTP " + status + ")");

                    Stream tunnel = stream;
                    if (targetTls)
                    {
                        SslStream tlsStream2 = new SslStream(tunnel, false, delegate { return true; });
                        await tlsStream2.AuthenticateAsClientAsync(tu.Host).ConfigureAwait(false);
                        stream = tlsStream2;
                    }
                    string req = "GET " + tu.PathAndQuery + " HTTP/1.1\r\nHost: " + tu.Host + "\r\ncache-control: no-cache\r\nConnection: close\r\n\r\n";
                    byte[] reqBytes = Encoding.ASCII.GetBytes(req);
                    await stream.WriteAsync(reqBytes, 0, reqBytes.Length, cts.Token).ConfigureAwait(false);
                    StringBuilder body = new StringBuilder();
                    long deadline = Now() + timeoutMs;
                    byte[] rb = new byte[8192];
                    while (Now() < deadline)
                    {
                        int n;
                        try { n = await stream.ReadAsync(rb, 0, rb.Length, cts.Token).ConfigureAwait(false); }
                        catch { break; }
                        if (n <= 0) break;
                        body.Append(Encoding.UTF8.GetString(rb, 0, n));
                        if (body.Length > 262144) break;
                    }
                    string text = body.ToString();
                    string ip = null;
                    string warp = "";
                    foreach (string rawLine in text.Split('\n'))
                    {
                        string line = rawLine.TrimEnd('\r');
                        int i = line.IndexOf('=');
                        if (i <= 0) continue;
                        string k = line.Substring(0, i);
                        string v = line.Substring(i + 1);
                        if (k == "ip") ip = v;
                        else if (k == "warp") warp = v;
                    }
                    if (string.IsNullOrEmpty(ip)) throw new Exception("resposta da verificação de IP via proxy sem campo ip");
                    string w = warp.ToLowerInvariant();
                    return new TraceInfo { IP = ip, Warp = w == "on" || w == "plus" };
                }
            }
            finally
            {
                try { if (stream != null) stream.Dispose(); } catch { }
                try { client.Close(); } catch { }
            }
        }

        static Dictionary<string, object> ProxyEnvPatch(string proxyUrl)
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["HTTP_PROXY"] = proxyUrl;
            d["HTTPS_PROXY"] = proxyUrl;
            d["http_proxy"] = proxyUrl;
            d["https_proxy"] = proxyUrl;
            d["NO_PROXY"] = "127.0.0.1,localhost,::1";
            d["no_proxy"] = "127.0.0.1,localhost,::1";
            return d;
        }

        // Grava/remove o campo env no service*.json (o de config é o que vale; o de state
        // é reescrito pelo próprio servidor a cada boot). Retorna true se mudou.
        bool WriteServiceEnv(string file, Dictionary<string, object> patch)
        {
            try
            {
                Dictionary<string, object> j = _js.DeserializeObject(File.ReadAllText(file, Encoding.UTF8)) as Dictionary<string, object>;
                if (j == null) return false;
                Dictionary<string, object> env = AsDict(Get(j, "env"));
                Dictionary<string, object> copy = new Dictionary<string, object>(StringComparer.Ordinal);
                if (env != null) foreach (KeyValuePair<string, object> kv in env) copy[kv.Key] = kv.Value;
                string before = _js.Serialize(copy);
                if (patch != null) foreach (KeyValuePair<string, object> kv in patch) copy[kv.Key] = kv.Value;
                else foreach (string k in ProxyEnvKeys) copy.Remove(k);
                if (_js.Serialize(copy) == before) return false;
                if (copy.Count == 0) j.Remove("env"); else j["env"] = copy;
                string tmp = file + "." + Process.GetCurrentProcess().Id + ".autowarp.tmp";
                File.WriteAllText(tmp, _js.Serialize(j), Paths.Utf8NoBom);
                try { File.Replace(tmp, file, null, true); }
                catch (Exception) { File.Copy(tmp, file, true); try { File.Delete(tmp); } catch { } }
                return true;
            }
            catch (Exception e)
            {
                Logger.Write("aviso: não consegui gravar env em " + file + ": " + e.Message);
                return false;
            }
        }

        struct AppCli
        {
            public string Name;
            public string Cli;
        }

        List<AppCli> FindServiceClis()
        {
            List<AppCli> outList = new List<AppCli>();
            string root = Path.Combine(Paths.LocalAppData, "Programs");
            string[] dirs;
            try { dirs = Directory.GetDirectories(root); } catch { return outList; }
            foreach (string dir in dirs)
            {
                string cli = Path.Combine(dir, "electron", "resources", "opencode-cli.exe");
                if (File.Exists(cli)) outList.Add(new AppCli { Name = Path.GetFileName(dir), Cli = cli });
            }
            return outList;
        }

        string PickCliForServiceFile(string file, List<AppCli> clis)
        {
            if (clis.Count == 0) return null;
            string baseName = Path.GetFileName(file);
            Match m = Regex.Match(baseName, @"^service[-_]?(.*)\.json$", RegexOptions.IgnoreCase);
            string suffix = m.Success && m.Groups[1].Value.Length > 0 ? m.Groups[1].Value.ToLowerInvariant() : "";
            if (suffix.Length > 0)
            {
                foreach (AppCli c in clis)
                    if (c.Name.ToLowerInvariant().Contains(suffix)) return c.Cli;
            }
            return clis.Count == 1 ? clis[0].Cli : null;
        }

        async Task<bool> CliRun(string cli, string args, int timeoutMs, CancellationToken t)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = cli;
                psi.Arguments = args;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                using (Process proc = new Process())
                {
                    proc.StartInfo = psi;
                    proc.Start();
                    long deadline = Now() + timeoutMs;
                    while (!proc.WaitForExit(200))
                    {
                        if (t.IsCancellationRequested) { try { proc.Kill(); } catch { } return false; }
                        if (Now() > deadline) { try { proc.Kill(); } catch { } return false; }
                    }
                    return proc.ExitCode == 0;
                }
            }
            catch { return false; }
        }

        // Escreve o env em todos os service*.json conhecidos e reinicia cada app uma vez.
        async Task<int> ApplyProxyEnv(Dictionary<string, object> patch, string logPrefix, CancellationToken t)
        {
            List<AppCli> clis = FindServiceClis();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> restarted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int files = 0;
            foreach (string file in ListServiceCandidates())
            {
                Cand c = CandidateFromFile(file);
                if (c == null || seen.Contains(c.Origin)) continue;
                seen.Add(c.Origin);
                if (WriteServiceEnv(file, patch))
                {
                    files++;
                    Logger.Write(logPrefix + ": env de proxy gravado em " + file);
                }
                string cli = PickCliForServiceFile(file, clis);
                if (cli != null && !restarted.Contains(cli))
                {
                    restarted.Add(cli);
                    string appName = "?";
                    foreach (AppCli ac in clis) if (ac.Cli == cli) { appName = ac.Name; break; }
                    bool ok = await CliRun(cli, "service restart", 40000, t).ConfigureAwait(false);
                    Logger.Write(logPrefix + ": serviço reiniciado via " + appName + (ok ? "" : " (com erro no comando)"));
                }
            }
            if (files == 0) Logger.Write(logPrefix + ": nenhum service*.json encontrado para gravar o env");
            return files;
        }

        async Task<bool> SwitchToProxy(string tag, CancellationToken t)
        {
            ProxyState p = Px();
            p.failStreak = 0;
            if (_cfg.proxies.Length == 0) { Logger.Write("sem proxies configurados; continuando no WARP"); return false; }
            string url = _cfg.proxies[p.idx % _cfg.proxies.Length];
            p.idx = (p.idx + 1) % Math.Max(1, _cfg.proxies.Length);
            TraceInfo egress;
            try { egress = await ProbeProxyEgress(url, 10000, t).ConfigureAwait(false); }
            catch (OperationCanceledException) { if (t.IsCancellationRequested) throw new OperationCanceledException(t); throw; }
            catch (Exception e)
            {
                Logger.Write(tag + ": proxy " + url + " sem resposta na verificação (" + e.Message + "); continuando no WARP");
                return false;
            }
            await ApplyProxyEnv(ProxyEnvPatch(url), "proxy", t).ConfigureAwait(false);
            p.mode = "proxy"; p.url = url; p.since = Now(); p.lastLimitAt = Now();
            Logger.Write(tag + ": SAÍDA AGORA VIA PROXY " + url + " (IP de saída " + egress.IP + ")");
            return true;
        }

        async Task SwitchToWarp(string tag, CancellationToken t)
        {
            ProxyState p = Px();
            if (p.mode != "proxy" && p.url.Length == 0) { p.mode = "warp"; return; }
            await ApplyProxyEnv(null, "warp", t).ConfigureAwait(false);
            Logger.Write(tag + ": env de proxy removido; de volta ao WARP");
            p.mode = "warp"; p.url = ""; p.since = 0; p.failStreak = 0;
        }

        async Task ProxyHousekeeping(CancellationToken t)
        {
            ProxyState p = _state.proxy;
            if (p == null || p.mode != "proxy") return;
            if (_cfg.strategy == "proxy") return;
            long idleMs = Now() - (p.lastLimitAt != 0 ? p.lastLimitAt : p.since);
            if (idleMs > _cfg.proxyReturnMinutes * 60000L)
            {
                Logger.Write("nenhum limite há " + (idleMs / 60000) + "min; voltando ao WARP");
                await SwitchToWarp("proxy", t).ConfigureAwait(false);
                ExitState x = Ex();
                x.leg = "warp"; x.failStreak = 0;
            }
        }

        // ---------- v4: pipeline de saída (WARP → clean endpoint → Tor → proxy) ----------
        ExitState Ex()
        {
            if (_state.exit == null) _state.exit = new ExitState();
            return _state.exit;
        }

        static string LegName(string leg)
        {
            if (leg == "warp") return "WARP";
            if (leg == "clean") return "clean endpoint";
            if (leg == "tor") return "Tor";
            if (leg == "proxy") return "proxy";
            return leg;
        }

        int LegThreshold(string leg)
        {
            if (leg == "warp") return _cfg.warpAttemptsBeforeNext;
            if (leg == "clean") return _cfg.cleanAttemptsBeforeNext;
            if (leg == "tor") return _cfg.torAttemptsBeforeNext;
            return int.MaxValue;
        }

        List<string> LegChain()
        {
            if (_cfg.strategy == "proxy") return _cfg.proxies.Length > 0 ? new List<string>(new string[] { "proxy" }) : new List<string>(new string[] { "warp" });
            if (_cfg.strategy == "warp") return new List<string>(new string[] { "warp" });
            List<string> legs = new List<string>();
            legs.Add("warp");
            if (_cfg.cleanEnabled) legs.Add("clean");
            if (_cfg.torEnabled) legs.Add("tor");
            if (_cfg.proxies.Length > 0) legs.Add("proxy");
            return legs;
        }

        // Espelho de compatibilidade: state.proxy sempre descreve a perna proxy (v3).
        ExitState SyncExitLeg()
        {
            ExitState x = Ex();
            ProxyState p = Px();
            if (p.mode == "proxy" && p.url.Length > 0) { if (x.leg != "proxy") { x.leg = "proxy"; x.failStreak = 0; } }
            else if (x.leg == "proxy") { x.leg = "warp"; x.failStreak = 0; }
            if (x.leg != "proxy") { p.mode = "warp"; p.url = ""; }
            return x;
        }

        bool AdvanceLeg(string tag)
        {
            ExitState x = Ex();
            List<string> chain = LegChain();
            int idx = chain.IndexOf(x.leg);
            if (idx < 0 || idx + 1 >= chain.Count) return false;
            string next = chain[idx + 1];
            Logger.Write(tag + ": avançando para " + LegName(next) + " após " + x.failStreak + " tentativa(s) sem progresso em " + LegName(x.leg));
            x.leg = next;
            x.failStreak = 0;
            x.since = Now();
            if (next == "clean") x.cleanIdx = 0;
            return true;
        }

        // ---------- v4: IP queimado ----------
        static string BurnedFile { get { return Path.Combine(Paths.StateDir, "burned.json"); } }

        Dictionary<string, long> BurnedLoad()
        {
            try
            {
                Dictionary<string, object> j = _js.DeserializeObject(File.ReadAllText(BurnedFile, Encoding.UTF8)) as Dictionary<string, object>;
                if (j != null)
                {
                    Dictionary<string, long> map = new Dictionary<string, long>();
                    foreach (KeyValuePair<string, object> kv in j) map[kv.Key] = ToLong(kv.Value);
                    return map;
                }
            }
            catch { }
            return new Dictionary<string, long>();
        }

        void BurnedSave(Dictionary<string, long> map)
        {
            try
            {
                Directory.CreateDirectory(Paths.StateDir);
                Dictionary<string, object> d = new Dictionary<string, object>();
                foreach (KeyValuePair<string, long> kv in map) d[kv.Key] = kv.Value;
                string tmp = BurnedFile + "." + Process.GetCurrentProcess().Id + ".tmp";
                File.WriteAllText(tmp, _js.Serialize(d), Paths.Utf8NoBom);
                try { File.Replace(tmp, BurnedFile, null, true); }
                catch (Exception) { File.Copy(tmp, BurnedFile, true); try { File.Delete(tmp); } catch { } }
            }
            catch (Exception e) { Logger.Write("aviso: não gravei burned.json: " + e.Message); }
        }

        long BurnedTtlMs()
        {
            if (_cfg.burnedTtlMinutes <= 0)
            {
                DateTime now = DateTime.UtcNow;
                DateTime next = new DateTime(now.Year, now.Month, now.Day, 0, 0, 0, DateTimeKind.Utc).AddDays(1);
                return (long)(next - now).TotalMilliseconds;
            }
            return _cfg.burnedTtlMinutes * 60000L;
        }

        bool IsBurned(string ip)
        {
            if (string.IsNullOrEmpty(ip)) return false;
            long exp;
            return BurnedLoad().TryGetValue(ip, out exp) && exp > Now();
        }

        void RecordBurned(string ip, string reason)
        {
            if (string.IsNullOrEmpty(ip)) return;
            Dictionary<string, long> map = BurnedLoad();
            List<string> stale = new List<string>();
            foreach (KeyValuePair<string, long> kv in map) if (!(kv.Value > Now())) stale.Add(kv.Key);
            foreach (string k in stale) map.Remove(k);
            long exp = Now() + BurnedTtlMs();
            map[ip] = exp;
            BurnedSave(map);
            Logger.Write("IP de saída queimado registrado (" + reason + "): " + ip + " (expira " + FmtDateTime(exp) + ")");
        }

        // ---------- v4: Tor portátil ----------
        // Baixa o tor expert bundle (Windows x86_64) da Tor Project, extrai .tar.gz sem
        // ferramentas externas (GzipStream + parser tar próprio) e gira o IP via NEWNYM.
        static readonly string TorVersionsUrl = "https://aus1.torproject.org/torbrowser/update_3/release/downloads.json";
        const string TorFallbackVersion = "14.0.7";
        Process _torProc;

        static string TorDistUrl(string v) { return "https://dist.torproject.org/torbrowser/" + v + "/tor-expert-bundle-windows-x86_64-" + v + ".tar.gz"; }
        static string TorMirrorUrl(string v) { return "https://archive.org/download/tor-expert-bundle-" + v + "/tor-expert-bundle-windows-x86_64-" + v + ".tar.gz"; }

        string TorDir()
        {
            return _cfg.torDirCfg.Length > 0 ? _cfg.torDirCfg : Path.Combine(Paths.LocalAppData, "autowarp", "tor");
        }

        string TorExePath()
        {
            return _cfg.torCli.Length > 0 ? _cfg.torCli : Path.Combine(TorDir(), "tor", "tor.exe");
        }

        string TorHttpProxy() { return "http://127.0.0.1:" + _cfg.torHttpPort; }

        async Task<byte[]> FetchBuffer(string url, int timeoutMs, CancellationToken t)
        {
            using (CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(t))
            {
                cts.CancelAfter(timeoutMs);
                using (HttpResponseMessage res = await _http.GetAsync(url, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false))
                {
                    if (!res.IsSuccessStatusCode) throw new Exception("HTTP " + (int)res.StatusCode + " em " + url);
                    return await res.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                }
            }
        }

        // Parser tar POSIX mínimo (header de 512 bytes; type '0'/'\0' = arquivo, '5' = pasta).
        static List<string> ExtractTarGz(byte[] gz, string destDir)
        {
            List<string> created = new List<string>();
            using (MemoryStream ms = new MemoryStream(gz))
            using (System.IO.Compression.GZipStream gzip = new System.IO.Compression.GZipStream(ms, CompressionMode.Decompress))
            using (MemoryStream tar = new MemoryStream())
            {
                gzip.CopyTo(tar);
                byte[] data = tar.ToArray();
                int off = 0;
                while (off + 512 <= data.Length)
                {
                    bool allZero = true;
                    for (int i = 0; i < 512; i++) { if (data[off + i] != 0) { allZero = false; break; } }
                    if (allZero) break;
                    string name = Encoding.UTF8.GetString(data, off, 100);
                    int z = name.IndexOf('\0'); if (z >= 0) name = name.Substring(0, z);
                    long size = 0;
                    string sizeStr = Encoding.UTF8.GetString(data, off + 124, 12).Trim('\0', ' ');
                    if (sizeStr.Length > 0) { try { size = Convert.ToInt64(sizeStr, 8); } catch { size = 0; } }
                    char type = (char)data[off + 156];
                    string prefix = Encoding.UTF8.GetString(data, off + 345, 155);
                    int pz = prefix.IndexOf('\0'); if (pz >= 0) prefix = prefix.Substring(0, pz);
                    string rel = (prefix.Length > 0 ? prefix + "/" : "") + name;
                    int dataStart = off + 512;
                    off = dataStart + (int)Math.Ceiling(size / 512.0) * 512;
                    if (rel.Length == 0 || rel.Contains("..") || Path.IsPathRooted(rel)) continue;
                    string outPath = Path.Combine(destDir, rel.Replace('/', Path.DirectorySeparatorChar));
                    if (type == '5') { Directory.CreateDirectory(outPath); continue; }
                    if (type == '0' || type == '\0' || type == (char)0)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(outPath));
                        byte[] content = new byte[size];
                        Array.Copy(data, dataStart, content, 0, size);
                        File.WriteAllBytes(outPath, content);
                        created.Add(outPath);
                    }
                }
            }
            return created;
        }

        async Task<string> EnsureTorBinary(CancellationToken t)
        {
            string exe = TorExePath();
            if (File.Exists(exe)) return exe;
            if (_cfg.torCli.Length > 0) throw new Exception("torCli configurado não existe: " + exe);
            string dir = TorDir();
            string version = TorFallbackVersion;
            try
            {
                byte[] meta = await FetchBuffer(TorVersionsUrl, 20000, t).ConfigureAwait(false);
                Dictionary<string, object> j = _js.DeserializeObject(Encoding.UTF8.GetString(meta)) as Dictionary<string, object>;
                if (j != null) { string v = AsString(Get(j, "version")); if (!string.IsNullOrEmpty(v)) version = v; }
            }
            catch (Exception e)
            {
                if (t.IsCancellationRequested) throw new OperationCanceledException(t);
                Logger.Write("aviso: não li a versão atual do Tor (" + e.Message + "); usando " + version);
            }
            string[] urls = new string[] { TorDistUrl(version), TorMirrorUrl(version), TorDistUrl(TorFallbackVersion) };
            foreach (string url in urls)
            {
                try
                {
                    Logger.Write("baixando Tor portátil: " + url);
                    byte[] gzBuf = await FetchBuffer(url, 120000, t).ConfigureAwait(false);
                    List<string> files = ExtractTarGz(gzBuf, dir);
                    string exeCreated = null;
                    foreach (string f in files) { if (string.Equals(Path.GetFileName(f), "tor.exe", StringComparison.OrdinalIgnoreCase)) { exeCreated = f; break; } }
                    if (exeCreated == null) throw new Exception("arquivo tor.exe não veio no pacote");
                    Logger.Write("Tor portátil instalado em " + Path.GetDirectoryName(exeCreated));
                    return exeCreated;
                }
                catch (Exception e)
                {
                    if (t.IsCancellationRequested) throw new OperationCanceledException(t);
                    Logger.Write("aviso: download do Tor falhou (" + e.Message + "); tento o próximo espelho");
                }
            }
            throw new Exception("não consegui baixar o Tor portátil (nenhum espelho respondeu)");
        }

        bool PortOpen(int port)
        {
            try
            {
                using (System.Net.Sockets.TcpClient c = new System.Net.Sockets.TcpClient())
                {
                    IAsyncResult r = c.BeginConnect("127.0.0.1", port, null, null);
                    if (!r.AsyncWaitHandle.WaitOne(800)) return false;
                    c.EndConnect(r);
                    return true;
                }
            }
            catch { return false; }
        }

        // Dá preferência a um Tor já rodando (Tor Browser usa 9151); senão, spawn do portável.
        async Task<int> GetTorControlPort(CancellationToken t)
        {
            if (PortOpen(_cfg.torControlPortNum)) return _cfg.torControlPortNum;
            if (PortOpen(9151)) return 9151;
            string exe = await EnsureTorBinary(t).ConfigureAwait(false);
            string dir = TorDir();
            string dataDir = Path.Combine(dir, "data");
            Directory.CreateDirectory(dataDir);
            string logFile = Path.Combine(dir, "tor.log");
            try { if (_torProc != null) { try { _torProc.Kill(); } catch { } _torProc.Dispose(); _torProc = null; } } catch { }
            List<string> args = new List<string>();
            if (_cfg.torArgs != null) foreach (string a in _cfg.torArgs) args.Add(QuoteArg(a));
            args.Add(QuoteArg("--SocksPort")); args.Add(QuoteArg("127.0.0.1:" + _cfg.torSocksPort));
            args.Add(QuoteArg("--ControlPort")); args.Add(QuoteArg("127.0.0.1:" + _cfg.torControlPortNum));
            args.Add(QuoteArg("--HTTPPort")); args.Add(QuoteArg("127.0.0.1:" + _cfg.torHttpPort));
            args.Add(QuoteArg("--CookieAuthentication")); args.Add(QuoteArg("0"));
            args.Add(QuoteArg("--DataDirectory")); args.Add(QuoteArg(dataDir));
            args.Add(QuoteArg("--Log")); args.Add(QuoteArg("notice file " + logFile));
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = exe;
            psi.Arguments = string.Join(" ", args.ToArray());
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            _torProc = Process.Start(psi);
            long deadline = Now() + 20000;
            while (Now() < deadline)
            {
                if (t.IsCancellationRequested) throw new OperationCanceledException(t);
                try { _torProc.Refresh(); if (_torProc.HasExited) throw new Exception("tor saiu logo após iniciar (veja " + logFile + ")"); }
                catch (Exception) { throw; }
                if (PortOpen(_cfg.torControlPortNum)) return _cfg.torControlPortNum;
                await SleepInt(400, t).ConfigureAwait(false);
            }
            throw new Exception("o control port do Tor não abriu a tempo (" + logFile + ")");
        }

        // Uma conversa por conexão: manda o comando e espera a linha final 250/5xx.
        void TorControlRound(int port, string cmd, int timeoutMs)
        {
            using (System.Net.Sockets.TcpClient sock = new System.Net.Sockets.TcpClient())
            {
                IAsyncResult r = sock.BeginConnect("127.0.0.1", port, null, null);
                if (!r.AsyncWaitHandle.WaitOne(3000)) throw new Exception("control port do Tor não abriu conexão");
                sock.EndConnect(r);
                using (NetworkStream s = sock.GetStream())
                {
                    byte[] cmdBytes = Encoding.ASCII.GetBytes(cmd + "\r\n");
                    s.Write(cmdBytes, 0, cmdBytes.Length);
                    StringBuilder buf = new StringBuilder();
                    long deadline = Now() + timeoutMs;
                    byte[] rb = new byte[4096];
                    while (Now() < deadline)
                    {
                        if (!s.DataAvailable) { System.Threading.Thread.Sleep(40); continue; }
                        int n = s.Read(rb, 0, rb.Length);
                        if (n <= 0) break;
                        buf.Append(Encoding.UTF8.GetString(rb, 0, n));
                        string text = buf.ToString();
                        string[] parts = text.Split(new string[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
                        string last = parts.Length > 0 ? parts[parts.Length - 1] : "";
                        if (last.Length < 4 || !char.IsDigit(last[0]) || !char.IsDigit(last[1]) || !char.IsDigit(last[2]) || (last[3] != ' ' && last[3] != '-')) continue;
                        if (!last.StartsWith("250")) throw new Exception("control port respondeu " + last);
                        return;
                    }
                    throw new Exception("tempo esgotado no control port do Tor");
                }
            }
        }

        // Rotação de circuito: AUTHENTICATE "" → SIGNAL NEWNYM (~1,2 s até o circuito novo).
        async Task TorSignalNewnym(CancellationToken t)
        {
            int port = await GetTorControlPort(t).ConfigureAwait(false);
            TorControlRound(port, "AUTHENTICATE \"\"", 6000);
            TorControlRound(port, "SIGNAL NEWNYM", 6000);
            await SleepInt(1200, t).ConfigureAwait(false);
        }

        // ---------- v4: pernas da cascata ----------
        // Perna WARP: rotação clássica (reusa troca recente dentro do cooldown) rejeitando IP queimado.
        async Task<string> LegEgressWarp(string tag, CancellationToken t)
        {
            if (_lastRotationAt != 0 && Now() - _lastRotationAt < _cfg.rotateCooldownMs && !IsBurned(_lastRotationIp))
            {
                Logger.Write(tag + ": usando o IP novo recém-trocado (" + _lastRotationIp + ")");
                return _lastRotationIp;
            }
            RotateResult r = await RotateWarp(t).ConfigureAwait(false);
            if (IsBurned(r.IP)) throw new Exception("o WARP reconectou mas caiu no IP queimado " + r.IP);
            _lastRotationAt = Now();
            _lastRotationIp = r.IP;
            _state.stats.rotations++;
            Px().failStreak = 0;
            Logger.Write(tag + ": WARP reconectado com IP novo " + r.IP + " (" + r.Attempts + " reconexão(ões) até mudar)");
            return r.IP;
        }

        static readonly string[] CleanEndpointsDefault = new string[] {
            "162.159.192.1:2408", "162.159.192.2:2408", "162.159.192.3:2408", "162.159.192.4:2408", "162.159.192.5:2408",
            "162.159.193.1:2408", "162.159.193.2:2408", "162.159.193.5:2408", "162.159.193.9:2408", "162.159.193.10:2408",
            "162.159.195.1:2408", "162.159.195.2:2408", "162.159.195.3:2408", "162.159.195.4:2408", "162.159.195.5:2408",
            "188.114.96.1:2408", "188.114.96.2:2408", "188.114.96.3:2408",
            "188.114.97.1:2408", "188.114.97.2:2408", "188.114.97.3:2408",
            "188.114.98.1:2408", "188.114.98.2:2408", "188.114.98.3:2408",
            "188.114.99.1:2408", "188.114.99.2:2408", "188.114.99.3:2408",
        };

        // Perna clean endpoint: troca o endpoint do túnel WARP e valida pelo IP de saída
        // (mudou e não está queimado = limpa). Sem teste de latência (nada confiável no Windows).
        async Task<string> LegEgressClean(string tag, CancellationToken t)
        {
            ExitState x = Ex();
            string[] list = _cfg.cleanEndpoints.Length > 0 ? _cfg.cleanEndpoints : CleanEndpointsDefault;
            string ep = list[x.cleanIdx % list.Length];
            WarpRun(t, 15000, "tunnel", "protocol", "set", "WireGuard");
            WarpRun(t, 15000, "tunnel", "endpoint", "set", ep);
            WarpRun(t, 15000, "tunnel", "rotate-keys");
            WarpRun(t, 15000, "connect");
            await WaitWarp(t, true, 45000).ConfigureAwait(false);
            TraceInfo e = null;
            for (int i = 0; i < 5; i++)
            {
                if (t.IsCancellationRequested) throw new OperationCanceledException(t);
                try { TraceInfo te = await TraceEgress(t, 8000).ConfigureAwait(false); if (te.Warp) { e = te; break; } }
                catch (Exception) { if (t.IsCancellationRequested) throw new OperationCanceledException(t); }
                await SleepInt(800, t).ConfigureAwait(false);
            }
            if (e == null || !e.Warp) throw new Exception("tráfego não saiu pelo túnel WARP com o endpoint " + ep);
            if (e.IP == x.lastEgressIp) throw new Exception("endpoint " + ep + " devolveu o mesmo IP (" + e.IP + ")");
            if (IsBurned(e.IP)) throw new Exception("endpoint " + ep + " caiu no IP queimado " + e.IP);
            x.cleanIdx = (x.cleanIdx + 1) % list.Length;
            _state.stats.rotations++;
            Logger.Write(tag + ": clean endpoint " + ep + " aplicado; IP de saída novo " + e.IP);
            return e.IP;
        }

        // Perna Tor: tor rodando + egresso via HTTP local (a família OpenCode só honra proxy HTTP);
        // rotação = SIGNAL NEWNYM rejeitando IP queimado.
        async Task<string> LegEgressTor(string tag, CancellationToken t)
        {
            string proxyUrl = TorHttpProxy();
            await TorSignalNewnym(t).ConfigureAwait(false);
            TraceInfo e;
            try { e = await ProbeProxyEgress(proxyUrl, 15000, t).ConfigureAwait(false); }
            catch (OperationCanceledException) { if (t.IsCancellationRequested) throw new OperationCanceledException(t); throw; }
            catch (Exception err) { throw new Exception("egresso pelo Tor (" + proxyUrl + ") sem resposta: " + err.Message); }
            if (IsBurned(e.IP)) throw new Exception("o Tor devolveu o IP queimado " + e.IP);
            _state.stats.rotations++;
            Logger.Write(tag + ": egresso via Tor (" + proxyUrl + "; IP de saída " + e.IP + ")");
            return e.IP;
        }

        // Garante um egresso aceitável para a perna atual, avançando na cascata quando ela falha.
        async Task<string> AcquireEgress(string tag, CancellationToken t)
        {
            ExitState x = SyncExitLeg();
            List<string> chain = LegChain();
            if (!chain.Contains(x.leg)) { x.leg = chain[0]; x.failStreak = 0; }
            for (;;)
            {
                if (t.IsCancellationRequested) throw new OperationCanceledException(t);
                // tentativas sem progresso já contadas (limite recorrente) adiantam a perna
                while (x.failStreak >= LegThreshold(x.leg) && AdvanceLeg(tag)) { }
                string leg = x.leg;
                try
                {
                    if (leg == "proxy")
                    {
                        ProxyState p = Px();
                        bool already = p.mode == "proxy" && p.url.Length > 0;
                        if (!already)
                        {
                            bool ok = await SwitchToProxy(tag, t).ConfigureAwait(false);
                            if (!ok) throw new Exception("nenhum proxy disponível");
                        }
                        TraceInfo e;
                        try { e = await ProbeProxyEgress(p.url, 10000, t).ConfigureAwait(false); }
                        catch (Exception err)
                        {
                            if (already)
                            {
                                Logger.Write(tag + ": proxy ativo ficou sem resposta (" + err.Message + "); voltando ao WARP");
                                await SwitchToWarp(tag, t).ConfigureAwait(false);
                                x.leg = "warp"; x.failStreak = 0;
                                continue;
                            }
                            throw;
                        }
                        x.lastEgressIp = e.IP;
                        x.failStreak = 0;
                        Logger.Write(tag + ": usando egresso do proxy " + p.url + " (IP " + e.IP + ")");
                        return e.IP;
                    }
                    string ip = leg == "warp" ? await LegEgressWarp(tag, t).ConfigureAwait(false)
                        : leg == "clean" ? await LegEgressClean(tag, t).ConfigureAwait(false)
                        : await LegEgressTor(tag, t).ConfigureAwait(false);
                    x.lastEgressIp = ip;
                    x.failStreak = 0;
                    return ip;
                }
                catch (OperationCanceledException) { if (t.IsCancellationRequested) throw new OperationCanceledException(t); throw; }
                catch (Exception e)
                {
                    x.failStreak++;
                    x.lastLimitAt = Now();
                    _state.stats.failures++;
                    Logger.Write(tag + ": perna " + LegName(leg) + " sem progresso (" + x.failStreak + "): " + e.Message);
                    if (leg == "proxy" && x.failStreak >= _cfg.warpAttemptsBeforeNext)
                    {
                        Logger.Write(tag + ": proxy segue sem resposta; voltando ao WARP e recomeçando a cascata");
                        await SwitchToWarp(tag, t).ConfigureAwait(false);
                        x.leg = "warp"; x.failStreak = 0;
                        continue;
                    }
                    if (x.failStreak >= LegThreshold(leg))
                    {
                        if (AdvanceLeg(tag)) continue;
                        Logger.Write(tag + ": " + LegName(leg) + " é a última perna da cascata; continuando nela");
                    }
                    await SleepInt(_cfg.rotateFailWaitMs, t).ConfigureAwait(false);
                }
            }
        }

        // Chamado quando um limite volta: registra o IP atual como queimado e conta tentativa.
        ExitState NoteLimitRecurrence(string tag)
        {
            ExitState x = SyncExitLeg();
            x.failStreak++;
            x.lastLimitAt = Now();
            if (x.lastEgressIp.Length > 0) RecordBurned(x.lastEgressIp, "limite recorrente neste IP");
            return x;
        }

        // ---------- v4: verificação de atualização (só avisa; nunca atualiza sozinho) ----------
        static int CmpSemver(string a, string b)
        {
            string[] pa = Regex.Replace(a ?? "", "^v", "", RegexOptions.IgnoreCase).Split(new char[] { '.', '-', '+' });
            string[] pb = Regex.Replace(b ?? "", "^v", "", RegexOptions.IgnoreCase).Split(new char[] { '.', '-', '+' });
            for (int i = 0; i < 3; i++)
            {
                int na = 0, nb = 0;
                if (i < pa.Length) int.TryParse(pa[i], out na);
                if (i < pb.Length) int.TryParse(pb[i], out nb);
                if (na != nb) return na < nb ? -1 : 1;
            }
            return 0;
        }

        async Task<KeyValuePair<string, string>> CheckForUpdate(CancellationToken t)
        {
            string url = Environment.GetEnvironmentVariable("AUTOWARP_UPDATE_URL");
            if (string.IsNullOrEmpty(url)) url = "https://api.github.com/repos/ckfranckk/autowarp/releases/latest";
            using (CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(t))
            {
                cts.CancelAfter(10000);
                using (HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    req.Headers.UserAgent.ParseAdd("autowarp/" + Version);
                    req.Headers.Accept.ParseAdd("application/vnd.github+json");
                    using (HttpResponseMessage res = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false))
                    {
                        if (!res.IsSuccessStatusCode) throw new Exception("HTTP " + (int)res.StatusCode);
                        string text = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                        Dictionary<string, object> j = _js.DeserializeObject(text) as Dictionary<string, object>;
                        string tag = j != null ? (AsString(Get(j, "tag_name")) ?? AsString(Get(j, "name")) ?? "") : "";
                        string html = j != null ? (AsString(Get(j, "html_url")) ?? "") : "";
                        return new KeyValuePair<string, string>(Regex.Replace(tag, "^v", "", RegexOptions.IgnoreCase), html);
                    }
                }
            }
        }

        System.Threading.Timer _updateTimer;

        async Task UpdateCheckRound(CancellationToken t)
        {
            if (!_cfg.updateCheckEnabled) return;
            try
            {
                KeyValuePair<string, string> rel = await CheckForUpdate(t).ConfigureAwait(false);
                ExitState x = Ex();
                x.updateVersion = rel.Key;
                x.updateUrl = rel.Value;
                x.updateCheckedAt = Now();
                if (rel.Key.Length > 0 && CmpSemver(rel.Key, Version) > 0)
                    Logger.Write("atualização disponível: AutoWARP " + rel.Key + " (esta é " + Version + "); baixe em " + rel.Value + " — a atualização nunca é automática");
            }
            catch (OperationCanceledException) { }
            catch (Exception e)
            {
                if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AUTOWARP_UPDATE_URL")))
                    Logger.Write("aviso: verificação de atualização falhou: " + e.Message);
            }
        }

        static string QuoteArg(string s)
        {            if (s == null) return "\"\"";
            if (s.Length > 0 && s.IndexOfAny(new char[] { ' ', '\t', '\n', '\v', '"' }) < 0) return s;
            StringBuilder sb = new StringBuilder("\"");
            int bs = 0;
            foreach (char c in s)
            {
                if (c == '\\') { bs++; continue; }
                if (c == '"')
                {
                    sb.Append('\\', bs * 2 + 1);
                    sb.Append('"');
                    bs = 0;
                    continue;
                }
                if (bs > 0) { sb.Append('\\', bs); bs = 0; }
                sb.Append(c);
            }
            if (bs > 0) sb.Append('\\', bs * 2);
            sb.Append('"');
            return sb.ToString();
        }

        string WarpRun(CancellationToken t, int timeoutMs, params string[] args)
        {
            return WarpRunInternal(t, timeoutMs, true, args);
        }

        string WarpRunInternal(CancellationToken t, int timeoutMs, bool attemptRegistration, params string[] args)
        {
            string cli = FindWarpCli();
            if (cli.Length == 0) throw new Exception("warp-cli.exe não encontrado (Cloudflare WARP instalado?)");
            List<string> all = new List<string>();
            if (_cfg.warpArgs != null) foreach (string a in _cfg.warpArgs) all.Add(QuoteArg(a));
            all.Add("--no-ansi");
            foreach (string a in args) all.Add(QuoteArg(a));

            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = cli;
            psi.Arguments = string.Join(" ", all.ToArray());
            psi.UseShellExecute = false;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.CreateNoWindow = true;
            StringBuilder stdout = new StringBuilder();
            StringBuilder stderr = new StringBuilder();
            using (Process proc = new Process())
            {
                proc.StartInfo = psi;
                proc.OutputDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) stdout.AppendLine(e.Data); };
                proc.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) stderr.AppendLine(e.Data); };
                proc.Start();
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();
                long deadline = Now() + timeoutMs;
                for (;;)
                {
                    if (proc.WaitForExit(100)) break;
                    if (t.IsCancellationRequested) { try { proc.Kill(); } catch { } throw new OperationCanceledException(t); }
                    if (Now() > deadline)
                    {
                        try { proc.Kill(); } catch { }
                        throw new Exception("warp-cli não respondeu em " + (timeoutMs / 1000) + "s");
                    }
                }
                proc.WaitForExit();
                string outStr = stdout.ToString().Trim();
                string errStr = stderr.ToString().Trim();
                if (proc.ExitCode != 0)
                {
                    string detail = errStr.Length > 0 ? errStr : (outStr.Length > 0 ? outStr : ("código " + proc.ExitCode));
                    if (attemptRegistration && (detail.IndexOf("Missing registration", StringComparison.OrdinalIgnoreCase) >= 0 || detail.IndexOf("registration new", StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        try
                        {
                            Logger.Write("WARP: detectado 'Missing registration'; tentando 'warp-cli registration new' automaticamente...");
                            WarpRunInternal(t, 30000, false, "registration", "new");
                            return WarpRunInternal(t, timeoutMs, false, args);
                        }
                        catch (Exception regEx)
                        {
                            Logger.Write("aviso: falha ao registrar WARP automaticamente: " + regEx.Message);
                        }
                    }
                    throw new Exception(Truncate(detail, 300));
                }
                return outStr;
            }
        }

        bool WarpConnected(CancellationToken t)
        {
            try { return Regex.IsMatch(WarpRun(t, 15000, "status"), @"Status update:\s*Connected\b", RegexOptions.IgnoreCase); }
            catch (OperationCanceledException) { throw; }
            catch { return false; }
        }

        async Task SleepInt(long ms, CancellationToken t)
        {
            long deadline = Now() + ms;
            while (true)
            {
                if (t.IsCancellationRequested) throw new OperationCanceledException(t);
                long left = deadline - Now();
                if (left <= 0) return;
                await Task.Delay((int)Math.Min(150, left), t).ConfigureAwait(false);
            }
        }

        async Task WaitWarp(CancellationToken t, bool want, int ms)
        {
            long deadline = Now() + ms;
            for (;;)
            {
                if (t.IsCancellationRequested) throw new OperationCanceledException(t);
                if (WarpConnected(t) == want) return;
                if (Now() > deadline) throw new Exception(want ? "o WARP não conectou a tempo" : "o WARP não desconectou a tempo");
                await SleepInt(500, t).ConfigureAwait(false);
            }
        }

        async Task<TraceInfo> TraceEgress(CancellationToken t, int timeoutMs)
        {
            try
            {
                using (CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(t))
                {
                    cts.CancelAfter(timeoutMs);
                    using (HttpResponseMessage res = await _http.GetAsync(_cfg.ipProbeUrl, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false))
                    {
                        if (!res.IsSuccessStatusCode) throw new Exception("verificação de IP retornou HTTP " + (int)res.StatusCode);
                        string text = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                        string ip = null;
                        string warp = "";
                        foreach (string rawLine in text.Split('\n'))
                        {
                            string line = rawLine.TrimEnd('\r');
                            int i = line.IndexOf('=');
                            if (i <= 0) continue;
                            string k = line.Substring(0, i);
                            string v = line.Substring(i + 1);
                            if (k == "ip") ip = v;
                            else if (k == "warp") warp = v;
                        }
                        if (string.IsNullOrEmpty(ip)) throw new Exception("resposta da verificação de IP sem campo ip");
                        string w = warp.ToLowerInvariant();
                        return new TraceInfo { IP = ip, Warp = w == "on" || w == "plus" };
                    }
                }
            }
            catch (OperationCanceledException)
            {
                if (t.IsCancellationRequested) throw new OperationCanceledException(t);
                throw new Exception("tempo esgotado na verificação de IP");
            }
        }

        async Task<RotateResult> RotateWarp(CancellationToken t)
        {
            string baseIp = "";
            TraceInfo before = null;
            try { before = await TraceEgress(t, 8000).ConfigureAwait(false); baseIp = before.IP; }
            catch (Exception e)
            {
                if (t.IsCancellationRequested) throw new OperationCanceledException(t);
                Logger.Write("aviso: não li o IP atual antes da troca (" + e.Message + ")");
            }

            bool connected = WarpConnected(t);
            if (connected && before != null && !before.Warp && _cfg.ensureTunnelMode)
            {
                try
                {
                    WarpRun(t, 15000, "mode", "warp");
                    Logger.Write("WARP estava conectado sem túnel (modo proxy/DoH); mudei para o modo túnel");
                    try { WarpRun(t, 15000, "disconnect"); await WaitWarp(t, false, 15000).ConfigureAwait(false); } catch (Exception) { if (t.IsCancellationRequested) throw new OperationCanceledException(t); }
                    WarpRun(t, 15000, "connect");
                    await WaitWarp(t, true, 45000).ConfigureAwait(false);
                    connected = true;
                }
                catch (Exception e)
                {
                    if (t.IsCancellationRequested) throw new OperationCanceledException(t);
                    Logger.Write("aviso: não consegui pôr o WARP em modo túnel: " + e.Message);
                }
            }
            if (!connected)
            {
                WarpRun(t, 15000, "connect");
                await WaitWarp(t, true, 45000).ConfigureAwait(false);
            }

            TraceInfo cur = null;
            for (int i = 0; i < 5; i++)
            {
                if (t.IsCancellationRequested) throw new OperationCanceledException(t);
                try { TraceInfo e = await TraceEgress(t, 8000).ConfigureAwait(false); if (e.Warp) { cur = e; break; } }
                catch (Exception) { if (t.IsCancellationRequested) throw new OperationCanceledException(t); }
                await SleepInt(800, t).ConfigureAwait(false);
            }
            if (cur == null) throw new Exception("o tráfego não está saindo pelo WARP depois de conectar");
            if (baseIp.Length == 0 || cur.IP != baseIp) return new RotateResult { IP = cur.IP, Attempts = 0 };

            string last = cur.IP;
            for (int attempt = 1; attempt <= _cfg.maxRotateAttempts; attempt++)
            {
                if (t.IsCancellationRequested) throw new OperationCanceledException(t);
                WarpRun(t, 15000, "disconnect");
                await WaitWarp(t, false, 15000).ConfigureAwait(false);
                WarpRun(t, 15000, "connect");
                await WaitWarp(t, true, 45000).ConfigureAwait(false);

                TraceInfo egress = null;
                string lastErr = null;
                for (int i = 0; i < 5; i++)
                {
                    try
                    {
                        TraceInfo e = await TraceEgress(t, 8000).ConfigureAwait(false);
                        if (e.Warp) { egress = e; break; }
                        lastErr = "tráfego ainda fora do WARP";
                    }
                    catch (Exception ex)
                    {
                        if (t.IsCancellationRequested) throw new OperationCanceledException(t);
                        lastErr = ex.Message;
                    }
                    await SleepInt(800, t).ConfigureAwait(false);
                }
                if (egress == null)
                {
                    Logger.Write("WARP: verificação sem resposta na tentativa " + attempt + " (" + (lastErr ?? "sem detalhe") + ")");
                    await SleepInt(1500, t).ConfigureAwait(false);
                    continue;
                }
                if (egress.IP != baseIp) return new RotateResult { IP = egress.IP, Attempts = attempt };
                last = egress.IP;
                await SleepInt(1000 + attempt * 200, t).ConfigureAwait(false);
            }
            throw new Exception("o WARP reconectou " + _cfg.maxRotateAttempts + " vezes e voltou sempre o mesmo IP (" + last + ")");
        }

        // ---------- continuação ----------
        async Task WaitIdle(Service svc, string sid, int ms, CancellationToken t)
        {
            long deadline = Now() + ms;
            for (;;)
            {
                if (t.IsCancellationRequested) throw new OperationCanceledException(t);
                try
                {
                    ApiResp res = await Api(svc, "GET", "/api/session/" + sid, null, 5000, t).ConfigureAwait(false);
                    if (res.Json != null)
                    {
                        Dictionary<string, object> s = AsDict(Get(AsDict(res.Json), "data"));
                        if (s == null) s = AsDict(res.Json);
                        if (s != null)
                        {
                            Dictionary<string, object> tm = AsDict(Get(s, "time"));
                            long busy = tm != null ? ToLong(Get(tm, "busy")) : 0;
                            long idle = tm != null ? ToLong(Get(tm, "idle")) : 0;
                            if (!(busy > idle)) return;
                        }
                    }
                }
                catch (OperationCanceledException) { if (t.IsCancellationRequested) throw; }
                catch { }
                if (Now() > deadline) return;
                await SleepInt(700, t).ConfigureAwait(false);
            }
        }

        async Task HandleEvent(EventItem ev, CancellationToken t)
        {
            string tag = ev.Svc.Label + " · " + ShortTitle(ev.Title, ev.SessionId);
            string streakKey = ev.Key;
            string providerID = AsString(Get(ev.Model, "providerID"));
            if (string.IsNullOrEmpty(providerID)) providerID = null;
            bool done = false;
            try
            {
                object[] pre = await LatestMessages(ev.Svc, ev.SessionId, 8, t).ConfigureAwait(false);
                if (HasUserAfter(pre, ev.Time))
                {
                    Logger.Write(tag + ": já existe mensagem nova depois do erro; nada a fazer");
                    RecordEvent(ev, "", "ignorado (usuário continuou)");
                    done = true;
                    return;
                }

                ClearProviderLimits(providerID);

                int streak = 0;
                _state.streaks.TryGetValue(streakKey, out streak);
                if (streak > 0)
                {
                    long wait = Math.Min(60000L, 2000L * (long)Math.Pow(2, Math.Min(streak, 5)));
                    Logger.Write(tag + ": limite voltou (" + streak + " continuação(ões) anteriores); aguardando " + (wait / 1000) + "s");
                    await SleepInt(wait, t).ConfigureAwait(false);
                    if (t.IsCancellationRequested) return;
                    // limite recorrente após continuação = IP queimado + tentativa sem progresso
                    NoteLimitRecurrence(tag);
                }
                if (t.IsCancellationRequested) return;
                Ex().lastLimitAt = Now();

                // 3.1) o IP que bateu no limite fica marcado como queimado (só egresso WARP;
                // o IP direto/proxy não é recurso da cascata)
                if (_cfg.strategy != "proxy")
                {
                    try
                    {
                        TraceInfo cur = await TraceEgress(t, 8000).ConfigureAwait(false);
                        if (cur.Warp && cur.IP.Length > 0)
                        {
                            Ex().lastEgressIp = cur.IP;
                            RecordBurned(cur.IP, "limite detectado neste IP");
                        }
                    }
                    catch (OperationCanceledException) { if (t.IsCancellationRequested) return; throw; }
                    catch (Exception) { }
                }

                // 4) egresso novo: cascata v4 (WARP → clean endpoint → Tor → proxy)
                RaiseNotify("Rotacionando IP...", ShortTitle(ev.Title, ev.SessionId), "working");
                string ip = await AcquireEgress(tag, t).ConfigureAwait(false);
                if (t.IsCancellationRequested) return;
                RaiseNotify("IP rotacionado", "Novo IP: " + ip, "ok");
                if (t.IsCancellationRequested) return;

                object[] after;
                try { after = await LatestMessages(ev.Svc, ev.SessionId, 8, t).ConfigureAwait(false); }
                catch (OperationCanceledException) { if (t.IsCancellationRequested) return; throw; }
                catch { after = new object[0]; }
                if (HasUserAfter(after, ev.Time))
                {
                    Logger.Write(tag + ": usuário continuou durante a troca; continuação não enviada");
                    RecordEvent(ev, ip, "ignorado (usuário continuou)");
                    done = true;
                    return;
                }

                long loggedFail = 0;
                for (;;)
                {
                    if (t.IsCancellationRequested) return;
                    await WaitIdle(ev.Svc, ev.SessionId, 20000, t).ConfigureAwait(false);
                    ClearProviderLimits(providerID);
                    try
                    {
                        Dictionary<string, object> payload = new Dictionary<string, object>();
                        payload["text"] = _cfg.continuation;
                        ApiResp res = await Api(ev.Svc, "POST", "/api/session/" + ev.SessionId + "/prompt", _js.Serialize(payload), 20000, t).ConfigureAwait(false);
                        if (res.Ok)
                        {
                            _state.stats.continuations++;
                            _state.streaks[streakKey] = streak + 1;
                            Logger.Write(tag + ": continuação enviada com o IP " + ip);
                            RecordEvent(ev, ip, "continuação enviada");
                            RaiseNotify("Continuação enviada", ShortTitle(ev.Title, ev.SessionId) + " · IP " + ip, "ok");
                            done = true;
                            break;
                        }
                        if (Now() - loggedFail > 30000)
                        {
                            Logger.Write(tag + ": envio recusado (HTTP " + res.Status + " " + Truncate(res.Text ?? "", 140) + "); tento de novo");
                            loggedFail = Now();
                        }
                    }
                    catch (OperationCanceledException) { if (t.IsCancellationRequested) return; throw; }
                    catch (Exception e)
                    {
                        if (Now() - loggedFail > 30000)
                        {
                            Logger.Write(tag + ": envio falhou (" + e.Message + "); tento de novo");
                            loggedFail = Now();
                        }
                    }
                    await SleepInt(5000, t).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e) { Logger.Write(tag + ": erro inesperado ao tratar o limite: " + e.Message); }
            finally
            {
                if (done) _state.handled[ev.Key] = ev.Time;
                _queued.Remove(ev.Qk);
            }
        }

        // ---------- laço principal ----------
        public async Task RunAsync(CancellationToken t)
        {
            _startedAt = Now();
            long lastDiscover = 0;
            long cfgMtime = 0;
            try { cfgMtime = (long)(File.GetLastWriteTimeUtc(Paths.ConfigFile) - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds; } catch { }
            Logger.Write("AutoWARP " + Version + " iniciado (pid " + Process.GetCurrentProcess().Id + ")");
            if (_state.proxy != null && _state.proxy.mode == "proxy" && _state.proxy.url.Length > 0)
                Logger.Write("proxy ativo do ciclo anterior: " + _state.proxy.url);
            SyncExitLeg();
            if (_cfg.updateCheckEnabled && _updateTimer == null)
            {
                int hours = Math.Max(1, _cfg.updateCheckIntervalHours);
                CancellationToken tCaptured = t;
                TimerCallback tick = delegate
                {
                    try { UpdateCheckRound(tCaptured).Wait(15000); } catch { }
                };
                _updateTimer = new System.Threading.Timer(tick, null, 0, hours * 3600000L);
            }
            try
            {
                while (!t.IsCancellationRequested)
                {
                    // recarga quente da config (o painel do tray grava o config.json)
                    long mt = 0;
                    try { mt = (long)(File.GetLastWriteTimeUtc(Paths.ConfigFile) - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds; } catch { }
                    if (mt != 0 && cfgMtime != 0 && mt != cfgMtime)
                    {
                        cfgMtime = mt;
                        string prevStrategy = _cfg.strategy;
                        ReloadConfig();
                        Logger.Write("config recarregada (strategy=" + _cfg.strategy + ", proxies=" + _cfg.proxies.Length + ", tentativas=" + _cfg.warpAttemptsBeforeNext + ", retorno=" + _cfg.proxyReturnMinutes + "min, clean=" + (_cfg.cleanEnabled ? "on" : "off") + ", tor=" + (_cfg.torEnabled ? "on" : "off") + ")");
                        ProxyState p = Px();
                        if (p.mode == "proxy" && (_cfg.strategy == "warp" || (_cfg.strategy == "warp-then-proxy" && _cfg.proxies.Length == 0)))
                        {
                            Logger.Write("strategy nova não usa mais proxy; voltando ao WARP");
                            await SwitchToWarp("proxy", t).ConfigureAwait(false);
                        }
                        else if (prevStrategy != "proxy" && _cfg.strategy == "proxy" && _cfg.proxies.Length > 0 && p.mode != "proxy")
                        {
                            await SwitchToProxy("proxy", t).ConfigureAwait(false);
                        }
                    }

                    try { await ProxyHousekeeping(t).ConfigureAwait(false); }
                    catch (Exception e) { if (t.IsCancellationRequested) throw new OperationCanceledException(t); Logger.Write("aviso: housekeeping do proxy falhou: " + e.Message); }
                    SyncExitLeg();

                    long now = Now();
                    if (now - lastDiscover > _cfg.discoveryTtlMs)
                    {
                        try
                        {
                            Dictionary<string, Service> next = await Discover(t).ConfigureAwait(false);
                            foreach (Service s in next.Values)
                            {
                                if (!_services.ContainsKey(s.Origin))
                                    Logger.Write("serviço vigiado: " + s.Label + " v" + s.Version + " em " + s.Origin + " (" + MakeRelative(Paths.Home, s.File) + ")");
                            }
                            foreach (string o in _services.Keys.ToList())
                                if (!next.ContainsKey(o)) Logger.Write("serviço saiu: " + o);
                            _services.Clear();
                            foreach (KeyValuePair<string, Service> kv in next) _services[kv.Key] = kv.Value;
                            List<StateService> list = new List<StateService>();
                            foreach (Service s in _services.Values) list.Add(new StateService { label = s.Label, origin = s.Origin, version = s.Version });
                            _state.services = list;
                            WatchedServices = _services.Count;
                            lastDiscover = now;
                            RaiseStatus();
                        }
                        catch (Exception e)
                        {
                            if (t.IsCancellationRequested) throw new OperationCanceledException(t);
                            Logger.Write("erro na descoberta de serviços: " + e.Message);
                        }
                    }

                    try { await Scan(t).ConfigureAwait(false); }
                    catch (Exception e)
                    {
                        if (t.IsCancellationRequested) throw new OperationCanceledException(t);
                        Logger.Write("erro na varredura: " + e.Message);
                    }

                    while (_queue.Count > 0 && !t.IsCancellationRequested)
                    {
                        EventItem ev = _queue.Dequeue();
                        await HandleEvent(ev, t).ConfigureAwait(false);
                    }

                    _state.heartbeat = Now();
                    long cutoff = Now() - 30L * 86400000L;
                    List<string> stale = new List<string>();
                    foreach (KeyValuePair<string, long> kv in _state.handled) if (!(kv.Value > cutoff)) stale.Add(kv.Key);
                    foreach (string k in stale) _state.handled.Remove(k);
                    SaveState();
                    await SleepInt(_cfg.pollMs, t).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { Logger.Write("erro inesperado no vigia: " + e.Message); }
        }
    }

    // Aviso pequeno no canto inferior direito da tela: aparece só quando há algo para
    // mostrar (troca de IP iniciada/concluída, erro etc.) e some sozinho. Não rouba foco.
    internal sealed class ToastForm : Form
    {
        const int WS_EX_NOACTIVATE = 0x08000000;
        const int WS_EX_TOOLWINDOW = 0x00000080;

        readonly System.Windows.Forms.Timer _timer;
        readonly Font _titleFont;
        readonly Font _subFont;
        string _title = "";
        string _sub = "";
        Color _accent = Color.FromArgb(56, 189, 248);
        int _phase; // 0 oculto, 1 aparecendo, 2 visível, 3 sumindo
        double _opacity;
        long _expiresAt;
        int _accentWidth = 5;
        Rectangle _titleRect;
        Rectangle _subRect;

        public ToastForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            ControlBox = false;
            MinimizeBox = false;
            MaximizeBox = false;
            Text = "AutoWARP";
            Cursor = Cursors.Hand;
            BackColor = Color.FromArgb(27, 28, 32);
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            _titleFont = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            _subFont = new Font("Segoe UI", 8.5f, FontStyle.Regular);
            _timer = new System.Windows.Forms.Timer();
            _timer.Interval = 33;
            _timer.Tick += delegate { OnTick(); };
            _phase = 0;
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
                return cp;
            }
        }

        static long NowMs()
        {
            return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
        }

        static float DpiScale()
        {
            try
            {
                using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) return g.DpiX / 96f;
            }
            catch { return 1f; }
        }

        public void ShowToast(string title, string sub, string kind)
        {
            _title = title ?? "";
            _sub = sub ?? "";
            string k = (kind ?? "info").ToLowerInvariant();
            int ms;
            if (k == "ok") { _accent = Color.FromArgb(34, 197, 94); ms = 4000; }
            else if (k == "err" || k == "error") { _accent = Color.FromArgb(239, 68, 68); ms = 5000; }
            else if (k == "working") { _accent = Color.FromArgb(56, 189, 248); ms = 120000; }
            else { _accent = Color.FromArgb(245, 158, 11); ms = 3500; }
            _expiresAt = NowMs() + ms;

            LayoutToast();
            bool wasVisible = Visible && _phase != 0;
            if (!wasVisible) { _opacity = 0; Opacity = 0; }
            if (!Visible) Show();
            _phase = _opacity >= 1.0 ? 2 : 1;
            Invalidate();
            _timer.Start();
        }

        public void HideToast()
        {
            _phase = 0;
            try { _timer.Stop(); } catch { }
            try { Opacity = 0; } catch { }
            if (Visible) Hide();
        }

        void LayoutToast()
        {
            float s = DpiScale();
            int accentW = Math.Max(3, (int)Math.Round(5f * s));
            int padX = Math.Max(8, (int)Math.Round(13f * s));
            int padY = Math.Max(6, (int)Math.Round(9f * s));
            int gap = Math.Max(1, (int)Math.Round(2f * s));
            int maxText = Math.Max(120, (int)Math.Round(330f * s));
            int minWidth = Math.Max(150, (int)Math.Round(200f * s));

            Size ts = string.IsNullOrEmpty(_title) ? Size.Empty : TextRenderer.MeasureText(_title, _titleFont, new Size(4000, 1000), TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            Size ss = string.IsNullOrEmpty(_sub) ? Size.Empty : TextRenderer.MeasureText(_sub, _subFont, new Size(4000, 1000), TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            int textW = Math.Max(ts.Width, ss.Width);
            if (textW > maxText) textW = maxText;
            int width = accentW + padX * 2 + textW;
            if (width < minWidth) width = minWidth;

            int titleH = string.IsNullOrEmpty(_title) ? 0 : ts.Height;
            int subH = string.IsNullOrEmpty(_sub) ? 0 : ss.Height;
            int height = padY * 2 + titleH + (subH > 0 ? gap + subH : 0);
            int minHeight = (int)Math.Round(32f * s);
            if (height < minHeight) height = minHeight;

            _accentWidth = accentW;
            int x = accentW + padX;
            int y = padY;
            int w = width - accentW - padX * 2;
            _titleRect = new Rectangle(x, y, Math.Max(0, w), titleH);
            y += titleH + (subH > 0 ? gap : 0);
            _subRect = new Rectangle(x, y, Math.Max(0, w), subH);

            Size = new Size(width, height);
            Screen sc = Screen.PrimaryScreen;
            Rectangle wa = sc != null ? sc.WorkingArea : new Rectangle(0, 0, 1280, 720);
            int margin = Math.Max(8, (int)Math.Round(12f * s));
            Location = new Point(wa.Right - width - margin, wa.Bottom - height - margin);
        }

        void OnTick()
        {
            if (_phase == 1)
            {
                _opacity += 0.22;
                if (_opacity >= 1.0) { _opacity = 1.0; _phase = 2; }
                try { Opacity = _opacity; } catch { }
            }
            else if (_phase == 2)
            {
                if (NowMs() >= _expiresAt) _phase = 3;
            }
            else if (_phase == 3)
            {
                _opacity -= 0.18;
                if (_opacity <= 0)
                {
                    _opacity = 0;
                    try { Opacity = 0; } catch { }
                    _phase = 0;
                    try { _timer.Stop(); } catch { }
                    Hide();
                }
                else { try { Opacity = _opacity; } catch { } }
            }
            else
            {
                try { _timer.Stop(); } catch { }
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            Rectangle r = ClientRectangle;
            using (SolidBrush bg = new SolidBrush(BackColor)) g.FillRectangle(bg, r);
            using (Pen p = new Pen(Color.FromArgb(58, 60, 66))) g.DrawRectangle(p, 0, 0, r.Width - 1, r.Height - 1);
            using (SolidBrush ac = new SolidBrush(_accent)) g.FillRectangle(ac, 0, 0, _accentWidth, r.Height);
            if (_titleRect.Width > 0 && _titleRect.Height > 0)
                TextRenderer.DrawText(g, _title, _titleFont, _titleRect, Color.FromArgb(246, 247, 249),
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            if (_subRect.Width > 0 && _subRect.Height > 0)
                TextRenderer.DrawText(g, _sub, _subFont, _subRect, Color.FromArgb(190, 193, 200),
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { _timer.Stop(); _timer.Dispose(); } catch { }
                try { _titleFont.Dispose(); } catch { }
                try { _subFont.Dispose(); } catch { }
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class TrayContext : ApplicationContext
    {
        const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunValueName = "AutoWARP";

        readonly NotifyIcon _tray;
        readonly ContextMenuStrip _menu;
        readonly ToolStripMenuItem _miStatus;
        readonly ToolStripMenuItem _miToggle;
        readonly ToolStripMenuItem _miStartup;
        readonly ToolStripMenuItem _miNotify;
        readonly ToastForm _toast;
        LogForm _logForm;
        readonly Icon _iconOn;
        readonly Icon _iconOff;
        readonly JavaScriptSerializer _js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        readonly Engine _engine;
        readonly Control _anchor;
        CancellationTokenSource _cts;
        Task _worker;
        volatile bool _enabled;
        bool _notifyEnabled;
        bool _exiting;

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        static extern bool DestroyIcon(IntPtr handle);

        public TrayContext()
        {
            Logger.Dir = Paths.StateDir;
            _anchor = new Control();
            _anchor.CreateControl();

            AppConfig cfg = AppConfig.Load(Paths.ConfigFile, _js);
            _engine = new Engine(cfg, LoadState());
            _engine.Notify += OnEngineNotify;
            _engine.StatusChanged += OnEngineStatus;
            _notifyEnabled = LoadNotifyPref(true);
            _toast = new ToastForm();
            _toast.Click += delegate { HideToast(); OpenLog(); };

            Icon exeIcon = null;
            try { exeIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            if (exeIcon == null) exeIcon = SystemIcons.Application;
            _iconOn = (Icon)exeIcon.Clone();
            _iconOff = MakeGrayIcon(_iconOn);

            _menu = new ContextMenuStrip();
            _miStatus = new ToolStripMenuItem("AutoWARP");
            _miStatus.Enabled = false;
            try { _miStatus.Font = new Font(_miStatus.Font, FontStyle.Bold); } catch { }
            _miToggle = new ToolStripMenuItem("Desativar");
            _miToggle.Click += delegate { SetEnabled(!_enabled); };
            ToolStripMenuItem miLog = new ToolStripMenuItem("Abrir log");
            miLog.Click += delegate { OpenLog(); };
            ToolStripMenuItem miCfg = new ToolStripMenuItem("Configurações…");
            miCfg.Click += delegate { OpenConfig(); };
            ToolStripMenuItem miDir = new ToolStripMenuItem("Abrir pasta de dados");
            miDir.Click += delegate { OpenDir(); };
            _miNotify = new ToolStripMenuItem("Mostrar notificações");
            _miNotify.Click += delegate { SetNotifications(!_notifyEnabled); RefreshUi(); };
            _miStartup = new ToolStripMenuItem("Iniciar com o Windows");
            _miStartup.Click += delegate { SetStartup(!IsStartup()); RefreshUi(); };
            ToolStripMenuItem miExit = new ToolStripMenuItem("Sair");
            miExit.Click += delegate { ExitApp(); };
            _menu.Items.Add(_miStatus);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(_miToggle);
            _menu.Items.Add(miCfg);
            _menu.Items.Add(miLog);
            _menu.Items.Add(miDir);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(_miNotify);
            _menu.Items.Add(_miStartup);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(miExit);

            _tray = new NotifyIcon();
            _tray.Icon = _iconOn;
            _tray.Text = "AutoWARP";
            _tray.ContextMenuStrip = _menu;
            _tray.DoubleClick += delegate { SetEnabled(!_enabled); };
            _tray.Visible = true;

            try
            {
                if (IsStartup() && !StartupValueMatches()) SetStartup(true);
            }
            catch { }

            try
            {
                SystemEvents.SessionEnding += delegate(object s, SessionEndingEventArgs e)
                {
                    try
                    {
                        if (_cts != null) _cts.Cancel();
                        _engine.SaveState();
                        Logger.Write("AutoWARP encerrado (logoff)");
                    }
                    catch { }
                };
            }
            catch { }

            SetEnabled(true);
        }

        State LoadState()
        {
            try
            {
                if (File.Exists(Paths.StateFile))
                {
                    State s = _js.Deserialize<State>(File.ReadAllText(Paths.StateFile, Encoding.UTF8));
                    if (s != null && s.version == 1)
                    {
                        if (s.handled == null) s.handled = new Dictionary<string, long>();
                        if (s.streaks == null) s.streaks = new Dictionary<string, int>();
                        if (s.lastEvents == null) s.lastEvents = new List<StateEvent>();
                        if (s.stats == null) s.stats = new StateStats();
                        if (s.services == null) s.services = new List<StateService>();
                        if (s.proxy == null) s.proxy = new ProxyState();
                        return s;
                    }
                }
            }
            catch (Exception e) { Logger.Write("aviso: state.json ilegível, começando limpo: " + e.Message); }
            return new State();
        }

        static Icon MakeGrayIcon(Icon src)
        {
            try
            {
                using (Bitmap bmp = src.ToBitmap())
                using (Bitmap gray = new Bitmap(bmp.Width, bmp.Height, PixelFormat.Format32bppArgb))
                {
                    using (Graphics g = Graphics.FromImage(gray))
                    {
                        ColorMatrix cm = new ColorMatrix(new float[][] {
                            new float[] { 0.30f, 0.30f, 0.30f, 0, 0 },
                            new float[] { 0.59f, 0.59f, 0.59f, 0, 0 },
                            new float[] { 0.11f, 0.11f, 0.11f, 0, 0 },
                            new float[] { 0, 0, 0, 0.55f, 0 },
                            new float[] { 0, 0, 0, 0, 1 } });
                        using (ImageAttributes ia = new ImageAttributes())
                        {
                            ia.SetColorMatrix(cm);
                            g.DrawImage(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height), 0, 0, bmp.Width, bmp.Height, GraphicsUnit.Pixel, ia);
                        }
                    }
                    IntPtr h = gray.GetHicon();
                    try
                    {
                        using (Icon tmp = Icon.FromHandle(h)) return (Icon)tmp.Clone();
                    }
                    finally { DestroyIcon(h); }
                }
            }
            catch { return src; }
        }

        void Ui(Action a)
        {
            try
            {
                if (_exiting) return;
                if (_anchor.InvokeRequired) _anchor.BeginInvoke(a);
                else a();
            }
            catch { }
        }

        void OnEngineNotify(string title, string text, string kind)
        {
            if (Environment.GetEnvironmentVariable("AUTOWARP_NO_BALLOON") == "1") return;
            if (!_notifyEnabled) return;
            Ui(delegate
            {
                if (_exiting || !_notifyEnabled) return;
                try { _toast.ShowToast(title, text, kind); } catch { }
            });
        }

        void HideToast()
        {
            try { _toast.HideToast(); } catch { }
        }

        void SetNotifications(bool on)
        {
            _notifyEnabled = on;
            if (!on) HideToast();
            SaveNotifyPref(on);
        }

        void OnEngineStatus()
        {
            Ui(delegate { RefreshUi(); });
        }

        void RefreshUi()
        {
            if (_exiting) return;
            try
            {
                int n = _engine.WatchedServices;
                string plural = n == 1 ? " serviço" : " serviços";
                _tray.Icon = _enabled ? _iconOn : _iconOff;
                string status = _enabled ? ("AutoWARP ativo — " + n + plural) : "AutoWARP desativado";
                string tip = status;
                if (tip.Length > 63) tip = tip.Substring(0, 63);
                _tray.Text = tip;
                _miStatus.Text = status;
                _miToggle.Text = _enabled ? "Desativar" : "Ativar";
                _miNotify.Checked = _notifyEnabled;
                _miStartup.Checked = IsStartup();
            }
            catch { }
        }

        void SetEnabled(bool on)
        {
            if (_exiting) return;
            bool alreadyOff = !on && _cts == null;
            if (_enabled == on && !alreadyOff) { RefreshUi(); return; }
            _enabled = on;
            if (on) StartWorker(); else StopWorker();
            RefreshUi();
        }

        void StartWorker()
        {
            Task prev = _worker;
            CancellationTokenSource cts = new CancellationTokenSource();
            _cts = cts;
            CancellationToken token = cts.Token;
            _worker = Task.Run(async delegate
            {
                if (prev != null)
                {
                    try { await Task.WhenAny(prev, Task.Delay(3000)).ConfigureAwait(false); } catch { }
                }
                await _engine.RunAsync(token).ConfigureAwait(false);
            });
        }

        void StopWorker()
        {
            CancellationTokenSource cts = _cts;
            _cts = null;
            _worker = null;
            if (cts != null) { try { cts.Cancel(); } catch { } }
            Logger.Write("AutoWARP desativado pelo ícone");
        }

        void ExitApp()
        {
            if (_exiting) return;
            _exiting = true;
            try { if (_cts != null) _cts.Cancel(); } catch { }
            try { if (_worker != null) _worker.Wait(2500); } catch { }
            try { _engine.SaveState(); } catch { }
            Logger.Write("AutoWARP encerrado");
            try { if (_logForm != null && !_logForm.IsDisposed) _logForm.Close(); } catch { }
            try { _tray.Visible = false; _tray.Dispose(); } catch { }
            try { _toast.Dispose(); } catch { }
            try { _menu.Dispose(); } catch { }
            try { _anchor.Dispose(); } catch { }
            ExitThread();
        }

        void OpenConfig()
        {
            Ui(delegate
            {
                try
                {
                    using (ConfigForm f = new ConfigForm(_cfgCurrent()))
                    {
                        f.ShowDialog();
                    }
                }
                catch (Exception e)
                {
                    Logger.Write("aviso: não consegui abrir as configurações: " + e.Message);
                }
            });
        }

        AppConfig _cfgCurrent()
        {
            try { return AppConfig.Load(Paths.ConfigFile, _js); }
            catch { return new AppConfig(); }
        }

        void OpenLog()
        {
            Ui(delegate
            {
                try
                {
                    if (_logForm != null && !_logForm.IsDisposed)
                    {
                        if (_logForm.WindowState == FormWindowState.Minimized) _logForm.WindowState = FormWindowState.Normal;
                        _logForm.ReloadNow();
                        _logForm.Activate();
                        _logForm.BringToFront();
                        return;
                    }
                    LogForm f = new LogForm();
                    _logForm = f;
                    f.FormClosed += delegate { _logForm = null; };
                    f.Show();
                    f.Activate();
                }
                catch (Exception e)
                {
                    Logger.Write("aviso: não consegui abrir o visualizador de log: " + e.Message);
                    OpenDir();
                }
            });
        }

        void OpenDir()
        {
            try
            {
                Directory.CreateDirectory(Paths.StateDir);
                Process.Start("explorer.exe", "\"" + Paths.StateDir + "\"");
            }
            catch { }
        }

        static bool IsStartup()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
                {
                    if (k == null) return false;
                    string v = k.GetValue(RunValueName) as string;
                    return !string.IsNullOrEmpty(v);
                }
            }
            catch { return false; }
        }

        static bool StartupValueMatches()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
                {
                    if (k == null) return false;
                    string v = k.GetValue(RunValueName) as string;
                    return v == "\"" + Application.ExecutablePath + "\"";
                }
            }
            catch { return false; }
        }

        void SetStartup(bool on)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKeyPath))
                {
                    if (k == null) return;
                    if (on) k.SetValue(RunValueName, "\"" + Application.ExecutablePath + "\"");
                    else k.DeleteValue(RunValueName, false);
                }
                Logger.Write(on ? "início com o Windows ligado" : "início com o Windows desligado");
            }
            catch (Exception e) { Logger.Write("aviso: não consegui alterar o início com o Windows: " + e.Message); }
        }

        static string PrefsFile { get { return Path.Combine(Paths.StateDir, "prefs.json"); } }

        bool LoadNotifyPref(bool def)
        {
            try
            {
                if (!File.Exists(PrefsFile)) return def;
                Dictionary<string, object> raw = _js.DeserializeObject(File.ReadAllText(PrefsFile, Encoding.UTF8)) as Dictionary<string, object>;
                if (raw != null)
                {
                    foreach (KeyValuePair<string, object> kv in raw)
                        if (string.Equals(kv.Key, "notifications", StringComparison.OrdinalIgnoreCase) && kv.Value is bool) return (bool)kv.Value;
                }
            }
            catch (Exception e) { Logger.Write("aviso: prefs.json ilegível: " + e.Message); }
            return def;
        }

        void SaveNotifyPref(bool on)
        {
            try
            {
                Dictionary<string, object> raw = new Dictionary<string, object>();
                if (File.Exists(PrefsFile))
                {
                    try { raw = _js.DeserializeObject(File.ReadAllText(PrefsFile, Encoding.UTF8)) as Dictionary<string, object>; } catch { raw = null; }
                    if (raw == null) raw = new Dictionary<string, object>();
                }
                foreach (string k in new List<string>(raw.Keys))
                    if (string.Equals(k, "notifications", StringComparison.OrdinalIgnoreCase)) raw.Remove(k);
                raw["notifications"] = on;
                Directory.CreateDirectory(Paths.StateDir);
                string tmp = PrefsFile + "." + Process.GetCurrentProcess().Id + ".tmp";
                File.WriteAllText(tmp, _js.Serialize(raw), Paths.Utf8NoBom);
                try { File.Replace(tmp, PrefsFile, null, true); }
                catch (Exception) { File.Copy(tmp, PrefsFile, true); try { File.Delete(tmp); } catch { } }
                Logger.Write(on ? "notificações na tela ligadas" : "notificações na tela desligadas");
            }
            catch (Exception e) { Logger.Write("aviso: não consegui salvar prefs.json: " + e.Message); }
        }
    }

    internal static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            bool created;
            using (Mutex mutex = new Mutex(true, @"Local\AutoWarpTray", out created))
            {
                if (!created) return;
                // .NET desta máquina sem SchUseStrongCrypto usa TLS 1.0 por padrão (bloqueado
                // no Windows); sem isso o trace de egresso falha com "não foi possível
                // criar um canal seguro para SSL/TLS" e a troca de IP nunca consegue ler o IP.
                System.Net.ServicePointManager.SecurityProtocol |= System.Net.SecurityProtocolType.Tls12;
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e)
                {
                    try { Logger.Write("erro de interface: " + e.Exception.Message); } catch { }
                };
                AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
                {
                    try { Logger.Write("erro não tratado: " + e.ExceptionObject); } catch { }
                };
                TrayContext ctx = new TrayContext();
                Application.Run(ctx);
            }
        }
    }
}
