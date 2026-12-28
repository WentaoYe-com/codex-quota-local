using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

internal static class QuotaReaderTests
{
    private static int passed;
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_open(byte[] filename, out IntPtr database);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_exec(IntPtr database, byte[] sql, IntPtr callback, IntPtr argument, IntPtr error);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_close(IntPtr database);

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception("FAIL: " + name);
        passed++;
        Console.WriteLine("PASS: " + name);
    }

    private static string Headers(long reset, bool relative)
    {
        return "{\"x-codex-primary-window-minutes\":\"300\",\"x-codex-primary-used-percent\":\"80\",\"x-codex-primary-" +
            (relative ? "reset-after-seconds" : "reset-at") + "\":\"" + reset + "\"}";
    }

    private static void WriteLog(string path, long timestamp, string headers)
    {
        IntPtr database;
        if (sqlite3_open(Encoding.UTF8.GetBytes(path + "\0"), out database) != 0)
            throw new Exception("Fixture database open failed");
        try
        {
            string sql = "CREATE TABLE IF NOT EXISTS logs (id INTEGER PRIMARY KEY, ts INTEGER, ts_nanos INTEGER, feedback_log_body TEXT);" +
                "DELETE FROM logs; INSERT INTO logs VALUES (1," + timestamp + ",0,'" + headers.Replace("'", "''") + "');";
            if (sqlite3_exec(database, Encoding.UTF8.GetBytes(sql + "\0"), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) != 0)
                throw new Exception("Fixture database write failed");
        }
        finally { sqlite3_close(database); }
    }

    private static void Main()
    {
        long now = UnixTime.Now();
        QuotaSnapshot fresh = QuotaReader.ParseHeaderSnapshot(Headers(now + 3600, false), now);
        Check(QuotaFreshness.IsCurrent(fresh, now), "fresh log accepted");
        Check(!QuotaFreshness.IsCurrent(fresh, now + 60), "age threshold expires even before reset");
        Check(!QuotaFreshness.IsCurrent(fresh, now - 60), "future timestamp rejected");
        QuotaSnapshot expired = QuotaReader.ParseHeaderSnapshot(Headers(now - 1, false), now);
        Check(!QuotaFreshness.IsCurrent(expired, now), "passed reset rejected even with new log timestamp");
        Check(!QuotaFreshness.IsCurrent(QuotaReader.ParseHeaderSnapshot(Headers(now, false), now), now), "reset boundary rejected");
        Check(!QuotaFreshness.IsCurrent(QuotaReader.ParseHeaderSnapshot(Headers(now + 3600, false), 0), now), "missing timestamp rejected");
        QuotaSnapshot relative = QuotaReader.ParseHeaderSnapshot(Headers(300, true), now - 120);
        Check(relative.Windows[0].ResetAtUnix == now + 180, "relative reset anchored to log time");
        Check(QuotaReader.ParseHeaderSnapshot(Headers(300, true), now - 120).Windows[0].ResetAtUnix == relative.Windows[0].ResetAtUnix,
            "re-reading does not move reset time");

        string remoteJson = "{\"rate_limit\":{" +
            "\"primary_window\":{\"used_percent\":20,\"limit_window_seconds\":18000,\"reset_at\":" + (now + 3600) + "}," +
            "\"secondary_window\":{\"used_percent\":35,\"limit_window_seconds\":604800,\"reset_at\":" + (now + 86400) + "}}," +
            "\"credits\":{\"has_credits\":true,\"unlimited\":false,\"balance\":\"769.6500975000\"}}";
        QuotaSnapshot remoteSnapshot = QuotaReader.ParseRemoteSnapshot(remoteJson, now);
        Check(remoteSnapshot.Windows.Count == 2, "live response quota windows parsed");
        Check(remoteSnapshot.CreditBalanceAvailable && remoteSnapshot.CreditBalance == 769.6500975000m,
            "credit balance parsed without losing precision");
        Check(QuotaOverlayForm.FormatCreditBalance(remoteSnapshot) == "Credits 769.65", "credit balance formatted compactly");
        QuotaSnapshot noCredits = QuotaReader.ParseRemoteSnapshot(remoteJson.Replace("\"has_credits\":true,\"unlimited\":false,\"balance\":\"769.6500975000\"",
            "\"has_credits\":false,\"unlimited\":false,\"balance\":null"), now);
        Check(noCredits.CreditBalanceAvailable && noCredits.CreditBalance == 0, "account without credits displays zero");
        QuotaSnapshot unlimited = QuotaReader.ParseRemoteSnapshot(remoteJson.Replace("\"unlimited\":false", "\"unlimited\":true"), now);
        Check(QuotaOverlayForm.FormatCreditBalance(unlimited) == "Credits unlimited", "unlimited credits displayed");
        QuotaSnapshot missingCredits = QuotaReader.ParseRemoteSnapshot(remoteJson.Substring(0, remoteJson.IndexOf(",\"credits\"")) + "}", now);
        Check(QuotaOverlayForm.FormatCreditBalance(missingCredits) == "Credits --", "missing credit field is unavailable");

        string directory = Path.Combine(Path.GetTempPath(), "codex-quota-test-" + Guid.NewGuid().ToString("N"));
        string previous = Environment.GetEnvironmentVariable("CODEX_QUOTA_DATA_DIR");
        Directory.CreateDirectory(directory);
        Environment.SetEnvironmentVariable("CODEX_QUOTA_DATA_DIR", directory);
        string path = Path.Combine(directory, "logs_2.sqlite");
        try
        {
            WriteLog(path, now, Headers(now + 3600, false));
            QuotaSnapshot local = QuotaReader.Read(QuotaReadMode.OfflineOnly);
            Check(local != null && local.ObservedAtUnix == now && local.Windows[0].UsedPercent == 80, "SQLite timestamp and quota read together");
            WriteLog(path, now - 3600, Headers(now + 3600, false));
            Check(QuotaReader.Read(QuotaReadMode.OfflineOnly) == null && QuotaReader.LastDiagnostic.Contains("stale"), "old SQLite record rejected despite future reset");
            WriteLog(path, now, Headers(now - 86400, false));
            Check(QuotaReader.Read(QuotaReadMode.OfflineOnly) == null, "screenshot regression: yesterday reset rejected");

            int remoteCalls = 0;
            Func<QuotaSnapshot> logs = delegate { return QuotaReader.Read(QuotaReadMode.OfflineOnly); };
            Func<QuotaSnapshot> remote = delegate { remoteCalls++; return fresh; };
            Check(QuotaReader.Read(QuotaReadMode.Auto, logs, remote) == fresh && remoteCalls == 1, "auto queries live when logs stale");
            remoteCalls = 0;
            Check(QuotaReader.Read(QuotaReadMode.OfflineOnly, logs, remote) == null && remoteCalls == 0, "offline never calls live");
            Func<QuotaSnapshot> unavailable = delegate { QuotaReader.LastDiagnostic = "live unavailable"; return null; };
            Check(QuotaReader.Read(QuotaReadMode.Auto, logs, unavailable) == null, "live failure does not resurrect stale logs");
            Check(QuotaReader.Read(QuotaReadMode.LiveFirst, logs, unavailable) == null, "live-first fallback rejects stale logs");
            WriteLog(path, now, Headers(now + 3600, false));
            Check(QuotaReader.Read(QuotaReadMode.Auto, logs, remote) != null && remoteCalls == 0, "fresh local data avoids network");
            Check(QuotaReader.Read(QuotaReadMode.Auto, true, logs, remote) == fresh && remoteCalls == 1,
                "credit display queries live even when local quota is fresh");
            remoteCalls = 0;
            Check(QuotaReader.Read(QuotaReadMode.OfflineOnly, true, logs, remote) != null && remoteCalls == 0,
                "offline mode ignores credit request and stays offline");
            Check(QuotaReader.Read(QuotaReadMode.LiveFirst, logs, unavailable) != null, "live failure can use fresh local data");
            WriteLog(path, now, "invalid");
            Check(QuotaReader.Read(QuotaReadMode.OfflineOnly) == null, "missing headers reported as unavailable");
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEX_QUOTA_DATA_DIR", previous);
            File.Delete(path);
            Directory.Delete(directory);
        }

        // Antigravity synthetic tests (no network, no real user data)
        Check(AntigravityQuotaReader.IsAllowedLoopbackEndpoint(new Uri("http://127.0.0.1:59702/exa.language_server_pb.LanguageServerService/GetUserStatus")),
            "antigravity loopback http allowed");
        Check(AntigravityQuotaReader.IsAllowedLoopbackEndpoint(new Uri("https://127.0.0.1:59701/exa.language_server_pb.LanguageServerService/GetUserStatus")),
            "antigravity loopback https allowed");
        Check(!AntigravityQuotaReader.IsAllowedLoopbackEndpoint(new Uri("https://example.com:59701/exa.language_server_pb.LanguageServerService/GetUserStatus")),
            "antigravity remote host blocked");
        Check(!AntigravityQuotaReader.IsAllowedLoopbackEndpoint(new Uri("file:///C:/Windows/win.ini")),
            "antigravity non-http scheme blocked");

        string agyJson = "{\"userStatus\":{" +
            "\"name\":\"Redacted User\",\"email\":\"redacted@example.com\"," +
            "\"userTier\":{\"name\":\"Google AI Pro\",\"availableCredits\":[{\"creditType\":\"GOOGLE_ONE_AI\",\"creditAmount\":\"125.5\"}]}," +
            "\"cascadeModelConfigData\":{\"clientModelConfigs\":[" +
            "{\"label\":\"Gemini Neon (High)\",\"modelId\":\"gemini-neon-high\",\"quotaInfo\":{\"remainingFraction\":0.759,\"resetTime\":\"2026-12-28T20:30:00Z\"}}," +
            "{\"label\":\"Gemini Carbon (Medium)\",\"modelId\":\"gemini-carbon-medium\",\"quotaInfo\":{\"remainingFraction\":0.759,\"resetTime\":\"2026-12-28T20:30:00Z\"}}," +
            "{\"label\":\"Claude Sonnet (High)\",\"modelId\":\"claude-sonnet-high\",\"quotaInfo\":{\"remainingFraction\":1.0,\"resetTime\":\"2026-12-28T21:00:00Z\"}}," +
            "{\"label\":\"Claude Opus (High)\",\"modelId\":\"claude-opus-high\",\"quotaInfo\":{\"resetTime\":\"2026-12-28T22:00:00Z\"}}" +
            "]}}}";
        AntigravityQuotaSnapshot agySnap = AntigravityQuotaReader.ParseUserStatusSnapshot(agyJson, now);
        Check(agySnap != null && agySnap.TierName == "Google AI Pro", "antigravity tier parsed without retaining personal identity");
        Check(agySnap.Pools.Count == 3, "antigravity models grouped by family and shared quota bucket");
        Check(agySnap.Pools[0].DisplayName == "Gemini" && agySnap.Pools[0].ModelCount == 2 && Math.Abs(agySnap.Pools[0].RemainingPercent - 75.9) < 0.05,
            "antigravity shared Gemini pool aggregated");
        Check(agySnap.CreditBalanceAvailable && agySnap.CreditBalance == 125.5m, "antigravity optional AI credits parsed");
        DateTime fixedNow = UnixTime.ToLocal(agySnap.Pools[0].ResetAtUnix).AddHours(-2);
        string formattedAgy = QuotaOverlayForm.FormatAntigravitySnapshot(agySnap, true, true, fixedNow);
        Check(formattedAgy.Contains("Gemini 75.9% (2h00m -> ") && formattedAgy.Contains("Credits 125.5"),
            "antigravity overlay formats countdown, reset time, and credits");

        string agyHome = Path.Combine(Path.GetTempPath(), "agy-quota-test-" + Guid.NewGuid().ToString("N"));
        string daemonDir = Path.Combine(agyHome, "daemon");
        Directory.CreateDirectory(daemonDir);
        try
        {
            string deadHub = Path.Combine(daemonDir, "hub_51000.json");
            string liveHub = Path.Combine(daemonDir, "hub_52000.json");
            File.WriteAllText(deadHub, "{\"pid\":999991,\"httpPort\":51000,\"httpsPort\":51001,\"csrfToken\":\"tok-dead\"}");
            File.WriteAllText(liveHub, "{\"pid\":4242,\"httpPort\":52000,\"httpsPort\":52001,\"csrfToken\":\"tok-live\"}");
            var discovered = AntigravityQuotaReader.DiscoverEndpoints(agyHome, delegate(int pid) { return pid == 4242; });
            Check(discovered.Count == 2 && discovered[0].Port == 52000 && !discovered[0].UseHttps && discovered[1].Port == 52001 && discovered[1].UseHttps,
                "antigravity daemon discovery skips dead PIDs and prioritizes HTTP loopback");
        }
        finally
        {
            Directory.Delete(agyHome, true);
        }

        Console.WriteLine("Passed " + passed + " tests (synthetic data, no network or credentials).");
    }
}
