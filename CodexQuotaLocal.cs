using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyTitle("Codex Quota Local")]
[assembly: System.Reflection.AssemblyDescription("Small local-first Codex and Antigravity quota overlay.")]
[assembly: System.Reflection.AssemblyVersion("0.5.0.0")]

internal enum QuotaReadMode
{
    Auto,
    OfflineOnly,
    LiveFirst
}

internal sealed class QuotaWindow
{
    public string Name;
    public int WindowMinutes;
    public double UsedPercent;
    public long ResetAtUnix;
}

internal sealed class QuotaSnapshot
{
    public readonly List<QuotaWindow> Windows = new List<QuotaWindow>();
    public string Source;
    public long ObservedAtUnix;
    public bool CreditBalanceAvailable;
    public decimal CreditBalance;
    public bool CreditsUnlimited;
}

internal static class QuotaFreshness
{
    public const int MaxAgeSeconds = 60;

    public static bool IsCurrent(QuotaSnapshot snapshot, long now)
    {
        if (snapshot == null || snapshot.Windows.Count == 0 || snapshot.ObservedAtUnix <= 0 ||
            snapshot.ObservedAtUnix > now + 5 || now - snapshot.ObservedAtUnix >= MaxAgeSeconds)
            return false;
        foreach (QuotaWindow window in snapshot.Windows)
            if (window.ResetAtUnix > 0 && window.ResetAtUnix <= now) return false;
        return true;
    }
}

internal sealed class RadarSnapshot
{
    public readonly List<RadarReading> Readings = new List<RadarReading>();
    public string Confidence;
    public string UpdatedAt;
    public string LastResetAt;
    public string LatestSummary;
    public string LatestUrl;
}

internal sealed class RadarReading
{
    public string Name;
    public int Probability24h;
    public string Detail;
    public string UpdatedAt;
    public string Url;
}

internal sealed class AntigravityModelQuota
{
    public string Label;
    public string ModelId;
    public string Family;
    public double RemainingPercent;
    public long ResetAtUnix;
}

internal sealed class AntigravityPoolQuota
{
    public string DisplayName;
    public string Family;
    public double RemainingPercent;
    public long ResetAtUnix;
    public int ModelCount;
}

internal sealed class AntigravityQuotaSnapshot
{
    public readonly List<AntigravityPoolQuota> Pools = new List<AntigravityPoolQuota>();
    public string TierName;
    public string Source;
    public long ObservedAtUnix;
    public bool CreditBalanceAvailable;
    public decimal CreditBalance;
}

internal static class UnixTime
{
    private static readonly DateTime EpochUtc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public static long Now()
    {
        return (long)(DateTime.UtcNow - EpochUtc).TotalSeconds;
    }

    public static DateTime ToLocal(long unix)
    {
        return EpochUtc.AddSeconds(unix).ToLocalTime();
    }

    public static long FromUtc(DateTime utc)
    {
        return (long)(utc.ToUniversalTime() - EpochUtc).TotalSeconds;
    }
}

internal static class QuotaReader
{
    private const int SqliteOpenReadOnly = 1;
    private const int SqliteRow = 100;
    public static string LastDiagnostic = "not started";

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_open_v2(IntPtr filename, out IntPtr database, int flags, IntPtr vfs);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_close(IntPtr database);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_prepare_v2(IntPtr database, IntPtr sql, int bytes, out IntPtr statement, IntPtr tail);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_step(IntPtr statement);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sqlite3_column_text(IntPtr statement, int column);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_column_bytes(IntPtr statement, int column);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_finalize(IntPtr statement);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sqlite3_errmsg(IntPtr database);

    public static QuotaSnapshot Read(QuotaReadMode mode)
    {
        return Read(mode, false);
    }

    public static QuotaSnapshot Read(QuotaReadMode mode, bool includeCredits)
    {
        return Read(mode, includeCredits, ReadLogs, ReadRemote);
    }

    internal static QuotaSnapshot Read(QuotaReadMode mode, Func<QuotaSnapshot> readLogs, Func<QuotaSnapshot> readRemote)
    {
        return Read(mode, false, readLogs, readRemote);
    }

    internal static QuotaSnapshot Read(QuotaReadMode mode, bool includeCredits,
        Func<QuotaSnapshot> readLogs, Func<QuotaSnapshot> readRemote)
    {
        if (mode == QuotaReadMode.OfflineOnly)
            return readLogs();

        if (mode == QuotaReadMode.LiveFirst || includeCredits)
        {
            QuotaSnapshot remote = readRemote();
            if (remote != null) return remote;
            string remoteError = LastDiagnostic;
            QuotaSnapshot fallback = readLogs();
            LastDiagnostic = fallback == null
                ? remoteError + "; offline fallback failed"
                : remoteError + (includeCredits ? "; using offline fallback without credits" : "; using offline fallback");
            return fallback;
        }

        QuotaSnapshot local = readLogs();
        if (local != null) return local;

        string offlineError = LastDiagnostic;
        QuotaSnapshot liveFallback = readRemote();
        LastDiagnostic = liveFallback == null
            ? offlineError + "; live fallback failed: " + LastDiagnostic
            : offlineError + "; using live fallback";
        return liveFallback;
    }

    public static string ResolveCodexHome()
    {
        string configured = Environment.GetEnvironmentVariable("CODEX_QUOTA_DATA_DIR");
        if (String.IsNullOrWhiteSpace(configured))
            configured = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (!String.IsNullOrWhiteSpace(configured)) return configured;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
    }

    private static QuotaSnapshot ReadLogs()
    {
        string databasePath = Path.Combine(ResolveCodexHome(), "logs_2.sqlite");
        if (!File.Exists(databasePath))
        {
            LastDiagnostic = "offline data not found";
            return null;
        }

        const string sql =
            "SELECT feedback_log_body, ts FROM logs " +
            "WHERE feedback_log_body LIKE '%x-codex-%-used-percent%' " +
            "ORDER BY ts DESC, ts_nanos DESC, id DESC LIMIT 1";

        IntPtr database = IntPtr.Zero;
        IntPtr statement = IntPtr.Zero;
        IntPtr pathUtf8 = AllocUtf8(databasePath);
        IntPtr sqlUtf8 = AllocUtf8(sql);
        try
        {
            int result = sqlite3_open_v2(pathUtf8, out database, SqliteOpenReadOnly, IntPtr.Zero);
            if (result != 0)
            {
                LastDiagnostic = "sqlite open failed (" + result + "): " + SqliteError(database);
                return null;
            }

            result = sqlite3_prepare_v2(database, sqlUtf8, -1, out statement, IntPtr.Zero);
            if (result != 0)
            {
                LastDiagnostic = "sqlite prepare failed (" + result + "): " + SqliteError(database);
                return null;
            }

            result = sqlite3_step(statement);
            if (result != SqliteRow)
            {
                LastDiagnostic = "no quota headers in local Codex logs";
                return null;
            }

            string body = ReadUtf8Column(statement, 0);
            long observedAt;
            Int64.TryParse(ReadUtf8Column(statement, 1), out observedAt);
            QuotaSnapshot snapshot = ParseHeaderSnapshot(body, observedAt);
            if (snapshot.Windows.Count == 0)
            {
                LastDiagnostic = "local log entry had no standard quota windows";
                return null;
            }

            if (!QuotaFreshness.IsCurrent(snapshot, UnixTime.Now()))
            {
                LastDiagnostic = "local quota stale: record older than 60s, invalid timestamp, or reset time passed";
                return null;
            }

            snapshot.Source = "offline";
            LastDiagnostic = "offline ok";
            return snapshot;
        }
        catch (Exception exception)
        {
            LastDiagnostic = "local quota read failed: " + exception.GetType().Name;
            return null;
        }
        finally
        {
            if (statement != IntPtr.Zero) sqlite3_finalize(statement);
            if (database != IntPtr.Zero) sqlite3_close(database);
            Marshal.FreeHGlobal(pathUtf8);
            Marshal.FreeHGlobal(sqlUtf8);
        }
    }

