// Agent 额度小组件 · Windows 版
// 把 Claude / Gemini（Antigravity）/ ChatGPT（Codex）的剩余额度画成苹果电量风格的圆环，贴在桌面上。
//
// 用 Windows 自带的 .NET Framework 4 编译器（csc.exe）编译，不需要装 Visual Studio 或 Python。
// 只用 C# 5 语法，因为系统自带的 csc 只支持到 C# 5。
//
// 三个查询接口都是非官方的（没有公开文档），随时可能失效，失效时圆环显示“—”，程序不会崩。
//   Claude：读取 %USERPROFILE%\.claude\.credentials.json 里的登录令牌，查询 api.anthropic.com/api/oauth/usage
//   Codex ：读取 %USERPROFILE%\.codex\auth.json（或凭据管理器里的 Codex Auth），查询 chatgpt.com/backend-api/wham/usage
//   agy Claude：调用 agy usage --json，读取 Claude 和 GPT 共享的配额
//   Gemini：找到本机正在运行的 Antigravity 本地服务，只连 127.0.0.1，不对外发请求
// 令牌只在内存里用，不写盘、不打印；只读不改，不刷新令牌。
//
// 数据格式和 Mac 版一样，放在 %USERPROFILE%\.agent-widget\，并同步一份到 iCloud 云盘\AgentWidget\ 给 iPhone 小组件用。

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Net.Security;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace AgentWidget
{
    // ===================== 小型 JSON 读写（不依赖额外的库） =====================
    static class Json
    {
        public static object Parse(string s)
        {
            int i = 0;
            object v = Val(s, ref i);
            return v;
        }

        static void Ws(string s, ref int i)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        }

        static bool Lit(string s, ref int i, string word)
        {
            if (s.Length - i >= word.Length && string.CompareOrdinal(s, i, word, 0, word.Length) == 0)
            {
                i += word.Length;
                return true;
            }
            return false;
        }

        static object Val(string s, ref int i)
        {
            Ws(s, ref i);
            if (i >= s.Length) throw new FormatException("JSON 意外结束");
            char c = s[i];
            if (c == '{')
            {
                var d = new Dictionary<string, object>();
                i++;
                Ws(s, ref i);
                if (s[i] == '}') { i++; return d; }
                while (true)
                {
                    Ws(s, ref i);
                    string k = Str(s, ref i);
                    Ws(s, ref i);
                    if (s[i] != ':') throw new FormatException("缺少冒号");
                    i++;
                    d[k] = Val(s, ref i);
                    Ws(s, ref i);
                    if (s[i] == ',') { i++; continue; }
                    if (s[i] == '}') { i++; return d; }
                    throw new FormatException("缺少逗号");
                }
            }
            if (c == '[')
            {
                var l = new List<object>();
                i++;
                Ws(s, ref i);
                if (s[i] == ']') { i++; return l; }
                while (true)
                {
                    l.Add(Val(s, ref i));
                    Ws(s, ref i);
                    if (s[i] == ',') { i++; continue; }
                    if (s[i] == ']') { i++; return l; }
                    throw new FormatException("缺少逗号");
                }
            }
            if (c == '"') return Str(s, ref i);
            if (Lit(s, ref i, "true")) return true;
            if (Lit(s, ref i, "false")) return false;
            if (Lit(s, ref i, "null")) return null;
            int st = i;
            while (i < s.Length && "+-0123456789.eE".IndexOf(s[i]) >= 0) i++;
            if (st == i) throw new FormatException("无法识别的字符");
            return double.Parse(s.Substring(st, i - st), NumberStyles.Float, CultureInfo.InvariantCulture);
        }

        static string Str(string s, ref int i)
        {
            if (s[i] != '"') throw new FormatException("缺少引号");
            i++;
            var sb = new StringBuilder();
            while (true)
            {
                char c = s[i++];
                if (c == '"') break;
                if (c != '\\') { sb.Append(c); continue; }
                char e = s[i++];
                switch (e)
                {
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'u':
                        sb.Append((char)Convert.ToInt32(s.Substring(i, 4), 16));
                        i += 4;
                        break;
                    default: sb.Append(e); break;
                }
            }
            return sb.ToString();
        }

        public static string Stringify(object o, bool sortKeys)
        {
            var sb = new StringBuilder();
            W(sb, o, sortKeys);
            return sb.ToString();
        }

        static void W(StringBuilder sb, object o, bool sortKeys)
        {
            if (o == null) { sb.Append("null"); return; }
            if (o is string) { Q(sb, (string)o); return; }
            if (o is bool) { sb.Append((bool)o ? "true" : "false"); return; }
            if (o is double || o is float || o is int || o is long || o is decimal)
            {
                double d = Convert.ToDouble(o, CultureInfo.InvariantCulture);
                sb.Append(double.IsNaN(d) || double.IsInfinity(d) ? "null" : d.ToString("R", CultureInfo.InvariantCulture));
                return;
            }
            var dict = o as IDictionary<string, object>;
            if (dict != null)
            {
                sb.Append('{');
                IEnumerable<string> keys = dict.Keys;
                if (sortKeys) keys = keys.OrderBy(k => k, StringComparer.Ordinal);
                bool first = true;
                foreach (string k in keys)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    Q(sb, k);
                    sb.Append(':');
                    W(sb, dict[k], sortKeys);
                }
                sb.Append('}');
                return;
            }
            var list = o as IEnumerable;
            if (list != null)
            {
                sb.Append('[');
                bool first = true;
                foreach (object x in list)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    W(sb, x, sortKeys);
                }
                sb.Append(']');
                return;
            }
            Q(sb, o.ToString());
        }

        static void Q(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u" + ((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        // ---- 取值小工具 ----
        public static object Get(object o, string key)
        {
            var d = o as Dictionary<string, object>;
            object v;
            if (d != null && d.TryGetValue(key, out v)) return v;
            return null;
        }

        public static double? Num(object o)
        {
            if (o is double) return (double)o;
            if (o is int) return (int)o;
            if (o is long) return (long)o;
            var s = o as string;
            double d;
            if (s != null && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return d;
            return null;
        }

        public static string Str(object o)
        {
            return o as string;
        }
    }

    // ===================== 工具 =====================
    static class Util
    {
        static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        public static double Now()
        {
            return (DateTime.UtcNow - Epoch).TotalSeconds;
        }

        public static double? IsoToEpoch(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            s = Regex.Replace(s, @"\.(\d{7})\d+", ".$1");   // 小数秒太长会解析失败
            DateTimeOffset dto;
            if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out dto))
                return (dto.UtcDateTime - Epoch).TotalSeconds;
            return null;
        }

        public static string Countdown(double? t)
        {
            if (t == null) return "";
            int s = (int)Math.Floor(t.Value - Now());
            if (s <= 0) return "已重置";
            int h = s / 3600, m = (s % 3600) / 60;
            if (h >= 24) return (h / 24) + "天" + (h % 24) + "时后";
            if (h > 0) return h + "时" + m + "分后";
            return m + "分后";
        }

        public static string RunProcess(string exe, string args, string stdin, int timeoutMs, out int exitCode, string workingDirectory = null)
        {
            exitCode = -1;
            var psi = new ProcessStartInfo(exe, args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.RedirectStandardInput = stdin != null;
            psi.StandardOutputEncoding = Encoding.UTF8;
            if (workingDirectory != null) psi.WorkingDirectory = workingDirectory;
            using (var p = Process.Start(psi))
            {
                if (stdin != null)
                {
                    p.StandardInput.Write(stdin);
                    p.StandardInput.Close();
                }
                var outTask = p.StandardOutput.ReadToEndAsync();
                p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(timeoutMs))
                {
                    try { p.Kill(); } catch { }
                    return null;
                }
                exitCode = p.ExitCode;
                return outTask.Result;
            }
        }
    }

    // ===================== 数据文件 =====================
    static class Store
    {
        public static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        public static readonly string Dir = Path.Combine(Home, ".agent-widget");

        public static Dictionary<string, object> Load(string name)
        {
            try
            {
                var d = Json.Parse(File.ReadAllText(Path.Combine(Dir, name), Encoding.UTF8)) as Dictionary<string, object>;
                if (d != null) return d;
            }
            catch { }
            return new Dictionary<string, object>();
        }

        // 原子写入，避免小组件读到写了一半的文件
        public static void Save(string name, object o)
        {
            Directory.CreateDirectory(Dir);
            WriteAtomic(Path.Combine(Dir, name), Json.Stringify(o, false));
        }

        public static void WriteAtomic(string path, string text)
        {
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, text, new UTF8Encoding(false));
            try
            {
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            catch
            {
                File.Copy(tmp, path, true);
                File.Delete(tmp);
            }
        }

        static object Strip(object o)
        {
            var d = o as Dictionary<string, object>;
            if (d == null) return o;
            var r = new Dictionary<string, object>();
            foreach (var kv in d)
                if (kv.Key != "updated" && kv.Key != "reset_in_seconds" && kv.Key != "source") r[kv.Key] = Strip(kv.Value);
            return r;
        }

        // 同步一份到 iCloud 云盘（装了 iCloud for Windows 才有这个文件夹），给 iPhone 小组件用。只在数据变化时写
        //   iCloud 云盘\AgentWidget\                       iPhone 上用 Scriptable 的“文件书签”指向这里
        //   iCloud 云盘\iCloud~dk~simonbs~Scriptable\     Scriptable 自己的文件夹（有就顺便写一份）
        public static void SyncICloud()
        {
            string root = Path.Combine(Home, "iCloudDrive");
            if (!Directory.Exists(root)) return;
            var combined = new Dictionary<string, object>();
            combined["claude"] = Load("claude.json");
            combined["gemini"] = Load("gemini.json");
            combined["codex"] = Load("codex.json");
            var targets = new List<string>();
            try
            {
                string dir = Path.Combine(root, "AgentWidget");
                Directory.CreateDirectory(dir);
                targets.Add(dir);
            }
            catch { }
            string scriptable = Path.Combine(root, "iCloud~dk~simonbs~Scriptable");
            if (Directory.Exists(scriptable)) targets.Add(scriptable);
            foreach (string dir in targets)
            {
                try
                {
                    string target = Path.Combine(dir, "agent-usage.json");
                    try
                    {
                        var old = Json.Parse(File.ReadAllText(target, Encoding.UTF8));
                        if (Json.Stringify(Strip(old), true) == Json.Stringify(Strip(combined), true)) continue;
                    }
                    catch { }
                    WriteAtomic(target, Json.Stringify(combined, false));
                }
                catch { }
            }
        }
    }

    // ===================== 凭据管理器（Codex 设成存系统钥匙串时用） =====================
    static class CredStore
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct CREDENTIAL
        {
            public int Flags;
            public int Type;
            public IntPtr TargetName;
            public IntPtr Comment;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
            public int CredentialBlobSize;
            public IntPtr CredentialBlob;
            public int Persist;
            public int AttributeCount;
            public IntPtr Attributes;
            public IntPtr TargetAlias;
            public IntPtr UserName;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool CredEnumerate(string filter, int flags, out int count, out IntPtr credentials);

        [DllImport("advapi32.dll")]
        static extern void CredFree(IntPtr buffer);

        public static List<string> Find(string filter)
        {
            var res = new List<string>();
            int n;
            IntPtr p;
            if (!CredEnumerate(filter, 0, out n, out p)) return res;
            try
            {
                for (int i = 0; i < n; i++)
                {
                    IntPtr cp = Marshal.ReadIntPtr(p, i * IntPtr.Size);
                    var c = (CREDENTIAL)Marshal.PtrToStructure(cp, typeof(CREDENTIAL));
                    if (c.CredentialBlobSize <= 0 || c.CredentialBlob == IntPtr.Zero) continue;
                    var b = new byte[c.CredentialBlobSize];
                    Marshal.Copy(c.CredentialBlob, b, 0, b.Length);
                    bool utf16 = b.Length >= 2 && b[1] == 0;
                    res.Add(utf16 ? Encoding.Unicode.GetString(b) : Encoding.UTF8.GetString(b));
                }
            }
            finally
            {
                CredFree(p);
            }
            return res;
        }
    }

    // ===================== 查询额度 =====================
    class Fetcher
    {
        const double ClaudeInterval = 120;   // Claude 接口每 2 分钟最多查一次（太频繁会被限流）
        const double GeminiInterval = 60;    // 本地服务每分钟最多查一次
        const double CodexInterval = 120;    // ChatGPT 接口每 2 分钟最多查一次
        const double AgyInterval = 300;      // agy 命令每 5 分钟查一次
        const double Backoff = 600;          // 出错（如 429 / 401）后等 10 分钟再试

        public static bool Debug;
        public static readonly string LogPath = Path.Combine(Store.Dir, "debug.log");

        readonly Dictionary<string, double> last = new Dictionary<string, double>();
        readonly Dictionary<string, double> next = new Dictionary<string, double>();
        readonly object gate = new object();
        bool running;
        LocalConn agConn;

        static Fetcher()
        {
            // .NET Framework 默认可能不开 TLS 1.2
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
            // 本地 Antigravity 服务用的是自签名证书：只对 127.0.0.1 放行，其他地址照常校验
            ServicePointManager.ServerCertificateValidationCallback = delegate (object sender, System.Security.Cryptography.X509Certificates.X509Certificate cert, System.Security.Cryptography.X509Certificates.X509Chain chain, SslPolicyErrors errors)
            {
                if (errors == SslPolicyErrors.None) return true;
                var req = sender as HttpWebRequest;
                return req != null && req.RequestUri.Host == "127.0.0.1";
            };
        }

        public static void Log(string s)
        {
            if (!Debug) return;
            try
            {
                Directory.CreateDirectory(Store.Dir);
                File.AppendAllText(LogPath, DateTime.Now.ToString("HH:mm:ss") + "  " + s + Environment.NewLine, new UTF8Encoding(false));
            }
            catch { }
        }

        public void Run(bool force)
        {
            lock (gate)
            {
                if (running) return;
                running = true;
            }
            try
            {
                if (force) { last.Clear(); next.Clear(); }
                if (Due("claude", ClaudeInterval)) Safe("claude", FetchClaude);
                if (Due("gemini", GeminiInterval)) Safe("gemini", FetchGemini);
                if (Due("codex", CodexInterval)) Safe("codex", FetchCodex);
                Store.SyncICloud();
                if (Due("agy", AgyInterval)) Safe("agy", FetchAgy);
            }
            finally
            {
                lock (gate) running = false;
            }
        }

        bool Due(string key, double interval)
        {
            double now = Util.Now(), n, l;
            next.TryGetValue(key, out n);
            last.TryGetValue(key, out l);
            if (now >= n && now - l >= interval)
            {
                last[key] = now;
                return true;
            }
            return false;
        }

        static void Safe(string name, Action a)
        {
            try { a(); }
            catch (Exception e) { Log(name + ": " + e.GetType().Name + " " + e.Message); }
        }

        static string HttpGet(string url, Dictionary<string, string> headers, out int code)
        {
            code = 0;
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.Timeout = 10000;
            req.ReadWriteTimeout = 10000;
            req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            foreach (var kv in headers)
            {
                if (kv.Key == "User-Agent") req.UserAgent = kv.Value;
                else if (kv.Key == "Accept") req.Accept = kv.Value;
                else req.Headers[kv.Key] = kv.Value;
            }
            try
            {
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    code = (int)resp.StatusCode;
                    return sr.ReadToEnd();
                }
            }
            catch (WebException e)
            {
                var r = e.Response as HttpWebResponse;
                if (r != null)
                {
                    code = (int)r.StatusCode;
                    r.Close();
                }
                else
                {
                    Log("  " + e.Status + " " + e.Message);
                }
                return null;
            }
        }

        // ---------------- Claude ----------------
        static string ClaudeToken()
        {
            string dir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
            if (string.IsNullOrEmpty(dir)) dir = Path.Combine(Store.Home, ".claude");
            try
            {
                var o = Json.Parse(File.ReadAllText(Path.Combine(dir, ".credentials.json"), Encoding.UTF8));
                return Json.Str(Json.Get(Json.Get(o, "claudeAiOauth"), "accessToken"));
            }
            catch
            {
                return null;
            }
        }

        static object ClaudeWindow(object w)
        {
            var used = Json.Num(Json.Get(w, "utilization"));
            if (used == null) return null;
            var d = new Dictionary<string, object>();
            d["used_percentage"] = used.Value;
            d["resets_at"] = Util.IsoToEpoch(Json.Str(Json.Get(w, "resets_at")));
            return d;
        }

        void FetchClaude()
        {
            string token = ClaudeToken();
            if (token == null) { Log("claude: 没有找到登录令牌（.claude\\.credentials.json）"); return; }
            var h = new Dictionary<string, string>();
            h["Authorization"] = "Bearer " + token;
            h["anthropic-beta"] = "oauth-2025-04-20";
            h["User-Agent"] = "agent-widget";
            int code;
            string body = HttpGet("https://api.anthropic.com/api/oauth/usage", h, out code);
            if (body == null)
            {
                Log("claude: http " + code + (code == 401 ? "（令牌过期：打开一次 Claude Code 就会续上）" : ""));
                if (code > 0) next["claude"] = Util.Now() + Backoff;
                return;
            }
            var data = Json.Parse(body);
            object five = ClaudeWindow(Json.Get(data, "five_hour"));
            object seven = ClaudeWindow(Json.Get(data, "seven_day"));
            if (five == null && seven == null) { Log("claude: 返回里没有额度数据"); return; }
            var old = Store.Load("claude.json");
            var o = new Dictionary<string, object>();
            o["updated"] = Util.Now();
            o["source"] = "api";
            o["model"] = Json.Get(old, "model");
            o["five_hour"] = five ?? Json.Get(old, "five_hour");
            o["seven_day"] = seven ?? Json.Get(old, "seven_day");
            Store.Save("claude.json", o);
            Log("claude: ok");
        }

        // ---------------- Codex（ChatGPT） ----------------
        static string[] CodexFromBlob(object d)
        {
            var t = Json.Get(d, "tokens");
            string tok = Json.Str(Json.Get(t, "access_token")) ?? Json.Str(Json.Get(t, "accessToken"));
            if (tok == null) return null;
            return new string[] { tok, Json.Str(Json.Get(t, "account_id")) ?? Json.Str(Json.Get(t, "accountId")) };
        }

        static string[] CodexAuth()
        {
            string home = Environment.GetEnvironmentVariable("CODEX_HOME");
            if (string.IsNullOrEmpty(home)) home = Path.Combine(Store.Home, ".codex");
            try
            {
                var r = CodexFromBlob(Json.Parse(File.ReadAllText(Path.Combine(home, "auth.json"), Encoding.UTF8)));
                if (r != null) return r;
            }
            catch { }
            try
            {
                foreach (string blob in CredStore.Find("*Codex Auth*"))
                {
                    try
                    {
                        var r = CodexFromBlob(Json.Parse(blob));
                        if (r != null) return r;
                    }
                    catch { }
                }
            }
            catch { }
            return null;
        }

        void FetchCodex()
        {
            var auth = CodexAuth();
            if (auth == null) { Log("codex: 没有登录 Codex"); return; }
            var h = new Dictionary<string, string>();
            h["Authorization"] = "Bearer " + auth[0];
            h["User-Agent"] = "codex-cli";
            h["Accept"] = "application/json";
            if (auth[1] != null) h["ChatGPT-Account-Id"] = auth[1];
            int code;
            string body = HttpGet("https://chatgpt.com/backend-api/wham/usage", h, out code);
            if (body == null)
            {
                Log("codex: http " + code + (code == 401 ? "（令牌过期：打开一次 Codex 就会续上）" : ""));
                if (code > 0) next["codex"] = Util.Now() + Backoff;
                return;
            }
            var data = Json.Parse(body);
            if (Debug) Store.Save("codex_last_payload.json", data);
            var rl = Json.Get(data, "rate_limit");
            var o = new Dictionary<string, object>();
            o["updated"] = Util.Now();
            o["source"] = "api";
            o["plan"] = Json.Get(data, "plan_type");
            int found = 0;
            // 按窗口长度归类：一天以内算“5 小时”，更长的算“每周”。免费账号可能只有其中一个窗口
            foreach (string key in new string[] { "primary_window", "secondary_window" })
            {
                var w = Json.Get(rl, key);
                var used = Json.Num(Json.Get(w, "used_percent"));
                if (used == null) continue;
                double secs = Json.Num(Json.Get(w, "limit_window_seconds")) ?? 0;
                double? reset = Json.Num(Json.Get(w, "reset_at"));
                if (reset == null)
                {
                    var after = Json.Num(Json.Get(w, "reset_after_seconds"));
                    if (after != null) reset = Util.Now() + after.Value;
                }
                if (reset != null && reset.Value > 1e12) reset = reset.Value / 1000;
                var win = new Dictionary<string, object>();
                win["used_percentage"] = used.Value;
                win["resets_at"] = reset;
                win["window_seconds"] = secs;
                o[secs > 0 && secs <= 86400 ? "five_hour" : "weekly"] = win;
                found++;
            }
            if (found == 0) { Log("codex: 返回里没有 rate_limit"); return; }
            Store.Save("codex.json", o);
            Log("codex: ok, plan " + Json.Get(data, "plan_type"));
        }

        // ---------------- agy（Claude 和 GPT 共享） ----------------
        static string FindAgy()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string installed = Path.Combine(localAppData, "agy", "bin", "agy.exe");
            if (File.Exists(installed)) return installed;

            return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                .Select(dir => dir.Trim().Trim('"'))
                .Where(Path.IsPathRooted)
                .Select(dir => Path.Combine(dir, "agy.exe"))
                .FirstOrDefault(File.Exists);
        }

        static Dictionary<string, object> ParseAgyQuota(object data)
        {
            var quota = new Dictionary<string, object>();
            var groups = Json.Get(Json.Get(Json.Get(data, "command"), "data"), "groups") as List<object>;
            if (groups == null) return quota;

            foreach (object group in groups)
            {
                var buckets = Json.Get(group, "buckets") as List<object>;
                if (buckets == null) continue;
                foreach (object bucket in buckets)
                {
                    string id = Json.Str(Json.Get(bucket, "id"));
                    if (id != "3p-5h" && id != "3p-weekly") continue;
                    double? fraction = Json.Num(Json.Get(bucket, "remaining_fraction"));
                    if (!(fraction >= 0 && fraction <= 1)) continue;

                    var window = new Dictionary<string, object>();
                    window["remaining_fraction"] = fraction.Value;
                    double? reset = Util.IsoToEpoch(Json.Str(Json.Get(bucket, "reset_time")));
                    if (reset > 0) window["reset_epoch"] = reset.Value;
                    quota[id] = window;
                }
            }
            return quota;
        }

        static void FetchAgy()
        {
            string agy = FindAgy();
            int exitCode = -1;
            string output = agy == null ? null : Util.RunProcess(agy, "usage --json", null, 25000, out exitCode, Store.Home);
            object response = null;
            if (exitCode == 0 && !string.IsNullOrWhiteSpace(output))
            {
                try { response = Json.Parse(output); }
                catch (FormatException) { Log("agy: 额度输出的 JSON 格式有误"); }
            }
            var quota = ParseAgyQuota(response);
            Store.Save("agy.json", new Dictionary<string, object> { { "source", "agy" }, { "updated", Util.Now() }, { "quota", quota } });
            Log("agy: " + quota.Count + " 个额度周期，退出码 " + exitCode);
        }

        // ---------------- Gemini（Antigravity 本地服务） ----------------
        class LocalConn
        {
            public int Port;
            public bool Tls;
            public string Token;
        }

        class Candidate
        {
            public int Pid;
            public bool Hub;
            public List<string> Tokens = new List<string>();
            public List<int> Ports = new List<int>();
        }

        const string Svc = "/exa.language_server_pb.LanguageServerService/";
        const string Meta = "{\"metadata\":{\"ideName\":\"antigravity\",\"extensionName\":\"antigravity\",\"locale\":\"en\",\"ideVersion\":\"unknown\"}}";

        static bool Alive(int pid)
        {
            try { Process.GetProcessById(pid); return true; }
            catch { return false; }
        }

        // 新版 Antigravity 会把本地服务的端口和令牌写在 %USERPROFILE%\.gemini\antigravity\daemon\hub_<端口>.json
        static List<Candidate> HubCandidates()
        {
            var res = new List<Candidate>();
            string dir = Path.Combine(Path.Combine(Path.Combine(Store.Home, ".gemini"), "antigravity"), "daemon");
            if (!Directory.Exists(dir)) return res;
            var files = new DirectoryInfo(dir).GetFiles("hub_*.json").OrderByDescending(f => f.LastWriteTimeUtc);
            foreach (var f in files)
            {
                var m = Regex.Match(f.Name, @"hub_(\d+)\.json$");
                if (!m.Success) continue;
                try
                {
                    var d = Json.Parse(File.ReadAllText(f.FullName, Encoding.UTF8));
                    string token = Json.Str(Json.Get(d, "csrfToken"));
                    int pid = (int)(Json.Num(Json.Get(d, "pid")) ?? 0);
                    if (token == null || (pid > 0 && !Alive(pid))) continue;
                    var c = new Candidate();
                    c.Pid = pid;
                    c.Hub = true;
                    c.Tokens.Add(token);
                    c.Ports.Add(int.Parse(m.Groups[1].Value));
                    res.Add(c);
                }
                catch { }
            }
            Log("gemini: hub 文件 " + res.Count + " 个");
            return res;
        }

        // 找 Antigravity 的语言服务进程（Windows 上叫 language_server_windows_x64.exe），从命令行参数里取端口和令牌
        static List<Candidate> ProcessCandidates()
        {
            var res = new List<Candidate>();
            using (var searcher = new ManagementObjectSearcher(
                "SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name LIKE 'language_server%' OR Name LIKE 'agy%'"))
            {
                foreach (ManagementObject mo in searcher.Get())
                {
                    string cmd = mo["CommandLine"] as string;
                    if (string.IsNullOrEmpty(cmd)) continue;
                    string low = cmd.ToLowerInvariant();
                    bool isHub = Regex.IsMatch(cmd, @"(^|\s)--hub(\s|=|$)");
                    if (!low.Contains("antigravity") && !isHub) continue;   // 排除 Windsurf 等同名进程
                    var c = new Candidate();
                    c.Pid = Convert.ToInt32(mo["ProcessId"]);
                    c.Hub = isHub;
                    foreach (Match m in Regex.Matches(cmd, @"--(?:csrf_token|extension_server_csrf_token)[=\s]+""?([A-Za-z0-9-]+)"))
                        if (!c.Tokens.Contains(m.Groups[1].Value)) c.Tokens.Add(m.Groups[1].Value);
                    var hubPort = Regex.Match(cmd, @"--hub-port[=\s]+(\d+)");
                    if (c.Tokens.Count == 0 && hubPort.Success)
                    {
                        try
                        {
                            string f = Path.Combine(Path.Combine(Path.Combine(Path.Combine(Store.Home, ".gemini"), "antigravity"), "daemon"), "hub_" + hubPort.Groups[1].Value + ".json");
                            string t = Json.Str(Json.Get(Json.Parse(File.ReadAllText(f, Encoding.UTF8)), "csrfToken"));
                            if (t != null) c.Tokens.Add(t);
                        }
                        catch { }
                    }
                    if (c.Tokens.Count == 0) continue;
                    foreach (Match m in Regex.Matches(cmd, @"--(?:extension_server_port|https_server_port|http_server_port|hub-port|server_port)[=\s]+(\d+)"))
                    {
                        int port = int.Parse(m.Groups[1].Value);
                        if (port > 0 && !c.Ports.Contains(port)) c.Ports.Add(port);
                    }
                    res.Add(c);
                }
            }
            Log("gemini: 进程 " + res.Count + " 个");
            return res;
        }

        // 用 netstat 找每个进程正在监听的端口（只看“外部地址”是 :0 的行，不依赖系统语言）
        static Dictionary<int, List<int>> ListeningPorts()
        {
            var res = new Dictionary<int, List<int>>();
            int code;
            string outp = Util.RunProcess("netstat.exe", "-ano -p TCP", null, 5000, out code);
            if (outp == null) return res;
            foreach (string line in outp.Split('\n'))
            {
                var t = line.Trim().Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (t.Length < 5 || !t[0].StartsWith("TCP", StringComparison.OrdinalIgnoreCase)) continue;
                if (!t[2].EndsWith(":0")) continue;
                int pid, port;
                string local = t[1];
                if (!int.TryParse(t[t.Length - 1], out pid)) continue;
                if (!int.TryParse(local.Substring(local.LastIndexOf(':') + 1), out port)) continue;
                List<int> l;
                if (!res.TryGetValue(pid, out l)) { l = new List<int>(); res[pid] = l; }
                if (!l.Contains(port)) l.Add(port);
            }
            return res;
        }

        static string PostLocal(LocalConn c, string method)
        {
            string url = (c.Tls ? "https" : "http") + "://127.0.0.1:" + c.Port + Svc + method;
            if (!c.Tls)
            {
                // 明文端口只接受 HTTP/2，.NET Framework 不支持，交给 Windows 自带的 curl
                string curl = Path.Combine(Environment.SystemDirectory, "curl.exe");
                if (!File.Exists(curl)) return null;
                string headers = "Content-Type: application/json\nConnect-Protocol-Version: 1\nX-Codeium-Csrf-Token: " + c.Token + "\n";
                string args = "-sS --http2-prior-knowledge --max-time 5 -X POST -H @- --data-binary \"" + Meta.Replace("\"", "\\\"") + "\" -w \"\\n%{http_code}\" " + url;
                int exit;
                string outp = Util.RunProcess(curl, args, headers, 8000, out exit);
                if (outp == null || exit != 0) return null;
                int nl = outp.LastIndexOf('\n');
                if (nl < 0 || outp.Substring(nl + 1).Trim() != "200") return null;
                return outp.Substring(0, nl);
            }
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "POST";
            req.Proxy = null;
            req.Timeout = 5000;
            req.ReadWriteTimeout = 5000;
            req.ContentType = "application/json";
            req.Headers["Connect-Protocol-Version"] = "1";
            req.Headers["X-Codeium-Csrf-Token"] = c.Token;
            byte[] body = Encoding.UTF8.GetBytes(Meta);
            req.ContentLength = body.Length;
            try
            {
                using (var s = req.GetRequestStream()) s.Write(body, 0, body.Length);
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    return sr.ReadToEnd();
            }
            catch (WebException e)
            {
                if (e.Response != null) e.Response.Close();
                return null;
            }
        }

        static Dictionary<string, object> ParseSummary(object data)
        {
            var quota = new Dictionary<string, object>();
            var groups = Json.Get(Json.Get(data, "response"), "groups") as List<object>;
            if (groups == null) return quota;
            foreach (object g in groups)
            {
                var buckets = Json.Get(g, "buckets") as List<object>;
                if (buckets == null) continue;
                foreach (object b in buckets)
                {
                    string id = Json.Str(Json.Get(b, "bucketId")) ?? Json.Str(Json.Get(b, "bucket_id"));
                    if (id == null) continue;
                    string reset = Json.Str(Json.Get(b, "resetTime")) ?? Json.Str(Json.Get(b, "reset_time")) ?? "";
                    double? frac = Json.Num(Json.Get(b, "remainingFraction")) ?? Json.Num(Json.Get(b, "remaining_fraction"));
                    double? ts = Util.IsoToEpoch(reset);
                    if (frac == null) frac = ts != null && ts.Value > 0 ? 0.0 : 1.0;   // proto3 省略了 0：有重置时间 = 用完了
                    var e = new Dictionary<string, object>();
                    e["remaining_fraction"] = frac.Value;
                    if (reset != "") e["reset_time"] = reset;
                    if (ts != null) e["reset_epoch"] = ts.Value;
                    quota[id] = e;
                }
            }
            return quota;
        }

        static Dictionary<string, object> TryConn(LocalConn c)
        {
            string body = PostLocal(c, "RetrieveUserQuotaSummary");
            if (body == null) return null;
            var q = ParseSummary(Json.Parse(body));
            return q.Count > 0 ? q : null;
        }

        void FetchGemini()
        {
            Dictionary<string, object> quota = null;
            if (agConn != null)
            {
                quota = TryConn(agConn);
                if (quota == null) agConn = null;
            }
            if (quota == null)
            {
                var cands = new List<Candidate>();
                try { cands.AddRange(HubCandidates()); } catch (Exception e) { Log("gemini: 读 hub 文件出错 " + e.Message); }
                try { cands.AddRange(ProcessCandidates()); } catch (Exception e) { Log("gemini: 查进程出错 " + e.Message); }
                Dictionary<int, List<int>> listening = null;
                foreach (var c in cands)
                {
                    var ports = new List<int>(c.Ports);
                    if (c.Pid > 0)
                    {
                        if (listening == null) listening = ListeningPorts();
                        List<int> l;
                        if (listening.TryGetValue(c.Pid, out l))
                            foreach (int p in l) if (!ports.Contains(p)) ports.Add(p);
                    }
                    foreach (int port in ports)
                    {
                        foreach (string token in c.Tokens)
                        {
                            foreach (bool tls in (c.Hub ? new bool[] { false, true } : new bool[] { true, false }))
                            {
                                var conn = new LocalConn();
                                conn.Port = port;
                                conn.Tls = tls;
                                conn.Token = token;
                                var q = TryConn(conn);
                                Log("gemini: pid " + c.Pid + " 端口 " + port + (tls ? " https" : " http") + (q != null ? " -> ok" : " -> 不行"));
                                if (q != null) { quota = q; agConn = conn; break; }
                            }
                            if (quota != null) break;
                        }
                        if (quota != null) break;
                    }
                    if (quota != null) break;
                }
            }
            if (quota == null) { Log("gemini: 没找到 Antigravity 本地服务（Antigravity 要开着）"); return; }
            var o = new Dictionary<string, object>();
            o["updated"] = Util.Now();
            o["source"] = "local";
            o["model"] = Json.Get(Store.Load("gemini.json"), "model");
            o["quota"] = quota;
            Store.Save("gemini.json", o);
            Log("gemini: ok, " + string.Join(", ", quota.Keys.ToArray()));
        }
    }

    // ===================== 圆环数据（逻辑同 Mac 版） =====================
    class Ring
    {
        public string Label, Sub, Icon;
        public double? Pct;   // 剩余百分比，null = 还没有数据
        public Color Color;

        public Ring(string label, string icon, double? pct, Color color, string sub)
        {
            Label = label; Icon = icon; Pct = pct; Color = color; Sub = sub;
        }
    }

    static class Model
    {
        public static readonly Color Clay = Color.FromArgb(217, 120, 87);
        public static readonly Color GeminiBlue = Color.FromArgb(77, 140, 245);
        public static readonly Color AgyLavender = Color.FromArgb(200, 162, 250);
        public static readonly Color CodexSilver = Color.FromArgb(219, 224, 235);
        public static readonly Color LowRed = Color.FromArgb(255, 69, 59);

        static Ring ClaudeRing(Dictionary<string, object> data, string key, string label)
        {
            var window = Json.Get(data, key);
            double? reset = Json.Num(Json.Get(window, "resets_at"));
            double? used = Json.Num(Json.Get(window, "used_percentage"));
            double? pct = null;
            if (used != null) pct = (reset ?? double.MaxValue) < Util.Now() ? 100 : Math.Max(0, 100 - used.Value);
            return new Ring(label, "claude", pct, Clay, Util.Countdown(reset));
        }

        static Ring QuotaRing(Dictionary<string, object> data, string key, string label, Color color)
        {
            var bucket = Json.Get(Json.Get(data, "quota"), key);
            double? pct = Json.Num(Json.Get(bucket, "remaining_fraction")) * 100;
            double? reset = Json.Num(Json.Get(bucket, "reset_epoch"))
                ?? Util.IsoToEpoch(Json.Str(Json.Get(bucket, "reset_time")));
            if (reset == null)
            {
                double? offset = Json.Num(Json.Get(bucket, "reset_in_seconds"));
                double? updated = Json.Num(Json.Get(data, "updated"));
                reset = updated + offset;
            }
            if (pct == null || reset < Util.Now()) reset = null;
            return new Ring(label, "gemini", pct, color, Util.Countdown(reset));
        }

        static Ring CodexRing(Dictionary<string, object> data, string key, string label)
        {
            var window = Json.Get(data, key);
            double? used = Json.Num(Json.Get(window, "used_percentage"));
            if (used == null) return null;
            double? reset = Json.Num(Json.Get(window, "resets_at"));
            double pct = (reset ?? double.MaxValue) < Util.Now() ? 100 : Math.Max(0, 100 - used.Value);
            return new Ring(label, "codex", pct, CodexSilver, Util.Countdown(reset));
        }

        // config.json 的 show 可指定提供商和顺序，例如 ["gemini", "agy", "codex"]。
        public static List<Ring> Build()
        {
            var claudeData = Store.Load("claude.json");
            var geminiData = Store.Load("gemini.json");
            var agyData = Store.Load("agy.json");
            var codexData = Store.Load("codex.json");

            var claude = new List<Ring> { ClaudeRing(claudeData, "five_hour", "Claude 5h"), ClaudeRing(claudeData, "seven_day", "Claude 7天") };
            var gemini = new List<Ring> {
                QuotaRing(geminiData, "gemini-5h", "Gemini 5h", GeminiBlue),
                QuotaRing(geminiData, "gemini-weekly", "Gemini 周", GeminiBlue) };
            var agy = new List<Ring> {
                QuotaRing(agyData, "3p-5h", "agy Claude 5h", AgyLavender),
                QuotaRing(agyData, "3p-weekly", "agy Claude 周", AgyLavender) };
            var codex = new List<Ring> { CodexRing(codexData, "five_hour", "Codex 5h"), CodexRing(codexData, "weekly", "Codex 周") }
                .Where(r => r != null).ToList();
            if (codex.Count == 0)
            {
                codex.Add(new Ring("Codex 5h", "codex", null, CodexSilver, ""));
                codex.Add(new Ring("Codex 周", "codex", null, CodexSilver, ""));
            }

            var groups = new Dictionary<string, List<Ring>> {
                { "claude", claude }, { "gemini", gemini }, { "agy", agy }, { "codex", codex } };
            var all = new[] { "claude", "gemini", "agy", "codex" };

            var show = Json.Get(Store.Load("config.json"), "show") as List<object>;
            var order = (show ?? new List<object>()).OfType<string>().Select(name => name.ToLowerInvariant())
                .Where(groups.ContainsKey).ToList();
            if (order.Count == 0)
            {
                var available = new HashSet<string>(all.Where(k => groups[k].Any(r => r.Pct != null)));
                order = all.Where(k => available.Count == 0 || k == "agy" || available.Contains(k)).ToList();
            }

            return order.SelectMany(k => groups[k]).ToList();
        }

        public static List<Ring> Demo()
        {
            double now = Util.Now();
            return new List<Ring> {
                new Ring("Claude 5h", "claude", 82, Clay, Util.Countdown(now + 17 * 60)),
                new Ring("Claude 7天", "claude", 18, Clay, Util.Countdown(now + 3 * 86400 + 10 * 3600)),
                new Ring("Gemini 5h", "gemini", 100, GeminiBlue, Util.Countdown(now + 4 * 3600 + 59 * 60)),
                new Ring("Gemini 周", "gemini", 58, GeminiBlue, Util.Countdown(now + 2 * 86400 + 4 * 3600)),
                new Ring("agy Claude 5h", "gemini", 90, AgyLavender, ""),
                new Ring("agy Claude 周", "gemini", 15, AgyLavender, Util.Countdown(now + 86400 + 8 * 3600)),
                new Ring("Codex 5h", "codex", 65, CodexSilver, Util.Countdown(now + 2 * 3600 + 9 * 60)),
                new Ring("Codex 周", "codex", 12, CodexSilver, Util.Countdown(now + 2 * 86400 + 23 * 3600)),
            };
        }
    }

    // ===================== 绘制圆环 =====================
    static class Renderer
    {
        const float ColW = 96, Gap = 6, PadX = 16, PadY = 15, RingD = 54, LineW = 6, Radius = 24;
        const float PercentH = 25, LabelH = 17, ResetH = 15;
        static readonly Bitmap OpenAIBlossom = LoadOpenAIBlossom();
        static string fontName;

        static Bitmap LoadOpenAIBlossom()
        {
            // OpenAI 的白色 Blossom 标志来自 https://openai.com/brand/。
            using (var stream = typeof(Renderer).Assembly.GetManifestResourceStream("AgentWidget.OpenAIBlossom.png"))
            using (var logo = new Bitmap(stream))
                return new Bitmap(logo);
        }

        static string FontName()
        {
            if (fontName != null) return fontName;
            var names = new HashSet<string>(FontFamily.Families.Select(f => f.Name));
            foreach (string n in new[] { "Microsoft YaHei UI", "Microsoft YaHei", "Segoe UI", "PingFang SC", "Noto Sans CJK SC", "DejaVu Sans" })
                if (names.Contains(n)) { fontName = n; return n; }
            fontName = FontFamily.GenericSansSerif.Name;
            return fontName;
        }

        static GraphicsPath RoundRect(RectangleF r, float rad)
        {
            var p = new GraphicsPath();
            float d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static SizeF LogicalSize(List<Ring> rings)
        {
            int n = Math.Max(1, rings.Count);
            float w = PadX * 2 + n * ColW + (n - 1) * Gap;
            float h = PadY * 2 + RingD + 4 + PercentH + LabelH + ResetH;
            return new SizeF(w, h);
        }

        public static Bitmap Render(List<Ring> rings, float scale)
        {
            SizeF size = LogicalSize(rings);
            var bmp = new Bitmap((int)Math.Ceiling(size.Width * scale), (int)Math.Ceiling(size.Height * scale), PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;   // 透明背景上不能用 ClearType
                g.ScaleTransform(scale, scale);

                var bg = new RectangleF(0.5f, 0.5f, size.Width - 1, size.Height - 1);
                using (var path = RoundRect(bg, Radius))
                {
                    using (var b = new SolidBrush(Color.FromArgb(240, 28, 28, 28))) g.FillPath(b, path);
                    using (var p = new Pen(Color.FromArgb(22, 255, 255, 255), 1)) g.DrawPath(p, path);
                }

                string fn = FontName();
                using (var fPct = new Font(fn, 19, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var fLabel = new Font(fn, 12, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var fSub = new Font(fn, 11, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var sf = new StringFormat())
                using (var percentBrush = new SolidBrush(Color.White))
                using (var labelBrush = new SolidBrush(Color.FromArgb(235, 255, 255, 255)))
                using (var resetBrush = new SolidBrush(Color.FromArgb(198, 255, 255, 255)))
                {
                    sf.Alignment = StringAlignment.Center;
                    sf.LineAlignment = StringAlignment.Near;
                    sf.Trimming = StringTrimming.EllipsisCharacter;
                    sf.FormatFlags = StringFormatFlags.NoWrap;

                    float x = PadX;
                    for (int i = 0; i < rings.Count; i++)
                    {
                        var r = rings[i];
                        float cx = x + ColW / 2, cy = PadY + RingD / 2;
                        float rad = (RingD - LineW) / 2;
                        var rect = new RectangleF(cx - rad, cy - rad, rad * 2, rad * 2);
                        bool low = r.Pct < 20;
                        Color trackColor = low && r.Color == Model.AgyLavender
                            ? Color.FromArgb(110, Model.LowRed) : Color.FromArgb(33, 255, 255, 255);
                        using (var track = new Pen(trackColor, LineW)) g.DrawEllipse(track, rect);
                        if (r.Pct != null && r.Pct.Value > 0.2)
                        {
                            Color tint = low ? Model.LowRed : r.Color;
                            using (var pen = new Pen(tint, LineW))
                            {
                                pen.StartCap = LineCap.Round;
                                pen.EndCap = LineCap.Round;
                                float sweep = (float)Math.Min(359.99, 360 * r.Pct.Value / 100);
                                g.DrawArc(pen, rect, -90, sweep);
                            }
                        }
                        DrawIcon(g, r.Icon, cx, cy);

                        float ty = PadY + RingD + 4;
                        string pctText = r.Pct == null ? "—" : ((int)Math.Round(r.Pct.Value)) + "%";
                        g.DrawString(pctText, fPct, percentBrush, new RectangleF(x, ty, ColW, PercentH), sf);
                        ty += PercentH;
                        g.DrawString(r.Label, fLabel, labelBrush, new RectangleF(x, ty, ColW, LabelH), sf);
                        ty += LabelH;
                        g.DrawString(r.Sub, fSub, resetBrush, new RectangleF(x, ty, ColW, ResetH), sf);

                        x += ColW + Gap;
                    }
                }
            }
            return bmp;
        }

        static void DrawIcon(Graphics g, string icon, float cx, float cy)
        {
            var st = g.Save();
            g.TranslateTransform(cx, cy);
            using (var pen = new Pen(Color.White, 1.9f))
            using (var brush = new SolidBrush(Color.White))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;
                switch (icon)
                {
                    case "claude":   // 六角星号
                        for (int a = 0; a < 3; a++)
                        {
                            double ang = Math.PI / 2 + a * Math.PI / 3;
                            float dx = (float)(8 * Math.Cos(ang)), dy = (float)(8 * Math.Sin(ang));
                            g.DrawLine(pen, -dx, -dy, dx, dy);
                        }
                        break;
                    case "gemini":   // 四角闪光
                        using (var p = new GraphicsPath())
                        {
                            float R = 9, k = 1.1f;
                            p.AddBezier(0, -R, k, -k, k, -k, R, 0);
                            p.AddBezier(R, 0, k, k, k, k, 0, R);
                            p.AddBezier(0, R, -k, k, -k, k, -R, 0);
                            p.AddBezier(-R, 0, -k, -k, -k, -k, 0, -R);
                            p.CloseFigure();
                            g.FillPath(brush, p);
                        }
                        break;
                    case "codex":
                        g.DrawImage(OpenAIBlossom, new RectangleF(-18, -18, 36, 36));
                        break;
                }
            }
            g.Restore(st);
        }
    }

    // ===================== 桌面窗口（分层窗口：圆角 + 半透明） =====================
    class WidgetForm : Form
    {
        const string WindowSettingsFile = "windows_settings.json";
        const int WS_EX_LAYERED = 0x80000, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x8000000;
        const int WM_WINDOWPOSCHANGING = 0x46, WM_MOUSEACTIVATE = 0x21, WM_EXITSIZEMOVE = 0x232, WM_NCLBUTTONDOWN = 0xA1, WM_DISPLAYCHANGE = 0x7E;
        const int WM_DPICHANGED = 0x02E0;
        const int SWP_NOZORDER = 0x4, SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOACTIVATE = 0x10;
        static readonly IntPtr HWND_BOTTOM = new IntPtr(1);
        static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

        [StructLayout(LayoutKind.Sequential)]
        struct WINDOWPOS { public IntPtr hwnd, hwndInsertAfter; public int x, y, cx, cy, flags; }
        [StructLayout(LayoutKind.Sequential)]
        struct RECT { public int left, top, right, bottom; }
        [StructLayout(LayoutKind.Sequential)]
        struct POINT { public int x, y; public POINT(int x, int y) { this.x = x; this.y = y; } }
        [StructLayout(LayoutKind.Sequential)]
        struct SIZE { public int cx, cy; public SIZE(int cx, int cy) { this.cx = cx; this.cy = cy; } }
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hDC);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr hObject);
        [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pprSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, int flags);
        [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hWnd);
        [DllImport("user32.dll")] static extern bool ReleaseCapture();
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        readonly Fetcher fetcher = new Fetcher();
        readonly System.Windows.Forms.Timer uiTimer = new System.Windows.Forms.Timer();
        System.Threading.Timer fetchTimer;
        readonly ContextMenuStrip menu = new ContextMenuStrip();
        readonly string posFile = Path.Combine(Store.Dir, "windows_position.txt");
        bool keepOnTop = object.Equals(Json.Get(Store.Load(WindowSettingsFile), "topmost"), true);
        float scale = 1;
        int lastWidth = -1;

        public WidgetForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            AutoScaleMode = AutoScaleMode.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Text = "AgentWidget";
            menu.Items.Add("立即刷新", null, delegate { ThreadPool.QueueUserWorkItem(delegate { fetcher.Run(true); Redraw(); }); });
            var topmostItem = new ToolStripMenuItem("置顶") { CheckOnClick = true, Checked = keepOnTop };
            topmostItem.Click += delegate
            {
                keepOnTop = topmostItem.Checked;
                ApplyWindowOrder();
                try { Store.Save(WindowSettingsFile, new Dictionary<string, object> { { "topmost", keepOnTop } }); }
                catch (Exception ex) { Fetcher.Log("保存置顶设置失败：" + ex.Message); }
            };
            menu.Items.Add(topmostItem);
            menu.Items.Add("退出小组件", null, delegate { Close(); });
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                return cp;
            }
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            scale = WindowScale();
            var rings = Model.Build();
            SizeF ls = Renderer.LogicalSize(rings);
            int w = (int)Math.Ceiling(ls.Width * scale), h = (int)Math.Ceiling(ls.Height * scale);
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            Point pos = new Point(wa.Right - w - (int)(24 * scale), wa.Top + (int)(24 * scale));   // 默认放在右上角
            try
            {
                var t = File.ReadAllText(posFile).Split(',');
                var saved = new Point(int.Parse(t[0]), int.Parse(t[1]));
                foreach (var s in Screen.AllScreens)
                {
                    Rectangle area = s.WorkingArea;
                    if (!area.Contains(saved)) continue;
                    pos = new Point(Math.Min(saved.X, Math.Max(area.Left, area.Right - w)),
                        Math.Min(saved.Y, Math.Max(area.Top, area.Bottom - h)));
                    break;
                }
            }
            catch { }
            lastWidth = w;
            Bounds = new Rectangle(pos, new Size(w, h));
            Redraw();
            ApplyWindowOrder();

            uiTimer.Interval = 5000;   // 每 5 秒重读一次数据（倒计时、电量）
            uiTimer.Tick += delegate { Redraw(); };
            uiTimer.Start();
            // 每分钟查一次额度（各接口自己还会控制频率），在后台线程里跑，不卡界面
            fetchTimer = new System.Threading.Timer(delegate { fetcher.Run(false); Redraw(); }, null, 0, 60000);
        }

        float WindowScale()
        {
            try
            {
                uint dpi = GetDpiForWindow(Handle);
                if (dpi > 0) return dpi / 96f;
            }
            catch (EntryPointNotFoundException) { }
            using (var g = CreateGraphics()) return g.DpiX / 96f;
        }

        void Redraw()
        {
            if (InvokeRequired)
            {
                try { BeginInvoke(new MethodInvoker(Redraw)); } catch { }
                return;
            }
            if (IsDisposed) return;
            try
            {
                using (var bmp = Renderer.Render(Model.Build(), scale)) SetBitmap(bmp);
            }
            catch (Exception ex)
            {
                Fetcher.Log("redraw: " + ex.Message);
            }
        }

        void SetBitmap(Bitmap bmp)
        {
            int left = Left;
            if (lastWidth > 0 && lastWidth != bmp.Width) left += lastWidth - bmp.Width;   // 圆环数量变了：右边缘不动
            lastWidth = bmp.Width;
            IntPtr screenDc = GetDC(IntPtr.Zero);
            IntPtr memDc = CreateCompatibleDC(screenDc);
            IntPtr hBitmap = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                hBitmap = bmp.GetHbitmap(Color.FromArgb(0));
                old = SelectObject(memDc, hBitmap);
                var size = new SIZE(bmp.Width, bmp.Height);
                var src = new POINT(0, 0);
                var dst = new POINT(left, Top);
                var blend = new BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
                UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, 2);
            }
            finally
            {
                ReleaseDC(IntPtr.Zero, screenDc);
                if (hBitmap != IntPtr.Zero) { SelectObject(memDc, old); DeleteObject(hBitmap); }
                DeleteDC(memDc);
            }
        }

        void ApplyWindowOrder()
        {
            SetWindowPos(Handle, keepOnTop ? HWND_TOPMOST : HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }

        void SavePosition()
        {
            try
            {
                Directory.CreateDirectory(Store.Dir);
                File.WriteAllText(posFile, Left + "," + Top);
            }
            catch { }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                // 按住拖动：交给系统处理，跟拖标题栏一样
                ReleaseCapture();
                SendMessage(Handle, WM_NCLBUTTONDOWN, new IntPtr(2), IntPtr.Zero);
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Right) menu.Show(Cursor.Position);
        }

        protected override void WndProc(ref Message m)
        {
            switch (m.Msg)
            {
                case WM_WINDOWPOSCHANGING:
                    if (!keepOnTop)
                    {
                        // 未置顶时保持原有的桌面层级。
                        var wp = (WINDOWPOS)Marshal.PtrToStructure(m.LParam, typeof(WINDOWPOS));
                        wp.hwndInsertAfter = HWND_BOTTOM;
                        wp.flags &= ~SWP_NOZORDER;
                        Marshal.StructureToPtr(wp, m.LParam, true);
                    }
                    break;
                case WM_MOUSEACTIVATE:
                    m.Result = new IntPtr(3);   // MA_NOACTIVATE：点它不会跑到最前面
                    return;
                case WM_EXITSIZEMOVE:
                    SavePosition();
                    break;
                case WM_DISPLAYCHANGE:
                    BeginInvoke(new MethodInvoker(Redraw));
                    break;
                case WM_DPICHANGED:
                    var rect = (RECT)Marshal.PtrToStructure(m.LParam, typeof(RECT));
                    scale = (m.WParam.ToInt64() & 0xFFFF) / 96f;
                    lastWidth = -1;
                    SetWindowPos(Handle, IntPtr.Zero, rect.left, rect.top, rect.right - rect.left, rect.bottom - rect.top,
                        SWP_NOZORDER | SWP_NOACTIVATE);
                    Redraw();
                    m.Result = IntPtr.Zero;
                    return;
            }
            base.WndProc(ref m);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            uiTimer.Stop();
            if (fetchTimer != null) fetchTimer.Dispose();
            base.OnFormClosed(e);
        }
    }

    static class Program
    {
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr context);

        static Dictionary<string, object> Win(double used, double resetsAt)
        {
            var d = new Dictionary<string, object>();
            d["used_percentage"] = used;
            d["resets_at"] = resetsAt;
            return d;
        }

        static Dictionary<string, object> Bucket(double remaining, double resetEpoch)
        {
            var d = new Dictionary<string, object>();
            d["remaining_fraction"] = remaining;
            d["reset_epoch"] = resetEpoch;
            return d;
        }

        // 写入的格式和真实数据一样，只是 source 标成 demo，方便以后识别、删除
        static void WriteDemo()
        {
            double now = Util.Now();
            var c = new Dictionary<string, object>();
            c["updated"] = now; c["source"] = "demo"; c["model"] = "demo";
            c["five_hour"] = Win(22, now + 3 * 3600 + 40 * 60);
            c["seven_day"] = Win(82, now + 3 * 86400 + 10 * 3600);
            Store.Save("claude.json", c);

            var q = new Dictionary<string, object>();
            q["gemini-5h"] = Bucket(1.0, now + 4 * 3600 + 59 * 60);
            q["gemini-weekly"] = Bucket(0.58, now + 2 * 86400 + 4 * 3600);
            var g = new Dictionary<string, object>();
            g["updated"] = now; g["source"] = "demo"; g["model"] = "demo"; g["quota"] = q;
            Store.Save("gemini.json", g);

            var agyQuota = new Dictionary<string, object>();
            agyQuota["3p-5h"] = new Dictionary<string, object> { { "remaining_fraction", 0.90 } };
            agyQuota["3p-weekly"] = Bucket(0.15, now + 86400 + 8 * 3600);
            Store.Save("agy.json", new Dictionary<string, object> { { "updated", now }, { "source", "demo" }, { "quota", agyQuota } });

            var x = new Dictionary<string, object>();
            x["updated"] = now; x["source"] = "demo"; x["plan"] = "demo";
            x["five_hour"] = Win(35, now + 2 * 3600 + 10 * 60);
            x["weekly"] = Win(88, now + 2 * 86400 + 23 * 3600);
            Store.Save("codex.json", x);
        }

        [STAThread]
        static void Main(string[] args)
        {
            // 开发用：把界面画成图片看效果。AgentWidget.exe --render out.png [demo]
            if (args.Length >= 2 && args[0] == "--render")
            {
                var rings = args.Length >= 3 && args[2] == "demo" ? Model.Demo() : Model.Build();
                using (var bmp = Renderer.Render(rings, 2)) bmp.Save(args[1], ImageFormat.Png);
                return;
            }
            // 演示数据：AgentWidget.exe --demo 写入三家的假额度（拍视频、没装 agent 时看效果）；--clear-demo 删除
            if (args.Length >= 1 && args[0] == "--demo")
            {
                WriteDemo();
                return;
            }
            if (args.Length >= 1 && args[0] == "--clear-demo")
            {
                foreach (string f in new[] { "claude.json", "gemini.json", "agy.json", "codex.json" })
                    if (Json.Str(Json.Get(Store.Load(f), "source")) == "demo")
                        try { File.Delete(Path.Combine(Store.Dir, f)); } catch { }
                return;
            }
            // 排查问题：AgentWidget.exe --debug，查一次额度，把过程写进 .agent-widget\debug.log 并打开
            if (args.Length >= 1 && args[0] == "--debug")
            {
                Fetcher.Debug = true;
                try { File.Delete(Fetcher.LogPath); } catch { }
                Fetcher.Log("Agent 额度小组件 · 调试日志（不含登录令牌）");
                new Fetcher().Run(true);
                Fetcher.Log("完成。数据文件在 " + Store.Dir);
                try { Process.Start("notepad.exe", "\"" + Fetcher.LogPath + "\""); } catch { }
                return;
            }

            bool created;
            using (var mutex = new Mutex(true, "Local\\AgentWidget.Kai", out created))
            {
                if (!created) return;   // 已经在运行了
                try
                {
                    if (!SetProcessDpiAwarenessContext(new IntPtr(-4))) SetProcessDPIAware();
                }
                catch (EntryPointNotFoundException) { SetProcessDPIAware(); }
                Application.EnableVisualStyles();
                Application.Run(new WidgetForm());
            }
        }
    }
}