    private static QuotaSnapshot ReadRemote()
    {
        try
        {
            string authPath = Path.Combine(ResolveCodexHome(), "auth.json");
            if (!File.Exists(authPath))
            {
                LastDiagnostic = "live mode unavailable: auth.json not found";
                return null;
            }

            JavaScriptSerializer serializer = new JavaScriptSerializer();
            Dictionary<string, object> auth = serializer.DeserializeObject(File.ReadAllText(authPath)) as Dictionary<string, object>;
            Dictionary<string, object> tokens = Dict(auth, "tokens");
            string accessToken = Str(tokens, "access_token");
            string accountId = Str(tokens, "account_id");
            if (String.IsNullOrWhiteSpace(accessToken) || String.IsNullOrWhiteSpace(accountId))
            {
                LastDiagnostic = "live mode unavailable: Codex auth token missing";
                return null;
            }

            Uri endpoint = new Uri("https://chatgpt.com/backend-api/wham/usage");
            if (!endpoint.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
                !endpoint.Host.Equals("chatgpt.com", StringComparison.OrdinalIgnoreCase))
            {
                LastDiagnostic = "blocked live request: endpoint allowlist failed";
                return null;
            }

            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(endpoint);
            request.Method = "GET";
            request.Accept = "application/json";
            request.UserAgent = "codex-quota-local/0.5";
            request.Timeout = 8000;
            request.ReadWriteTimeout = 8000;
            request.AllowAutoRedirect = false;
            request.CachePolicy = new System.Net.Cache.RequestCachePolicy(System.Net.Cache.RequestCacheLevel.NoCacheNoStore);
            request.Headers[HttpRequestHeader.Authorization] = "Bearer " + accessToken;
            request.Headers["ChatGPT-Account-Id"] = accountId;

            string json;
            using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
            using (StreamReader reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
            {
                if (response.StatusCode != HttpStatusCode.OK)
                {
                    LastDiagnostic = "live HTTP " + (int)response.StatusCode;
                    return null;
                }
                json = reader.ReadToEnd();
            }

            QuotaSnapshot snapshot = ParseRemoteSnapshot(json, UnixTime.Now());
            if (snapshot.Windows.Count == 0)
            {
                LastDiagnostic = "live response had no standard quota windows";
                return null;
            }

            if (!QuotaFreshness.IsCurrent(snapshot, UnixTime.Now()))
            {
                LastDiagnostic = "live quota unavailable: reset time passed; awaiting updated window";
                return null;
            }

            snapshot.Source = "live";
            LastDiagnostic = "live ok";
            return snapshot;
        }
        catch (WebException exception)
        {
            HttpWebResponse response = exception.Response as HttpWebResponse;
            LastDiagnostic = response == null ? "live request failed: " + exception.Status : "live HTTP " + (int)response.StatusCode;
            return null;
        }
        catch (Exception exception)
        {
            LastDiagnostic = "live failed: " + exception.GetType().Name;
            return null;
        }
    }

    internal static QuotaSnapshot ParseHeaderSnapshot(string body, long observedAt)
    {
        QuotaSnapshot snapshot = new QuotaSnapshot();
        snapshot.ObservedAtUnix = observedAt;
        HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        MatchCollection matches = Regex.Matches(body ?? String.Empty,
            "\\\"x-codex-(?<name>[a-z0-9-]+)-window-minutes\\\"\\s*:\\s*\\\"(?<minutes>[^\\\"]*)\\\"",
            RegexOptions.IgnoreCase);

        foreach (Match match in matches)
        {
            string name = match.Groups["name"].Value;
            if (!name.Equals("primary", StringComparison.OrdinalIgnoreCase) &&
                !name.Equals("secondary", StringComparison.OrdinalIgnoreCase))
                continue;

            int minutes;
            if (!seen.Add(name) || !Int32.TryParse(match.Groups["minutes"].Value, out minutes) || minutes <= 0)
                continue;

            double used;
            if (!Double.TryParse(HeaderValue(body, "x-codex-" + name + "-used-percent"),
                NumberStyles.Float,
                CultureInfo.InvariantCulture, out used))
                continue;

            long resetAt;
            if (!Int64.TryParse(HeaderValue(body, "x-codex-" + name + "-reset-at"), out resetAt) || resetAt <= 0)
            {
                long resetAfter;
                resetAt = Int64.TryParse(HeaderValue(body, "x-codex-" + name + "-reset-after-seconds"), out resetAfter) && resetAfter > 0
                    ? observedAt + resetAfter
                    : 0;
            }

            snapshot.Windows.Add(new QuotaWindow
            {
                Name = name,
                WindowMinutes = minutes,
                UsedPercent = Clamp(used),
                ResetAtUnix = resetAt
            });
        }

        Sort(snapshot);
        return snapshot;
    }

    internal static QuotaSnapshot ParseRemoteSnapshot(string json, long observedAt)
    {
        JavaScriptSerializer serializer = new JavaScriptSerializer();
        Dictionary<string, object> root = serializer.DeserializeObject(json) as Dictionary<string, object>;
        Dictionary<string, object> rateLimit = Dict(root, "rate_limit");
        QuotaSnapshot snapshot = new QuotaSnapshot();
        snapshot.ObservedAtUnix = observedAt;
        AddRemoteWindow(snapshot, rateLimit, "primary_window", "primary");
        AddRemoteWindow(snapshot, rateLimit, "secondary_window", "secondary");

        Dictionary<string, object> credits = Dict(root, "credits") ?? Dict(rateLimit, "credits");
        if (credits != null)
        {
            bool unlimited;
            if (TryBool(Raw(credits, "unlimited"), out unlimited))
                snapshot.CreditsUnlimited = unlimited;

            decimal balance;
            if (TryDecimal(Raw(credits, "balance"), out balance))
            {
                snapshot.CreditBalance = Math.Max(0, balance);
                snapshot.CreditBalanceAvailable = true;
            }
            else
            {
                bool hasCredits;
                if (TryBool(Raw(credits, "has_credits"), out hasCredits) && !hasCredits)
                    snapshot.CreditBalanceAvailable = true;
            }
        }

        Sort(snapshot);
        return snapshot;
    }

    private static void AddRemoteWindow(QuotaSnapshot snapshot, Dictionary<string, object> rateLimit, string key, string name)
    {
        Dictionary<string, object> window = Dict(rateLimit, key);
        if (window == null) return;

        double used;
        long seconds;
        if (!TryDouble(Raw(window, "used_percent"), out used) ||
            !TryLong(Raw(window, "limit_window_seconds"), out seconds) || seconds <= 0)
            return;

        long resetAt;
        if (!TryLong(Raw(window, "reset_at"), out resetAt) || resetAt <= 0)
        {
            long resetAfter;
            resetAt = TryLong(Raw(window, "reset_after_seconds"), out resetAfter) && resetAfter > 0
                ? UnixTime.Now() + resetAfter
                : 0;
        }

        snapshot.Windows.Add(new QuotaWindow
        {
            Name = name,
            WindowMinutes = (int)Math.Min(Int32.MaxValue, seconds / 60),
            UsedPercent = Clamp(used),
            ResetAtUnix = resetAt
        });
    }

    private static object Raw(Dictionary<string, object> source, string key)
    {
        object value;
        return source != null && source.TryGetValue(key, out value) ? value : null;
    }

    private static Dictionary<string, object> Dict(Dictionary<string, object> source, string key)
    {
        return Raw(source, key) as Dictionary<string, object>;
    }

    private static string Str(Dictionary<string, object> source, string key)
    {
        object value = Raw(source, key);
        return value == null ? null : Convert.ToString(value, CultureInfo.InvariantCulture);
    }

    private static bool TryDouble(object value, out double result)
    {
        try
        {
            if (value == null) { result = 0; return false; }
            result = Convert.ToDouble(value, CultureInfo.InvariantCulture);
            return true;
        }
        catch { result = 0; return false; }
    }

    private static bool TryLong(object value, out long result)
    {
        try
        {
            if (value == null) { result = 0; return false; }
            result = Convert.ToInt64(value, CultureInfo.InvariantCulture);
            return true;
        }
        catch { result = 0; return false; }
    }

    private static bool TryDecimal(object value, out decimal result)
    {
        try
        {
            if (value == null) { result = 0; return false; }
            result = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
            return true;
        }
        catch { result = 0; return false; }
    }

    private static bool TryBool(object value, out bool result)
    {
        try
        {
            if (value == null) { result = false; return false; }
            result = Convert.ToBoolean(value, CultureInfo.InvariantCulture);
            return true;
        }
        catch { result = false; return false; }
    }

    private static string HeaderValue(string body, string name)
    {
        Match match = Regex.Match(body ?? String.Empty,
            "\\\"" + Regex.Escape(name) + "\\\"\\s*:\\s*\\\"(?<value>[^\\\"]*)\\\"",
            RegexOptions.IgnoreCase);
        return match.Success ? match.Groups["value"].Value : null;
    }

    private static double Clamp(double value)
    {
        return Math.Max(0, Math.Min(100, value));
    }

    private static void Sort(QuotaSnapshot snapshot)
    {
        snapshot.Windows.Sort(delegate(QuotaWindow a, QuotaWindow b)
        {
            int byDuration = a.WindowMinutes.CompareTo(b.WindowMinutes);
            if (byDuration != 0) return byDuration;
            return String.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
    }

    private static IntPtr AllocUtf8(string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value + "\0");
        IntPtr pointer = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, pointer, bytes.Length);
        return pointer;
    }

    private static string ReadUtf8Column(IntPtr statement, int column)
    {
        IntPtr pointer = sqlite3_column_text(statement, column);
        int length = sqlite3_column_bytes(statement, column);
        if (pointer == IntPtr.Zero || length <= 0) return String.Empty;
        byte[] bytes = new byte[length];
        Marshal.Copy(pointer, bytes, 0, length);
        return Encoding.UTF8.GetString(bytes);
    }

    private static string SqliteError(IntPtr database)
    {
        if (database == IntPtr.Zero) return "unknown";
        IntPtr pointer = sqlite3_errmsg(database);
        return pointer == IntPtr.Zero ? "unknown" : Marshal.PtrToStringAnsi(pointer);
    }
}

internal static class AntigravityQuotaReader
{
    public static string LastDiagnostic = "not started";

    internal sealed class DaemonEndpoint
    {
        public int Pid;
        public int Port;
        public string CsrfToken;
        public bool UseHttps;
    }

    public static string ResolveAntigravityHome()
    {
        string configured = Environment.GetEnvironmentVariable("ANTIGRAVITY_QUOTA_DATA_DIR");
        if (!String.IsNullOrWhiteSpace(configured)) return configured;
        return Path.Combine(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini"), "antigravity");
    }

    public static AntigravityQuotaSnapshot Read()
    {
        List<DaemonEndpoint> endpoints = DiscoverEndpoints(ResolveAntigravityHome(), IsProcessAlive);
        if (endpoints.Count == 0)
        {
            LastDiagnostic = "local daemon not running";
            return null;
        }

        string lastError = null;
        foreach (DaemonEndpoint endpoint in endpoints)
        {
            string error;
            AntigravityQuotaSnapshot snapshot = QueryLocalDaemon(endpoint, out error);
            if (snapshot != null)
            {
                LastDiagnostic = "local daemon ok";
                return snapshot;
            }
            lastError = error;
        }

        LastDiagnostic = lastError ?? "local daemon unreachable";
        return null;
    }

    internal static List<DaemonEndpoint> DiscoverEndpoints(string antigravityHome, Func<int, bool> isPidAlive)
    {
        List<DaemonEndpoint> endpoints = new List<DaemonEndpoint>();
        try
        {
            string daemonDir = Path.Combine(antigravityHome, "daemon");
            if (Directory.Exists(daemonDir))
            {
                string[] files = Directory.GetFiles(daemonDir, "hub_*.json");
                Array.Sort(files, delegate(string a, string b)
                {
                    return File.GetLastWriteTimeUtc(b).CompareTo(File.GetLastWriteTimeUtc(a));
                });

                JavaScriptSerializer serializer = new JavaScriptSerializer();
                foreach (string file in files)
                {
                    try
                    {
                        Dictionary<string, object> data = serializer.DeserializeObject(File.ReadAllText(file, Encoding.UTF8)) as Dictionary<string, object>;
                        if (data == null) continue;

                        int pid;
                        if (TryInt(Raw(data, "pid"), out pid) && pid > 0)
                        {
                            if (isPidAlive != null && !isPidAlive(pid)) continue;
                        }

                        string token = Str(data, "csrfToken");
                        if (String.IsNullOrWhiteSpace(token)) continue;

                        int httpPort;
                        if (TryInt(Raw(data, "httpPort"), out httpPort) && httpPort > 0 && httpPort <= 65535)
                        {
                            endpoints.Add(new DaemonEndpoint
                            {
                                Pid = pid,
                                Port = httpPort,
                                CsrfToken = token,
                                UseHttps = false
                            });
                        }

                        int httpsPort;
                        if (TryInt(Raw(data, "httpsPort"), out httpsPort) && httpsPort > 0 && httpsPort <= 65535)
                        {
                            endpoints.Add(new DaemonEndpoint
                            {
                                Pid = pid,
                                Port = httpsPort,
                                CsrfToken = token,
                                UseHttps = true
                            });
                        }
                    }
                    catch { }
                }
            }
        }
        catch { }
        return endpoints;
    }

    internal static bool IsAllowedLoopbackEndpoint(Uri endpoint)
    {
        if (endpoint == null) return false;
        if (!endpoint.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
            !endpoint.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            return false;
        return endpoint.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase);
    }

    private static AntigravityQuotaSnapshot QueryLocalDaemon(DaemonEndpoint target, out string error)
    {
        error = null;
        try
        {
            string scheme = target.UseHttps ? "https" : "http";
            Uri uri = new Uri(scheme + "://127.0.0.1:" + target.Port + "/exa.language_server_pb.LanguageServerService/GetUserStatus");
            if (!IsAllowedLoopbackEndpoint(uri))
            {
                error = "blocked request: loopback allowlist failed";
                return null;
            }

            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(uri);
            request.Method = "POST";
            request.ContentType = "application/json";
            request.Accept = "application/json";
            request.Timeout = 4000;
            request.ReadWriteTimeout = 4000;
            request.AllowAutoRedirect = false;
            request.CachePolicy = new System.Net.Cache.RequestCachePolicy(System.Net.Cache.RequestCacheLevel.NoCacheNoStore);
            request.Headers["Connect-Protocol-Version"] = "1";
            request.Headers["x-antigravity-csrf-token"] = target.CsrfToken;
            request.Headers["x-codeium-csrf-token"] = target.CsrfToken;
            if (target.UseHttps)
            {
                request.ServerCertificateValidationCallback = delegate(object s,
                    System.Security.Cryptography.X509Certificates.X509Certificate cert,
                    System.Security.Cryptography.X509Certificates.X509Chain chain,
                    System.Net.Security.SslPolicyErrors sslErrors)
                {
                    HttpWebRequest r = s as HttpWebRequest;
                    return r != null && r.RequestUri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase);
                };
            }

            byte[] payload = Encoding.UTF8.GetBytes("{\"metadata\":{\"ideName\":\"antigravity\",\"extensionName\":\"antigravity\",\"locale\":\"en\"}}");
            request.ContentLength = payload.Length;
            using (Stream requestStream = request.GetRequestStream())
            {
                requestStream.Write(payload, 0, payload.Length);
            }

            string json;
            using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
            using (StreamReader reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
            {
                if (response.StatusCode != HttpStatusCode.OK)
                {
                    error = "local daemon HTTP " + (int)response.StatusCode;
                    return null;
                }
                json = reader.ReadToEnd();
            }

            AntigravityQuotaSnapshot snapshot = ParseUserStatusSnapshot(json, UnixTime.Now());
            if (snapshot == null || snapshot.Pools.Count == 0)
            {
                error = "local daemon returned no model quota pools";
                return null;
            }
            return snapshot;
        }
        catch (WebException exception)
        {
            HttpWebResponse response = exception.Response as HttpWebResponse;
            error = response == null ? "local daemon request failed: " + exception.Status : "local daemon HTTP " + (int)response.StatusCode;
            return null;
        }
        catch (Exception exception)
        {
            error = "local daemon failed: " + exception.GetType().Name;
            return null;
        }
    }

    internal static AntigravityQuotaSnapshot ParseUserStatusSnapshot(string json, long observedAt)
    {
        if (String.IsNullOrWhiteSpace(json)) return null;
        JavaScriptSerializer serializer = new JavaScriptSerializer();
        serializer.MaxJsonLength = 16 * 1024 * 1024;
        Dictionary<string, object> root = serializer.DeserializeObject(json) as Dictionary<string, object>;
        Dictionary<string, object> userStatus = Dict(root, "userStatus");
        if (userStatus == null) return null;

        AntigravityQuotaSnapshot snapshot = new AntigravityQuotaSnapshot();
        snapshot.Source = "local";
        snapshot.ObservedAtUnix = observedAt;

        // Intentionally ignore personal profile fields (name, email, profilePictureUrl).
        Dictionary<string, object> userTier = Dict(userStatus, "userTier");
        if (userTier != null)
        {
            snapshot.TierName = Str(userTier, "name");
            object[] credits = ArrayValue(userTier, "availableCredits");
            if (credits != null)
            {
                foreach (object entry in credits)
                {
                    Dictionary<string, object> creditObj = entry as Dictionary<string, object>;
                    decimal amount;
                    if (creditObj != null && TryDecimal(Raw(creditObj, "creditAmount"), out amount))
                    {
                        snapshot.CreditBalanceAvailable = true;
                        snapshot.CreditBalance += Math.Max(0, amount);
                    }
                }
            }
        }

        if (String.IsNullOrWhiteSpace(snapshot.TierName))
        {
            Dictionary<string, object> planStatus = Dict(userStatus, "planStatus");
            Dictionary<string, object> planInfo = Dict(planStatus, "planInfo");
            snapshot.TierName = Str(planInfo, "planName");
        }

        Dictionary<string, object> cascade = Dict(userStatus, "cascadeModelConfigData");
        object[] configs = ArrayValue(cascade, "clientModelConfigs");
        if (configs == null || configs.Length == 0) return snapshot;

        List<AntigravityModelQuota> models = new List<AntigravityModelQuota>();
        foreach (object item in configs)
        {
            Dictionary<string, object> config = item as Dictionary<string, object>;
            Dictionary<string, object> quotaInfo = Dict(config, "quotaInfo");
            if (config == null || quotaInfo == null) continue;

            double fraction;
            if (!TryDouble(Raw(quotaInfo, "remainingFraction"), out fraction))
                fraction = 0.0;

            string label = Str(config, "label") ?? "Model";
            string modelId = Str(config, "modelId");
            if (String.IsNullOrWhiteSpace(modelId))
            {
                Dictionary<string, object> alias = Dict(config, "modelOrAlias");
                modelId = Str(alias, "model") ?? String.Empty;
            }

            long resetUnix = 0;
            string resetText = Str(quotaInfo, "resetTime");
            DateTime resetUtc;
            if (!String.IsNullOrWhiteSpace(resetText) &&
                DateTime.TryParse(resetText, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out resetUtc))
            {
                resetUnix = UnixTime.FromUtc(resetUtc);
            }

            models.Add(new AntigravityModelQuota
            {
                Label = label,
                ModelId = modelId,
                Family = ClassifyFamily(label, modelId),
                RemainingPercent = Clamp(fraction * 100.0),
                ResetAtUnix = resetUnix
            });
        }

        Dictionary<string, AntigravityPoolQuota> buckets = new Dictionary<string, AntigravityPoolQuota>(StringComparer.Ordinal);
        Dictionary<string, string> firstLabel = new Dictionary<string, string>(StringComparer.Ordinal);
        List<string> keys = new List<string>();

        foreach (AntigravityModelQuota model in models)
        {
            long resetMinute = model.ResetAtUnix > 0 ? (model.ResetAtUnix / 60) : 0;
            string pctKey = Math.Round(model.RemainingPercent, 2).ToString("0.00", CultureInfo.InvariantCulture);
            string key = model.Family + "|" + pctKey + "|" + resetMinute.ToString(CultureInfo.InvariantCulture);

            AntigravityPoolQuota pool;
            if (!buckets.TryGetValue(key, out pool))
            {
                pool = new AntigravityPoolQuota
                {
                    Family = model.Family,
                    DisplayName = FamilyDisplayName(model.Family),
                    RemainingPercent = model.RemainingPercent,
                    ResetAtUnix = model.ResetAtUnix,
                    ModelCount = 0
                };
                buckets[key] = pool;
                firstLabel[key] = model.Label;
                keys.Add(key);
            }
            pool.ModelCount++;
        }

        Dictionary<string, int> displayNameCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (string key in keys)
        {
            string display = buckets[key].DisplayName;
            int count;
            displayNameCounts[display] = displayNameCounts.TryGetValue(display, out count) ? count + 1 : 1;
        }

        foreach (string key in keys)
        {
            AntigravityPoolQuota pool = buckets[key];
            if (displayNameCounts[pool.DisplayName] > 1)
            {
                pool.DisplayName = ShortenLabel(firstLabel[key]);
            }
            snapshot.Pools.Add(pool);
        }

        snapshot.Pools.Sort(delegate(AntigravityPoolQuota a, AntigravityPoolQuota b)
        {
            int byFamily = FamilyRank(a.Family).CompareTo(FamilyRank(b.Family));
            if (byFamily != 0) return byFamily;
            return String.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
        });

        return snapshot;
    }

    private static string ClassifyFamily(string label, string modelId)
    {
        string text = ((label ?? String.Empty) + " " + (modelId ?? String.Empty)).ToLowerInvariant();
        if (text.Contains("flash")) return "gemini_flash";
        if (text.Contains("gemini") || text.Contains("orchestrator")) return "gemini";
        if (text.Contains("claude") || text.Contains("sonnet") || text.Contains("opus") || text.Contains("haiku")) return "claude";
        if (text.Contains("gpt") || text.Contains("o1") || text.Contains("o3")) return "gpt";
        return "other";
    }

    private static string FamilyDisplayName(string family)
    {
        if (family == "gemini") return "Gemini";
        if (family == "gemini_flash") return "Flash";
        if (family == "claude") return "Claude";
        if (family == "gpt") return "GPT";
        return "Model";
    }

    private static int FamilyRank(string family)
    {
        if (family == "gemini") return 0;
        if (family == "gemini_flash") return 1;
        if (family == "claude") return 2;
        if (family == "gpt") return 3;
        return 4;
    }

    private static string ShortenLabel(string label)
    {
        if (String.IsNullOrWhiteSpace(label)) return "Model";
        int paren = label.IndexOf('(');
        string text = paren > 0 ? label.Substring(0, paren).Trim() : label.Trim();
        return text.Length <= 14 ? text : text.Substring(0, 14).Trim();
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using (Process process = Process.GetProcessById(pid))
                return !process.HasExited;
        }
        catch { return false; }
    }

    private static double Clamp(double value)
    {
        return Math.Max(0, Math.Min(100, value));
    }

    private static object Raw(Dictionary<string, object> source, string key)
    {
        object value;
        return source != null && source.TryGetValue(key, out value) ? value : null;
    }

    private static Dictionary<string, object> Dict(Dictionary<string, object> source, string key)
    {
        return Raw(source, key) as Dictionary<string, object>;
    }

    private static object[] ArrayValue(Dictionary<string, object> source, string key)
    {
        object value = Raw(source, key);
        if (value is object[]) return (object[])value;
        ArrayList list = value as ArrayList;
        return list == null ? null : list.ToArray();
    }

    private static string Str(Dictionary<string, object> source, string key)
    {
        object value = Raw(source, key);
        return value == null ? null : Convert.ToString(value, CultureInfo.InvariantCulture);
    }

    private static bool TryInt(object value, out int result)
    {
        try
        {
            if (value == null) { result = 0; return false; }
            result = Convert.ToInt32(value, CultureInfo.InvariantCulture);
            return true;
        }
        catch { result = 0; return false; }
    }

    private static bool TryDouble(object value, out double result)
    {
        try
        {
            if (value == null) { result = 0; return false; }
            result = Convert.ToDouble(value, CultureInfo.InvariantCulture);
            return true;
        }
        catch { result = 0; return false; }
    }

    private static bool TryDecimal(object value, out decimal result)
    {
        try
        {
            if (value == null) { result = 0; return false; }
            result = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
            return true;
        }
        catch { result = 0; return false; }
    }
}

internal static class RadarReader
{
    public static string LastDiagnostic = "not started";
    private static readonly Uri OracleEndpoint = new Uri("https://codex-reset.com/api/forecast");
    private static readonly Uri SignalEndpoint = new Uri("https://codexreset.app/api/signal");
    private static readonly Uri WatchEndpoint = new Uri("https://savemetibo.com/status.json");

    public static RadarSnapshot Read()
    {
        RadarSnapshot snapshot = new RadarSnapshot();
        List<string> diagnostics = new List<string>();

        AddOracleReading(snapshot, diagnostics);
        AddSignalReading(snapshot, diagnostics);
        AddWatchReading(snapshot, diagnostics);

        if (snapshot.Readings.Count == 0)
        {
            LastDiagnostic = "radar unavailable: " + String.Join("; ", diagnostics.ToArray());
            return null;
        }

        LastDiagnostic = "radar ok: " + FormatDiagnostic(snapshot);
        if (diagnostics.Count > 0)
            LastDiagnostic += "; unavailable: " + String.Join("; ", diagnostics.ToArray());
        return snapshot;
    }

    private static void AddOracleReading(RadarSnapshot snapshot, List<string> diagnostics)
    {
        try
        {
            Dictionary<string, object> root = FetchJson(OracleEndpoint);
            Dictionary<string, object> probabilities = Dict(root, "probabilities");
            Dictionary<string, object> latestAlert = Dict(root, "latest_alert");
            int value = IntValue(probabilities, "rounded_24h", -1);
            if (value < 0) { diagnostics.Add("oracle missing 24h"); return; }

            snapshot.Readings.Add(new RadarReading
            {
                Name = "oracle",
                Probability24h = value,
                Detail = Str(root, "confidence_note"),
                UpdatedAt = Str(root, "updated_at"),
                Url = "https://codex-reset.com/api/forecast"
            });
            snapshot.Confidence = Str(root, "confidence");
            snapshot.UpdatedAt = Str(root, "updated_at");
            snapshot.LastResetAt = Str(root, "last_reset_at");
            snapshot.LatestSummary = Str(latestAlert, "summary");
            snapshot.LatestUrl = Str(latestAlert, "url");
        }
        catch (Exception exception)
        {
            diagnostics.Add("oracle " + ErrorText(exception));
        }
    }

    private static void AddSignalReading(RadarSnapshot snapshot, List<string> diagnostics)
    {
        try
        {
            Dictionary<string, object> root = FetchJson(SignalEndpoint);
            Dictionary<string, object> forecast = Dict(root, "forecast");
            int value = IntValue(forecast, "probability24h", -1);
            if (value < 0) { diagnostics.Add("signal missing 24h"); return; }

            snapshot.Readings.Add(new RadarReading
            {
                Name = "signal",
                Probability24h = value,
                Detail = Str(forecast, "narrative"),
                UpdatedAt = Str(root, "dataAsOf"),
                Url = "https://codexreset.app/api/signal"
            });
        }
        catch (Exception exception)
        {
            diagnostics.Add("signal " + ErrorText(exception));
        }
    }

    private static void AddWatchReading(RadarSnapshot snapshot, List<string> diagnostics)
    {
        try
        {
            Dictionary<string, object> root = FetchJson(WatchEndpoint);
            object[] changes = ArrayValue(root, "change_log");
            if (changes == null || changes.Length == 0) { diagnostics.Add("watch missing change_log"); return; }
            Dictionary<string, object> latest = changes[0] as Dictionary<string, object>;
            int value = IntValue(latest, "value", -1);
            if (value < 0) { diagnostics.Add("watch missing value"); return; }

            snapshot.Readings.Add(new RadarReading
            {
                Name = "watch",
                Probability24h = value,
                Detail = Str(latest, "text"),
                UpdatedAt = Str(latest, "at"),
                Url = "https://savemetibo.com/status.json"
            });
        }
        catch (Exception exception)
        {
            diagnostics.Add("watch " + ErrorText(exception));
        }
    }

    private static Dictionary<string, object> FetchJson(Uri endpoint)
    {
        if (!IsAllowedEndpoint(endpoint))
            throw new InvalidOperationException("endpoint allowlist failed");

        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        HttpWebRequest request = (HttpWebRequest)WebRequest.Create(endpoint);
        request.Method = "GET";
        request.Accept = "application/json";
        request.UserAgent = "codex-quota-local/0.5";
        request.Timeout = 8000;
        request.ReadWriteTimeout = 8000;
        request.AllowAutoRedirect = false;

        string json;
        using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
        using (StreamReader reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
        {
            if (response.StatusCode != HttpStatusCode.OK)
                throw new WebException("HTTP " + (int)response.StatusCode);
            json = reader.ReadToEnd();
        }

        JavaScriptSerializer serializer = new JavaScriptSerializer();
        Dictionary<string, object> root = serializer.DeserializeObject(json) as Dictionary<string, object>;
        if (root == null) throw new InvalidDataException("JSON root was not an object");
        return root;
    }

    private static bool IsAllowedEndpoint(Uri endpoint)
    {
        if (!endpoint.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)) return false;
        string host = endpoint.Host.ToLowerInvariant();
        return host.Equals("codex-reset.com") ||
            host.Equals("codexreset.app") ||
            host.Equals("savemetibo.com");
    }

    private static string ErrorText(Exception exception)
    {
        WebException web = exception as WebException;
        if (web != null)
        {
            HttpWebResponse response = web.Response as HttpWebResponse;
            return response == null ? web.Status.ToString() : "HTTP " + (int)response.StatusCode;
        }
        return exception.GetType().Name;
    }

    private static string FormatDiagnostic(RadarSnapshot snapshot)
    {
        List<string> parts = new List<string>();
        foreach (RadarReading reading in snapshot.Readings)
            parts.Add(reading.Name + "=" + reading.Probability24h.ToString() + "%");
        return String.Join(", ", parts.ToArray());
    }

    private static object Raw(Dictionary<string, object> source, string key)
    {
        object value;
        return source != null && source.TryGetValue(key, out value) ? value : null;
    }

    private static Dictionary<string, object> Dict(Dictionary<string, object> source, string key)
    {
        return Raw(source, key) as Dictionary<string, object>;
    }

    private static object[] ArrayValue(Dictionary<string, object> source, string key)
    {
        return Raw(source, key) as object[];
    }

    private static string Str(Dictionary<string, object> source, string key)
    {
        object value = Raw(source, key);
        return value == null ? null : Convert.ToString(value, CultureInfo.InvariantCulture);
    }

    private static int IntValue(Dictionary<string, object> source, string key, int fallback)
    {
        try
        {
            object value = Raw(source, key);
            return value == null ? fallback : Math.Max(0, Math.Min(100, Convert.ToInt32(value, CultureInfo.InvariantCulture)));
        }
        catch { return fallback; }
    }
}

internal static class CodexHost
{
    public static bool IsRunning()
    {
        return IsProcessRunning("ChatGPT") || IsProcessRunning("Codex");
    }

    public static bool IsHostProcessName(string processName)
    {
        return !String.IsNullOrEmpty(processName) &&
            (processName.Equals("ChatGPT", StringComparison.OrdinalIgnoreCase) ||
             processName.Equals("Codex", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsProcessRunning(string processName)
    {
        try
        {
            Process[] list = Process.GetProcessesByName(processName);
            bool any = list.Length > 0;
            foreach (Process p in list) p.Dispose();
            return any;
        }
        catch { return false; }
    }
}

internal static class AntigravityHost
{
    public static bool IsRunning()
    {
        try
        {
            Process[] list = Process.GetProcessesByName("Antigravity");
            bool any = list.Length > 0;
            foreach (Process p in list) p.Dispose();
            return any;
        }
        catch { return false; }
    }

    public static bool IsHostProcessName(string processName)
    {
        return !String.IsNullOrEmpty(processName) &&
            processName.Equals("Antigravity", StringComparison.OrdinalIgnoreCase);
    }
}

internal sealed class WindowAttachmentOverlay : Form
{
    private const int GwlHwndParent = -8;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExTransparent = 0x00000020;
    private const uint GaRoot = 2;
    private const uint GwOwner = 4;
    private const int DwmwaExtendedFrameBounds = 9;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpShowWindow = 0x0040;

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr", SetLastError = true)] private static extern IntPtr SetWindowLongPtr64(IntPtr hwnd, int index, IntPtr value);
    [DllImport("user32.dll", EntryPoint = "SetWindowLong", SetLastError = true)] private static extern IntPtr SetWindowLongPtr32(IntPtr hwnd, int index, IntPtr value);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out Rect rect, int size);

    private readonly Func<string, bool> matchesProcessName;
    private readonly Label label;
    private IntPtr trackedWindow = IntPtr.Zero;
    private IntPtr ownedWindow = IntPtr.Zero;
    private bool allowVisible;
    private int lastX, lastY, lastW, lastH;
    private DateTime lastScanUtc = DateTime.MinValue;

    public int RightReservePx;
    public bool EnabledByUser = true;

    public WindowAttachmentOverlay(Func<string, bool> hostMatcher, int defaultRightReservePx, string initialText)
    {
        matchesProcessName = hostMatcher;
        RightReservePx = defaultRightReservePx;

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = false;
        StartPosition = FormStartPosition.Manual;
        Size = new Size(245, 26);
        BackColor = Color.FromArgb(40, 40, 44);

        label = new Label();
        label.Dock = DockStyle.Fill;
        label.TextAlign = ContentAlignment.MiddleCenter;
        label.BackColor = Color.Transparent;
        label.ForeColor = Color.FromArgb(238, 238, 242);
        label.Font = new Font("Segoe UI", 9.0f, FontStyle.Regular, GraphicsUnit.Point);
        label.AutoEllipsis = true;
        label.Text = initialText;
        Controls.Add(label);
    }

    public string OverlayText
    {
        get { return label.Text; }
        set
        {
            if (label.Text != value)
            {
                label.Text = value;
                lastW = 0;
                if (trackedWindow != IntPtr.Zero && EnabledByUser && IsTargetWindow(trackedWindow))
                    PositionForWindow(trackedWindow);
            }
        }
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams parameters = base.CreateParams;
            parameters.ExStyle |= WsExToolWindow | WsExNoActivate | WsExTransparent;
            return parameters;
        }
    }

    protected override void SetVisibleCore(bool value)
    {
        if (value && !allowVisible) base.SetVisibleCore(false);
        else base.SetVisibleCore(value);
    }

    public void TrackWindow()
    {
        if (!EnabledByUser)
        {
            HideOverlay();
            return;
        }

        IntPtr foreground = GetForegroundWindow();
        if (foreground != IntPtr.Zero)
        {
            IntPtr root = GetAncestor(foreground, GaRoot);
            if (root == IntPtr.Zero) root = foreground;
            if (root != Handle && IsTargetWindow(root))
            {
                trackedWindow = root;
                PositionForWindow(root);
                return;
            }
        }

        if (trackedWindow != IntPtr.Zero && IsTargetWindow(trackedWindow))
        {
            PositionForWindow(trackedWindow);
            return;
        }

        trackedWindow = IntPtr.Zero;

        if ((DateTime.UtcNow - lastScanUtc).TotalMilliseconds >= 900)
        {
            lastScanUtc = DateTime.UtcNow;
            IntPtr candidate = FindVisibleTargetWindow();
            if (candidate != IntPtr.Zero)
            {
                trackedWindow = candidate;
                PositionForWindow(candidate);
                return;
            }
        }

        HideOverlay();
    }

    private IntPtr FindVisibleTargetWindow()
    {
        IntPtr best = IntPtr.Zero;
        long bestArea = 0;

        EnumWindows(delegate(IntPtr hwnd, IntPtr lParam)
        {
            if (hwnd == Handle || !IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;
            if (GetWindow(hwnd, GwOwner) != IntPtr.Zero) return true;
            Rect bounds;
            if (!TryGetBounds(hwnd, out bounds)) return true;
            int w = bounds.Right - bounds.Left;
            int h = bounds.Bottom - bounds.Top;
            if (w < 360 || h < 220) return true;
            if (!IsMatchingProcess(hwnd)) return true;

            long area = (long)w * h;
            if (area > bestArea)
            {
                bestArea = area;
                best = hwnd;
            }
            return true;
        }, IntPtr.Zero);

        return best;
    }

    private bool IsTargetWindow(IntPtr window)
    {
        if (window == IntPtr.Zero || window == Handle) return false;
        if (!IsWindow(window) || !IsWindowVisible(window) || IsIconic(window)) return false;
        Rect bounds;
        if (!TryGetBounds(window, out bounds)) return false;
        if ((bounds.Right - bounds.Left) < 320 || (bounds.Bottom - bounds.Top) < 180) return false;
        return IsMatchingProcess(window);
    }

    private bool IsMatchingProcess(IntPtr window)
    {
        uint processId;
        GetWindowThreadProcessId(window, out processId);
        if (processId == 0) return false;
        try
        {
            using (Process process = Process.GetProcessById((int)processId))
                return matchesProcessName(process.ProcessName);
        }
        catch { return false; }
    }

    private static bool TryGetBounds(IntPtr window, out Rect bounds)
    {
        if (DwmGetWindowAttribute(window, DwmwaExtendedFrameBounds, out bounds, Marshal.SizeOf(typeof(Rect))) == 0 &&
            bounds.Right > bounds.Left && bounds.Bottom > bounds.Top)
            return true;
        return GetWindowRect(window, out bounds);
    }

    private void PositionForWindow(IntPtr root)
    {
        Rect bounds;
        if (!TryGetBounds(root, out bounds))
        {
            HideOverlay();
            return;
        }

        uint dpi;
        try { dpi = GetDpiForWindow(root); } catch { dpi = 96; }
        if (dpi == 0) dpi = 96;
        double scale = dpi / 96.0;
        int height = (int)Math.Round(26 * scale);
        Size measured = TextRenderer.MeasureText(label.Text ?? String.Empty, label.Font);
        int buttons = (int)Math.Round(RightReservePx * scale);
        int availableWidth = Math.Max((int)Math.Round(170 * scale), bounds.Right - bounds.Left - buttons - (int)Math.Round(60 * scale));
        int preferredWidth = measured.Width + (int)Math.Round(24 * scale);
        int width = Math.Max((int)Math.Round(170 * scale), Math.Min(availableWidth, preferredWidth));
        int x = bounds.Right - buttons - width - (int)Math.Round(8 * scale);
        int y = bounds.Top + (int)Math.Round(4 * scale);

        if (!IsHandleCreated)
        {
            IntPtr created = Handle;
        }

        if (ownedWindow != root)
        {
            SetOwner(Handle, root);
            ownedWindow = root;
        }

        bool changed = !Visible || x != lastX || y != lastY || width != lastW || height != lastH;
        if (!Visible)
        {
            allowVisible = true;
            Show();
            allowVisible = false;
            changed = true;
        }

        if (changed)
        {
            lastX = x;
            lastY = y;
            lastW = width;
            lastH = height;
            SetWindowPos(Handle, IntPtr.Zero, x, y, width, height, SwpNoActivate | SwpNoZOrder | SwpShowWindow);
        }
    }

    private void HideOverlay()
    {
        if (ownedWindow != IntPtr.Zero && IsHandleCreated)
        {
            SetOwner(Handle, IntPtr.Zero);
            ownedWindow = IntPtr.Zero;
        }
        if (Visible)
        {
            Hide();
        }
    }

    private static void SetOwner(IntPtr hwnd, IntPtr owner)
    {
        if (IntPtr.Size == 8) SetWindowLongPtr64(hwnd, GwlHwndParent, owner);
        else SetWindowLongPtr32(hwnd, GwlHwndParent, owner);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }
}

internal static class QuotaOverlayForm
{
    internal static string FormatCreditBalance(QuotaSnapshot snapshot)
    {
        if (snapshot == null) return "Credits --";
        if (snapshot.CreditsUnlimited) return "Credits unlimited";
        if (!snapshot.CreditBalanceAvailable) return "Credits --";
        return "Credits " + snapshot.CreditBalance.ToString("0.##", CultureInfo.InvariantCulture);
    }

    internal static string FormatCodexSnapshot(QuotaSnapshot snapshot, RadarSnapshot radar, bool showBalance, long nowUnix)
    {
        List<string> output = new List<string>();
        if (!QuotaFreshness.IsCurrent(snapshot, nowUnix)) output.Add("Quota: -- (stale/unavailable)");
        else output.Add(FormatCodexQuota(snapshot));

        if (showBalance)
            output.Add(FormatCreditBalance(snapshot));

        if (radar != null)
            output.Add("Radar 24h " + FormatRadarValues(radar));

        return String.Join("  |  ", output.ToArray());
    }

    internal static string FormatAntigravitySnapshot(AntigravityQuotaSnapshot snapshot, bool showCountdown, bool showBalance, DateTime nowLocal)
    {
        if (snapshot == null || snapshot.Pools.Count == 0)
            return "Antigravity: -- (unavailable)";

        List<string> parts = new List<string>();
        foreach (AntigravityPoolQuota pool in snapshot.Pools)
        {
            string value = FormatPercent(pool.RemainingPercent);
            string part = pool.DisplayName + " " + value + "%";
            if (pool.ResetAtUnix > 0)
            {
                DateTime resetLocal = UnixTime.ToLocal(pool.ResetAtUnix);
                string timeText = FormatResetTime(resetLocal, nowLocal);
                if (showCountdown)
                {
                    string countdown = FormatCountdown(resetLocal, nowLocal);
                    part += String.IsNullOrEmpty(countdown) ? (" -> " + timeText) : (" (" + countdown + " -> " + timeText + ")");
                }
                else
                {
                    part += " -> " + timeText;
                }
            }
            parts.Add(part);
        }

        if (showBalance && snapshot.CreditBalanceAvailable)
            parts.Add("Credits " + snapshot.CreditBalance.ToString("0.##", CultureInfo.InvariantCulture));

        return String.Join("  |  ", parts.ToArray());
    }

    internal static string FormatRadarValues(RadarSnapshot radar)
    {
        string[] names = new string[] { "oracle", "signal", "watch" };
        List<string> values = new List<string>();
        foreach (string name in names)
        {
            RadarReading reading = FindRadarReading(radar, name);
            values.Add(reading == null ? "--" : reading.Probability24h.ToString() + "%");
        }
        return String.Join("/", values.ToArray());
    }

    private static RadarReading FindRadarReading(RadarSnapshot radar, string name)
    {
        if (radar == null) return null;
        foreach (RadarReading reading in radar.Readings)
            if (reading.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return reading;
        return null;
    }

    internal static string FormatCodexQuota(QuotaSnapshot snapshot)
    {
        List<string> parts = new List<string>();
        DateTime nowLocal = DateTime.Now;
        foreach (QuotaWindow window in snapshot.Windows)
        {
            double remaining = Math.Max(0, 100 - window.UsedPercent);
            string part = FormatDuration(window.WindowMinutes) + " " + FormatPercent(remaining) + "%";
            if (window.ResetAtUnix > 0)
                part += " -> " + FormatResetTime(UnixTime.ToLocal(window.ResetAtUnix), nowLocal);
            parts.Add(part);
        }
        return String.Join("  |  ", parts.ToArray());
    }

    internal static string FormatPercent(double value)
    {
        return Math.Abs(value - Math.Round(value)) < 0.05
            ? Math.Round(value).ToString("0", CultureInfo.InvariantCulture)
            : value.ToString("0.0", CultureInfo.InvariantCulture);
    }

    internal static string FormatResetTime(DateTime resetAt, DateTime nowLocal)
    {
        return resetAt.Date == nowLocal.Date
            ? resetAt.ToString("HH:mm", CultureInfo.InvariantCulture)
            : resetAt.ToString("M/d HH:mm", CultureInfo.InvariantCulture);
    }

    internal static string FormatCountdown(DateTime resetAt, DateTime nowLocal)
    {
        TimeSpan remaining = resetAt - nowLocal;
        if (remaining.TotalSeconds <= 0) return "now";
        if (remaining.TotalDays >= 1.0)
            return remaining.Hours > 0 ? (remaining.Days + "d" + remaining.Hours + "h") : (remaining.Days + "d");
        if (remaining.TotalHours >= 1.0)
            return ((int)remaining.TotalHours) + "h" + remaining.Minutes.ToString("00", CultureInfo.InvariantCulture) + "m";
        return Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes)).ToString(CultureInfo.InvariantCulture) + "m";
    }

    internal static string FormatDuration(int minutes)
    {
        if (minutes == 10080) return "W";
        if (minutes > 0 && minutes % 1440 == 0) return (minutes / 1440).ToString(CultureInfo.InvariantCulture) + "d";
        if (minutes > 0 && minutes % 60 == 0) return (minutes / 60).ToString(CultureInfo.InvariantCulture) + "h";
        return minutes.ToString(CultureInfo.InvariantCulture) + "m";
    }
}

internal sealed class UnifiedFollowerContext : ApplicationContext
{
    private QuotaReadMode quotaMode;
    private bool radarMode;
    private bool balanceMode;
    private bool followCodex;
    private bool followAntigravity;
    private bool antigravityCountdown = true;
    private readonly bool exitWithCodex;
    private bool codexHostSeen;
    private int codexMissingSeconds;
    private int quotaIntervalSeconds;
    private int radarIntervalSeconds;

    private readonly WindowAttachmentOverlay codexOverlay;
    private readonly WindowAttachmentOverlay antigravityOverlay;
    private readonly ContextMenuStrip menu;
    private readonly NotifyIcon trayIcon;
    private readonly System.Windows.Forms.Timer trackTimer;
    private readonly System.Windows.Forms.Timer pollTimer;

    private readonly ToolStripMenuItem refreshItem;
    private readonly ToolStripMenuItem codexStatusItem;
    private readonly ToolStripMenuItem antigravityStatusItem;
    private readonly ToolStripMenuItem followCodexItem;
    private readonly ToolStripMenuItem followAntigravityItem;
    private readonly ToolStripMenuItem antigravityCountdownItem;
    private readonly ToolStripMenuItem antigravityOffsetMenu;
    private readonly ToolStripMenuItem quotaModeMenu;
    private readonly ToolStripMenuItem quotaAutoItem;
    private readonly ToolStripMenuItem quotaOfflineOnlyItem;
    private readonly ToolStripMenuItem quotaLiveFirstItem;
    private readonly ToolStripMenuItem radarItem;
    private readonly ToolStripMenuItem balanceItem;
    private readonly ToolStripMenuItem quotaRefreshMenu;
    private readonly ToolStripMenuItem radarRefreshMenu;

    private int refreshInProgress;
    private int quotaCountdown;
    private int radarCountdown;
    private QuotaSnapshot latestCodex;
    private RadarSnapshot latestRadar;
    private AntigravityQuotaSnapshot latestAntigravity;

    public UnifiedFollowerContext(
        QuotaReadMode mode,
        bool radar,
        bool balance,
        int quotaInterval,
        int radarInterval,
        bool enableCodex,
        bool enableAntigravity,
        bool exitWhenCodexCloses,
        bool followerLabel)
    {
        quotaMode = mode;
        radarMode = radar;
        balanceMode = balance && mode != QuotaReadMode.OfflineOnly;
        followCodex = enableCodex;
        followAntigravity = enableAntigravity;
        exitWithCodex = exitWhenCodexCloses;
        quotaIntervalSeconds = Math.Max(2, quotaInterval);
        radarIntervalSeconds = Math.Max(30, radarInterval);

        codexOverlay = new WindowAttachmentOverlay(CodexHost.IsHostProcessName, 142, InitialCodexText(quotaMode));
        codexOverlay.EnabledByUser = followCodex;

        antigravityOverlay = new WindowAttachmentOverlay(AntigravityHost.IsHostProcessName, 210, "Antigravity: local sync...");
        antigravityOverlay.EnabledByUser = followAntigravity;

        menu = new ContextMenuStrip();
        refreshItem = new ToolStripMenuItem("Refresh now");
        refreshItem.Click += delegate { RefreshData(true); };

        codexStatusItem = new ToolStripMenuItem("Codex: waiting");
        codexStatusItem.Enabled = false;

        antigravityStatusItem = new ToolStripMenuItem("Antigravity: waiting");
        antigravityStatusItem.Enabled = false;

        followCodexItem = new ToolStripMenuItem("Follow Codex / ChatGPT");
        followCodexItem.Click += delegate
        {
            followCodex = !followCodex;
            codexOverlay.EnabledByUser = followCodex;
            codexOverlay.TrackWindow();
            UpdateMenuState();
            if (followCodex) RefreshData(true);
        };

        followAntigravityItem = new ToolStripMenuItem("Follow Antigravity");
        followAntigravityItem.Click += delegate
        {
            followAntigravity = !followAntigravity;
            antigravityOverlay.EnabledByUser = followAntigravity;
            antigravityOverlay.TrackWindow();
            UpdateMenuState();
            if (followAntigravity) RefreshData(true);
        };

        antigravityCountdownItem = new ToolStripMenuItem("Antigravity countdown: on");
        antigravityCountdownItem.Click += delegate
        {
            antigravityCountdown = !antigravityCountdown;
            ApplyOverlayTexts();
            UpdateMenuState();
        };

        antigravityOffsetMenu = new ToolStripMenuItem("Antigravity titlebar offset");
        AddOffsetItem(antigravityOffsetMenu, "Compact (142 px)", 142);
        AddOffsetItem(antigravityOffsetMenu, "Default (210 px)", 210);
        AddOffsetItem(antigravityOffsetMenu, "Wide (290 px)", 290);

        quotaModeMenu = new ToolStripMenuItem("Codex quota mode");
        quotaAutoItem = new ToolStripMenuItem("Auto: logs, then live");
        quotaAutoItem.Click += delegate { SetQuotaMode(QuotaReadMode.Auto); };
        quotaOfflineOnlyItem = new ToolStripMenuItem("Offline only");
        quotaOfflineOnlyItem.Click += delegate { SetQuotaMode(QuotaReadMode.OfflineOnly); };
        quotaLiveFirstItem = new ToolStripMenuItem("Live first");
        quotaLiveFirstItem.Click += delegate { SetQuotaMode(QuotaReadMode.LiveFirst); };
        quotaModeMenu.DropDownItems.Add(quotaAutoItem);
        quotaModeMenu.DropDownItems.Add(quotaOfflineOnlyItem);
        quotaModeMenu.DropDownItems.Add(quotaLiveFirstItem);

        radarItem = new ToolStripMenuItem("Reset radar: off");
        radarItem.Click += delegate { SetRadarMode(!radarMode); };

        balanceItem = new ToolStripMenuItem("Credit balance: off");
        balanceItem.Click += delegate { SetBalanceMode(!balanceMode); };

        quotaRefreshMenu = new ToolStripMenuItem("Quota refresh");
        AddIntervalItem(quotaRefreshMenu, "5 seconds", 5, true);
        AddIntervalItem(quotaRefreshMenu, "10 seconds", 10, true);
        AddIntervalItem(quotaRefreshMenu, "30 seconds", 30, true);
        AddIntervalItem(quotaRefreshMenu, "1 minute", 60, true);

        radarRefreshMenu = new ToolStripMenuItem("Radar refresh");
        AddIntervalItem(radarRefreshMenu, "1 minute", 60, false);
        AddIntervalItem(radarRefreshMenu, "5 minutes", 300, false);
        AddIntervalItem(radarRefreshMenu, "10 minutes", 600, false);
        AddIntervalItem(radarRefreshMenu, "30 minutes", 1800, false);

        ToolStripMenuItem exitItem = new ToolStripMenuItem(followerLabel ? "Exit follower" : "Exit");
        exitItem.Click += delegate { ExitThread(); };

        menu.Items.Add(refreshItem);
        menu.Items.Add(codexStatusItem);
        menu.Items.Add(antigravityStatusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(followCodexItem);
        menu.Items.Add(followAntigravityItem);
        menu.Items.Add(antigravityCountdownItem);
        menu.Items.Add(antigravityOffsetMenu);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(quotaModeMenu);
        menu.Items.Add(radarItem);
        menu.Items.Add(balanceItem);
        menu.Items.Add(quotaRefreshMenu);
        menu.Items.Add(radarRefreshMenu);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        trayIcon = new NotifyIcon();
        trayIcon.Icon = SystemIcons.Information;
        trayIcon.Text = "Codex Quota Local";
        trayIcon.ContextMenuStrip = menu;
        trayIcon.Visible = true;
        trayIcon.DoubleClick += delegate { RefreshData(true); };

        UpdateMenuState();

        IntPtr h1 = codexOverlay.Handle;
        IntPtr h2 = antigravityOverlay.Handle;

        trackTimer = new System.Windows.Forms.Timer();
        trackTimer.Interval = 150;
        trackTimer.Tick += delegate
        {
            codexOverlay.TrackWindow();
            antigravityOverlay.TrackWindow();
        };
        trackTimer.Start();

        pollTimer = new System.Windows.Forms.Timer();
        pollTimer.Interval = 1000;
        pollTimer.Tick += OnPollTick;
        pollTimer.Start();

        quotaCountdown = 0;
        radarCountdown = 0;
        RefreshData(true);
    }

    protected override void ExitThreadCore()
    {
        trackTimer.Stop();
        pollTimer.Stop();
        trackTimer.Dispose();
        pollTimer.Dispose();
        if (!codexOverlay.IsDisposed) codexOverlay.Close();
        if (!antigravityOverlay.IsDisposed) antigravityOverlay.Close();
        trayIcon.Visible = false;
        trayIcon.Dispose();
        menu.Dispose();
        base.ExitThreadCore();
    }

    private void OnPollTick(object sender, EventArgs e)
    {
        if (ShouldExitWithCodex())
        {
            ExitThread();
            return;
        }

        if (latestCodex != null && !QuotaFreshness.IsCurrent(latestCodex, UnixTime.Now()))
        {
            latestCodex = null;
            ApplyOverlayTexts();
            UpdateMenuState();
            quotaCountdown = 0;
        }

        if (quotaCountdown > 0) quotaCountdown--;
        if (radarMode && radarCountdown > 0) radarCountdown--;

        if (quotaCountdown <= 0 || (radarMode && radarCountdown <= 0))
            RefreshData(false);
    }

    private void RefreshData(bool force)
    {
        if (Interlocked.Exchange(ref refreshInProgress, 1) != 0) return;

        bool codexActive = followCodex && (force || CodexHost.IsRunning() || latestCodex == null);
        bool agyActive = followAntigravity && (force || AntigravityHost.IsRunning());

        bool readCodex = codexActive && (force || quotaCountdown <= 0);
        bool readAgy = agyActive && (force || quotaCountdown <= 0);
        bool readRadar = followCodex && radarMode && (force || CodexHost.IsRunning() || latestRadar == null) && (force || radarCountdown <= 0);

        if (!readCodex && !readAgy && !readRadar)
        {
            quotaCountdown = quotaIntervalSeconds;
            if (radarMode && radarCountdown <= 0) radarCountdown = radarIntervalSeconds;
            UpdateMenuState();
            Interlocked.Exchange(ref refreshInProgress, 0);
            return;
        }

        QuotaReadMode readMode = quotaMode;
        bool readBalanceEnabled = balanceMode;
        bool readRadarEnabled = radarMode;

        ThreadPool.QueueUserWorkItem(delegate
        {
            QuotaSnapshot codexSnap = readCodex ? QuotaReader.Read(readMode, readBalanceEnabled) : latestCodex;
            AntigravityQuotaSnapshot agySnap = readAgy ? AntigravityQuotaReader.Read() : latestAntigravity;
            RadarSnapshot radarSnap = readRadar ? RadarReader.Read() : latestRadar;

            try
            {
                if (!codexOverlay.IsDisposed && codexOverlay.IsHandleCreated)
                {
                    codexOverlay.BeginInvoke((MethodInvoker)delegate
                    {
                        if (codexOverlay.IsDisposed)
                        {
                            Interlocked.Exchange(ref refreshInProgress, 0);
                            return;
                        }
                        if (readMode != quotaMode || readBalanceEnabled != balanceMode)
                        {
                            Interlocked.Exchange(ref refreshInProgress, 0);
                            quotaCountdown = 0;
                            RefreshData(false);
                            return;
                        }
                        if (!radarMode) radarSnap = null;
                        latestCodex = codexSnap;
                        latestAntigravity = agySnap;
                        latestRadar = radarSnap;
                        ApplyOverlayTexts();
                        UpdateMenuState();
                        if (readCodex || readAgy) quotaCountdown = quotaIntervalSeconds;
                        if (readRadar && readRadarEnabled) radarCountdown = radarSnap == null ? 60 : radarIntervalSeconds;
                        Interlocked.Exchange(ref refreshInProgress, 0);
                    });
                }
                else
                {
                    Interlocked.Exchange(ref refreshInProgress, 0);
                }
            }
            catch
            {
                Interlocked.Exchange(ref refreshInProgress, 0);
            }
        });
    }

    private void ApplyOverlayTexts()
    {
        if (followCodex)
            codexOverlay.OverlayText = QuotaOverlayForm.FormatCodexSnapshot(latestCodex, latestRadar, balanceMode, UnixTime.Now());

        if (followAntigravity)
            antigravityOverlay.OverlayText = QuotaOverlayForm.FormatAntigravitySnapshot(latestAntigravity, antigravityCountdown, balanceMode, DateTime.Now);

        trayIcon.Text = ShortTrayText(BuildTraySummary());
    }

    private string BuildTraySummary()
    {
        List<string> parts = new List<string>();
        if (followCodex)
        {
            if (latestCodex != null && latestCodex.Windows.Count > 0)
                parts.Add("C " + QuotaOverlayForm.FormatPercent(Math.Max(0, 100 - latestCodex.Windows[0].UsedPercent)) + "%");
            else
                parts.Add("C " + (CodexHost.IsRunning() ? "--" : "idle"));
        }
        if (followAntigravity)
        {
            if (latestAntigravity != null && latestAntigravity.Pools.Count > 0)
                parts.Add("A " + QuotaOverlayForm.FormatPercent(latestAntigravity.Pools[0].RemainingPercent) + "%");
            else
                parts.Add("A " + (AntigravityHost.IsRunning() ? "--" : "idle"));
        }
        return parts.Count == 0 ? "Codex Quota Local" : ("Quota (" + String.Join(" | ", parts.ToArray()) + ")");
    }

    private void SetQuotaMode(QuotaReadMode mode)
    {
        if (quotaMode == mode) return;
        quotaMode = mode;
        if (quotaMode == QuotaReadMode.OfflineOnly) balanceMode = false;
        quotaCountdown = 0;
        latestCodex = null;
        codexOverlay.OverlayText = InitialCodexText(quotaMode);
        UpdateMenuState();
        RefreshData(true);
    }

    private void SetRadarMode(bool enabled)
    {
        if (radarMode == enabled) return;
        radarMode = enabled;
        radarCountdown = 0;
        if (!radarMode) latestRadar = null;
        ApplyOverlayTexts();
        UpdateMenuState();
        if (radarMode) RefreshData(true);
    }

    private void SetBalanceMode(bool enabled)
    {
        if (quotaMode == QuotaReadMode.OfflineOnly || balanceMode == enabled) return;
        balanceMode = enabled;
        quotaCountdown = 0;
        latestCodex = null;
        codexOverlay.OverlayText = InitialCodexText(quotaMode);
        ApplyOverlayTexts();
        UpdateMenuState();
        RefreshData(true);
    }

    private void SetQuotaInterval(int seconds)
    {
        quotaIntervalSeconds = Math.Max(2, seconds);
        quotaCountdown = 0;
        UpdateMenuState();
        RefreshData(false);
    }

    private void SetRadarInterval(int seconds)
    {
        radarIntervalSeconds = Math.Max(30, seconds);
        radarCountdown = 0;
        UpdateMenuState();
        if (radarMode) RefreshData(false);
    }

    private void AddIntervalItem(ToolStripMenuItem parent, string text, int seconds, bool quota)
    {
        ToolStripMenuItem item = new ToolStripMenuItem(text);
        item.Tag = seconds;
        item.Click += delegate
        {
            if (quota) SetQuotaInterval(seconds);
            else SetRadarInterval(seconds);
        };
        parent.DropDownItems.Add(item);
    }

    private void AddOffsetItem(ToolStripMenuItem parent, string text, int pixels)
    {
        ToolStripMenuItem item = new ToolStripMenuItem(text);
        item.Tag = pixels;
        item.Click += delegate
        {
            antigravityOverlay.RightReservePx = pixels;
            antigravityOverlay.TrackWindow();
            UpdateMenuState();
        };
        parent.DropDownItems.Add(item);
    }

    private void UpdateMenuState()
    {
        codexStatusItem.Text = FormatCodexMenuText();
        antigravityStatusItem.Text = FormatAntigravityMenuText();

        followCodexItem.Checked = followCodex;
        followAntigravityItem.Checked = followAntigravity;
        antigravityCountdownItem.Enabled = followAntigravity;
        antigravityCountdownItem.Checked = antigravityCountdown;
        antigravityCountdownItem.Text = antigravityCountdown ? "Antigravity countdown: on" : "Antigravity countdown: off";
        antigravityOffsetMenu.Enabled = followAntigravity;
        SetTagChecks(antigravityOffsetMenu, antigravityOverlay.RightReservePx);

        quotaAutoItem.Checked = quotaMode == QuotaReadMode.Auto;
        quotaOfflineOnlyItem.Checked = quotaMode == QuotaReadMode.OfflineOnly;
        quotaLiveFirstItem.Checked = quotaMode == QuotaReadMode.LiveFirst;
        radarItem.Checked = radarMode;
        radarItem.Text = radarMode
            ? (latestRadar == null ? "Reset radar: waiting" : ("Reset radar 24h: " + QuotaOverlayForm.FormatRadarValues(latestRadar) + " (oracle/signal/watch)"))
            : "Reset radar: off";
        balanceItem.Enabled = quotaMode != QuotaReadMode.OfflineOnly;
        balanceItem.Checked = balanceMode;
        balanceItem.Text = balanceMode ? "Credit balance: on" : "Credit balance: off";
        SetTagChecks(quotaRefreshMenu, quotaIntervalSeconds);
        SetTagChecks(radarRefreshMenu, radarIntervalSeconds);
    }

    private string FormatCodexMenuText()
    {
        if (!followCodex) return "Codex: disabled";
        if (latestCodex != null && latestCodex.Source != null)
            return "Codex source: " + latestCodex.Source;
        if (!CodexHost.IsRunning())
            return "Codex: waiting for app";
        if (QuotaReader.LastDiagnostic != "not started")
            return "Codex unavailable: " + QuotaReader.LastDiagnostic;
        return "Codex mode: " + QuotaModeText(quotaMode);
    }

    private string FormatAntigravityMenuText()
    {
        if (!followAntigravity) return "Antigravity: disabled";
        if (latestAntigravity != null && latestAntigravity.Pools.Count > 0)
        {
            string tier = String.IsNullOrWhiteSpace(latestAntigravity.TierName) ? "local" : latestAntigravity.TierName;
            return "Antigravity: " + tier + " (" + latestAntigravity.Pools.Count + " pools)";
        }
        if (!AntigravityHost.IsRunning())
            return "Antigravity: waiting for app";
        if (AntigravityQuotaReader.LastDiagnostic != "not started")
            return "Antigravity: " + AntigravityQuotaReader.LastDiagnostic;
        return "Antigravity: local daemon";
    }

    private static void SetTagChecks(ToolStripMenuItem parent, int expected)
    {
        foreach (ToolStripItem child in parent.DropDownItems)
        {
            ToolStripMenuItem item = child as ToolStripMenuItem;
            if (item == null || item.Tag == null) continue;
            item.Checked = Convert.ToInt32(item.Tag, CultureInfo.InvariantCulture) == expected;
        }
    }

    private bool ShouldExitWithCodex()
    {
        if (!exitWithCodex) return false;
        if (CodexHost.IsRunning())
        {
            codexHostSeen = true;
            codexMissingSeconds = 0;
            return false;
        }
        if (!codexHostSeen) return false;
        codexMissingSeconds++;
        return codexMissingSeconds >= 5;
    }

    private static string ShortTrayText(string text)
    {
        if (String.IsNullOrEmpty(text)) return "Codex Quota Local";
        return text.Length <= 63 ? text : text.Substring(0, 63);
    }

    private static string InitialCodexText(QuotaReadMode mode)
    {
        if (mode == QuotaReadMode.OfflineOnly) return "Quota: local logs...";
        if (mode == QuotaReadMode.LiveFirst) return "Quota: live sync...";
        return "Quota: local logs, then live...";
    }

    private static string QuotaModeText(QuotaReadMode mode)
    {
        if (mode == QuotaReadMode.OfflineOnly) return "offline only";
        if (mode == QuotaReadMode.LiveFirst) return "live first";
        return "auto";
    }
}

internal static class Program
{
    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [STAThread]
    private static void Main(string[] args)
    {
        bool live = HasArg(args, "--live");
        bool offlineOnly = HasArg(args, "--offline-only");
        bool radar = HasArg(args, "--radar");
        bool balance = HasArg(args, "--balance") && !offlineOnly;
        bool snapshot = HasArg(args, "--snapshot");
        bool followAll = HasArg(args, "--follow-all");
        bool followCodexFlag = HasArg(args, "--follow-codex");
        bool followAntigravityFlag = HasArg(args, "--follow-antigravity") || HasArg(args, "--antigravity");
        bool exitWithCodex = HasArg(args, "--exit-with-codex");
        int quotaInterval = IntArg(args, "--quota-interval-seconds", 10);
        int radarInterval = IntArg(args, "--radar-interval-minutes", 10) * 60;
        QuotaReadMode quotaMode = offlineOnly ? QuotaReadMode.OfflineOnly : (live ? QuotaReadMode.LiveFirst : QuotaReadMode.Auto);

        if (snapshot)
        {
            RunSnapshot(args, quotaMode, balance, radar);
            return;
        }

        // Determine active targets:
        // - If neither --follow-codex nor --follow-antigravity is specified (or --follow-all is set), enable both Codex and Antigravity!
        // - If only --follow-codex is specified, start with Codex enabled (Antigravity can still be toggled on from the tray menu).
        // - If only --follow-antigravity is specified, start with Antigravity enabled.
        bool enableCodex = followAll || (!followCodexFlag && !followAntigravityFlag) || followCodexFlag;
        bool enableAntigravity = followAll || (!followCodexFlag && !followAntigravityFlag) || followAntigravityFlag;
        bool followerLabel = followAll || followCodexFlag || followAntigravityFlag;

        string mutexName = "Local\\CodexQuotaLocalUnified";
        bool ownsMutex;
        using (Mutex mutex = new Mutex(true, mutexName, out ownsMutex))
        {
            if (!ownsMutex) return;
            try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new UnifiedFollowerContext(
                quotaMode,
                radar,
                balance,
                quotaInterval,
                radarInterval,
                enableCodex,
                enableAntigravity,
                exitWithCodex,
                followerLabel));
        }
    }

    private static void RunSnapshot(string[] args, QuotaReadMode quotaMode, bool balance, bool radar)
    {
        bool includeAll = HasArg(args, "--all") || HasArg(args, "--follow-all");
        bool onlyAntigravity = (HasArg(args, "--antigravity") || HasArg(args, "--follow-antigravity")) && !includeAll && !HasArg(args, "--follow-codex");
        bool includeCodex = !onlyAntigravity;
        bool includeAntigravity = includeAll || onlyAntigravity || HasArg(args, "--antigravity") || HasArg(args, "--follow-antigravity");

        bool anySuccess = false;

        if (includeCodex)
        {
            QuotaSnapshot data = QuotaReader.Read(quotaMode, balance);
            if (data == null)
            {
                Console.WriteLine("NO_DATA: " + QuotaReader.LastDiagnostic);
            }
            else
            {
                anySuccess = true;
                foreach (QuotaWindow window in data.Windows)
                {
                    Console.WriteLine("{0}: {1:0.#}% left, {2}, reset {3}",
                        window.Name,
                        100 - window.UsedPercent,
                        FormatDuration(window.WindowMinutes),
                        window.ResetAtUnix > 0 ? UnixTime.ToLocal(window.ResetAtUnix).ToString("yyyy-MM-dd HH:mm:ss") : "unknown");
                }
                Console.WriteLine("source: " + data.Source);
                Console.WriteLine("observed_at: " + UnixTime.ToLocal(data.ObservedAtUnix).ToString("yyyy-MM-dd HH:mm:ss"));
                Console.WriteLine("diagnostic: " + QuotaReader.LastDiagnostic);
                if (balance)
                {
                    Console.WriteLine("credits_balance: " + (data.CreditsUnlimited
                        ? "unlimited"
                        : (data.CreditBalanceAvailable
                            ? data.CreditBalance.ToString("0.##", CultureInfo.InvariantCulture)
                            : "unavailable")));
                }
            }

            if (radar)
            {
                RadarSnapshot radarData = RadarReader.Read();
                if (radarData == null)
                {
                    Console.WriteLine("radar: NO_DATA: " + RadarReader.LastDiagnostic);
                }
                else
                {
                    foreach (RadarReading reading in radarData.Readings)
                    {
                        Console.WriteLine("radar_24h_{0}: {1}%", reading.Name, reading.Probability24h);
                        Console.WriteLine("radar_updated_at_{0}: {1}", reading.Name, reading.UpdatedAt);
                        Console.WriteLine("radar_url_{0}: {1}", reading.Name, reading.Url);
                    }
                    Console.WriteLine("radar_confidence: {0}", radarData.Confidence);
                    Console.WriteLine("radar_updated_at: {0}", radarData.UpdatedAt);
                    Console.WriteLine("radar_last_reset_at: {0}", radarData.LastResetAt);
                    Console.WriteLine("radar_latest_url: {0}", radarData.LatestUrl);
                    Console.WriteLine("radar_diagnostic: " + RadarReader.LastDiagnostic);
                }
            }
        }

        if (includeAntigravity)
        {
            if (includeCodex) Console.WriteLine();
            AntigravityQuotaSnapshot agy = AntigravityQuotaReader.Read();
            if (agy == null || agy.Pools.Count == 0)
            {
                Console.WriteLine("antigravity: NO_DATA: " + AntigravityQuotaReader.LastDiagnostic);
            }
            else
            {
                anySuccess = true;
                if (!String.IsNullOrWhiteSpace(agy.TierName))
                    Console.WriteLine("antigravity_tier: " + agy.TierName);
                foreach (AntigravityPoolQuota pool in agy.Pools)
                {
                    Console.WriteLine("antigravity_pool_{0}: {1:0.#}% left, models {2}, reset {3}",
                        pool.DisplayName.ToLowerInvariant().Replace(' ', '_'),
                        pool.RemainingPercent,
                        pool.ModelCount,
                        pool.ResetAtUnix > 0 ? UnixTime.ToLocal(pool.ResetAtUnix).ToString("yyyy-MM-dd HH:mm:ss") : "unknown");
                }
                if (balance && agy.CreditBalanceAvailable)
                {
                    Console.WriteLine("antigravity_credits_balance: " + agy.CreditBalance.ToString("0.##", CultureInfo.InvariantCulture));
                }
                Console.WriteLine("antigravity_observed_at: " + UnixTime.ToLocal(agy.ObservedAtUnix).ToString("yyyy-MM-dd HH:mm:ss"));
                Console.WriteLine("antigravity_diagnostic: " + AntigravityQuotaReader.LastDiagnostic);
            }
        }

        if (!anySuccess)
        {
            Environment.ExitCode = 2;
        }
    }

    private static bool HasArg(string[] args, string name)
    {
        foreach (string arg in args)
            if (arg.Equals(name, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static int IntArg(string[] args, string name, int fallback)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (!args[i].Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            int value;
            if (Int32.TryParse(args[i + 1], out value) && value > 0) return value;
        }
        return fallback;
    }

    private static string FormatDuration(int minutes)
    {
        if (minutes == 10080) return "weekly";
        if (minutes > 0 && minutes % 1440 == 0) return (minutes / 1440).ToString() + "d";
        if (minutes > 0 && minutes % 60 == 0) return (minutes / 60).ToString() + "h";
        return minutes.ToString() + "m";
    }
}
