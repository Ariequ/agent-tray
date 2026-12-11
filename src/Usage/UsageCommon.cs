// Usage readers ported from Orca's rate-limit fetchers (https://github.com/stablyai/orca, src/main/rate-limits/providers).
// Orca: Copyright (c) 2026 Lovecast Inc., released under the MIT License.
using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace AgentTray.Usage
{
    /// <summary>A provider is configured but its reading failed; the message is shown to the user.</summary>
    public sealed class ProviderException : Exception
    {
        public TimeSpan? RetryAfter { get; }
        public ProviderException(string message, TimeSpan? retryAfter = null) : base(message) { RetryAfter = retryAfter; }
    }

    static class Http
    {
        // System proxy settings apply by default; redirects stay visible so a login redirect reads as signed out.
        public static readonly HttpClient Client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AutomaticDecompression = DecompressionMethods.All,
        })
        { Timeout = TimeSpan.FromSeconds(20) };

        public static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        public static string AppData => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        public static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        /// <summary>Send a request and return its JSON body, mapping common failures to readable messages.</summary>
        public static JsonDocument SendJson(HttpRequestMessage request, string provider, string signedOutHint)
        {
            HttpResponseMessage resp;
            try
            {
                resp = Client.Send(request);
            }
            catch (TaskCanceledException)
            {
                throw new ProviderException($"{provider} 请求超时");
            }
            catch (HttpRequestException ex)
            {
                throw new ProviderException($"{provider} 网络错误：{ex.Message}");
            }
            using (resp)
            {
                int code = (int)resp.StatusCode;
                if (code == 401 || code == 403 || (code >= 300 && code < 400))
                    throw new ProviderException(signedOutHint);
                if (code == 429)
                {
                    TimeSpan? retry = resp.Headers.RetryAfter?.Delta
                        ?? (resp.Headers.RetryAfter?.Date is DateTimeOffset d ? d - DateTimeOffset.Now : (TimeSpan?)null);
                    throw new ProviderException($"{provider} 查询太频繁，稍后再试", retry ?? TimeSpan.FromMinutes(5));
                }
                if (code >= 400) throw new ProviderException($"{provider} 返回 HTTP {code}");
                string body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                try { return JsonDocument.Parse(body); }
                catch (JsonException) { throw new ProviderException($"{provider} 返回的不是 JSON"); }
            }
        }

        public static DateTimeOffset? ParseTime(JsonElement e)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Number:
                    double v = e.GetDouble();
                    return DateTimeOffset.FromUnixTimeMilliseconds((long)(v > 1e12 ? v : v * 1000));
                case JsonValueKind.String:
                    string s = e.GetString();
                    if (double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double n))
                        return DateTimeOffset.FromUnixTimeMilliseconds((long)(n > 1e12 ? n : n * 1000));
                    return DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal, out var t) ? t : (DateTimeOffset?)null;
                default:
                    return null;
            }
        }

        public static double? Num(JsonElement parent, string key)
        {
            if (!parent.TryGetProperty(key, out var v)) return null;
            if (v.ValueKind == JsonValueKind.Number) return v.GetDouble();
            if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double d)) return d;
            return null;
        }

        public static string Str(JsonElement parent, string key) =>
            parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        public static JsonElement? Obj(JsonElement parent, string key) =>
            parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Object ? v : (JsonElement?)null;

        public static UsageWindow Window(string label, double usedPercent, DateTimeOffset? resetsAt, bool primary) => new UsageWindow
        {
            Label = label,
            UsedPercent = usedPercent,
            ResetsAt = resetsAt?.ToUnixTimeMilliseconds(),
            Primary = primary,
        };

        public static string WindowLabelFromSeconds(double seconds)
        {
            double min = seconds / 60;
            if (Math.Abs(min - 300) <= 1) return "5 小时";
            if (Math.Abs(min - 10080) <= 1) return "每周";
            if (min >= 40000 && min <= 45000) return "每月";
            if (min >= 1440 && Math.Abs(min % 1440) < 1) return $"{min / 1440:0} 天";
            if (min >= 60) return $"{min / 60:0} 小时";
            return $"{min:0} 分钟";
        }

        /// <summary>Decode the payload of a JWT without verifying it.</summary>
        public static JsonDocument JwtPayload(string jwt)
        {
            var parts = jwt.Split('.');
            if (parts.Length < 2) return null;
            string p = parts[1].Replace('-', '+').Replace('_', '/');
            p = p.PadRight(p.Length + (4 - p.Length % 4) % 4, '=');
            try { return JsonDocument.Parse(Convert.FromBase64String(p)); }
            catch { return null; }
        }
    }

    /// <summary>
    /// Chromium/Electron safeStorage on Windows: a DPAPI-wrapped AES key in "Local State", and values stored
    /// as "v10" + 12-byte nonce + AES-256-GCM ciphertext + 16-byte tag. Readable only by the same Windows user.
    /// </summary>
    static class ChromiumSecrets
    {
        public static string Decrypt(byte[] blob, string localStatePath)
        {
            if (blob.Length < 3 + 12 + 16) return null;
            string version = Encoding.ASCII.GetString(blob, 0, 3);
            if (version != "v10" && version != "v11") return null;
            byte[] key = LocalStateKey(localStatePath);
            if (key == null) return null;
            var nonce = blob.AsSpan(3, 12);
            var tag = blob.AsSpan(blob.Length - 16, 16);
            var cipher = blob.AsSpan(15, blob.Length - 15 - 16);
            var plain = new byte[cipher.Length];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(nonce, cipher, tag, plain);
            return Encoding.UTF8.GetString(plain);
        }

        static byte[] LocalStateKey(string localStatePath)
        {
            if (!File.Exists(localStatePath)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(localStatePath));
            var osCrypt = Http.Obj(doc.RootElement, "os_crypt");
            string b64 = osCrypt.HasValue ? Http.Str(osCrypt.Value, "encrypted_key") : null;
            if (b64 == null) return null;
            byte[] wrapped = Convert.FromBase64String(b64);
            if (wrapped.Length < 5 || Encoding.ASCII.GetString(wrapped, 0, 5) != "DPAPI") return null;
            return Dpapi.Unprotect(wrapped.AsSpan(5).ToArray());
        }
    }

    static class Dpapi
    {
        [StructLayout(LayoutKind.Sequential)]
        struct DataBlob { public int cbData; public IntPtr pbData; }

        [DllImport("crypt32.dll", SetLastError = true)]
        static extern bool CryptUnprotectData(ref DataBlob pDataIn, IntPtr ppszDataDescr, IntPtr pOptionalEntropy,
            IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, ref DataBlob pDataOut);

        [DllImport("kernel32.dll")]
        static extern IntPtr LocalFree(IntPtr hMem);

        public static byte[] Unprotect(byte[] data)
        {
            var handle = GCHandle.Alloc(data, GCHandleType.Pinned);
            try
            {
                var input = new DataBlob { cbData = data.Length, pbData = handle.AddrOfPinnedObject() };
                var output = new DataBlob();
                if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, ref output))
                    return null;
                try
                {
                    var result = new byte[output.cbData];
                    Marshal.Copy(output.pbData, result, 0, output.cbData);
                    return result;
                }
                finally { LocalFree(output.pbData); }
            }
            finally { handle.Free(); }
        }
    }

    /// <summary>Read-only key lookup in a VS Code-style state database, through Windows' built-in SQLite.</summary>
    static class StateDb
    {
        const int SQLITE_OK = 0, SQLITE_ROW = 100, SQLITE_OPEN_READONLY = 1;

        [DllImport("winsqlite3.dll")] static extern int sqlite3_open_v2(byte[] filename, out IntPtr db, int flags, IntPtr vfs);
        [DllImport("winsqlite3.dll")] static extern int sqlite3_close(IntPtr db);
        [DllImport("winsqlite3.dll")] static extern int sqlite3_busy_timeout(IntPtr db, int ms);
        [DllImport("winsqlite3.dll")] static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int nByte, out IntPtr stmt, IntPtr tail);
        [DllImport("winsqlite3.dll")] static extern int sqlite3_step(IntPtr stmt);
        [DllImport("winsqlite3.dll")] static extern IntPtr sqlite3_column_blob(IntPtr stmt, int col);
        [DllImport("winsqlite3.dll")] static extern int sqlite3_column_bytes(IntPtr stmt, int col);
        [DllImport("winsqlite3.dll")] static extern int sqlite3_finalize(IntPtr stmt);

        static byte[] Utf8Z(string s) => Encoding.UTF8.GetBytes(s + "\0");

        /// <summary>Value for one ItemTable key; the key must be a trusted constant.</summary>
        public static string ReadItem(string dbPath, string key)
        {
            if (!File.Exists(dbPath)) return null;
            if (sqlite3_open_v2(Utf8Z(dbPath), out IntPtr db, SQLITE_OPEN_READONLY, IntPtr.Zero) != SQLITE_OK)
            {
                if (db != IntPtr.Zero) sqlite3_close(db);
                throw new ProviderException("打不开 Cursor 的登录数据库");
            }
            try
            {
                sqlite3_busy_timeout(db, 3000);
                string sql = $"SELECT value FROM ItemTable WHERE key = '{key.Replace("'", "''")}'";
                if (sqlite3_prepare_v2(db, Utf8Z(sql), -1, out IntPtr stmt, IntPtr.Zero) != SQLITE_OK)
                    throw new ProviderException("读不了 Cursor 的登录数据库");
                try
                {
                    if (sqlite3_step(stmt) != SQLITE_ROW) return null;
                    int n = sqlite3_column_bytes(stmt, 0);
                    IntPtr p = sqlite3_column_blob(stmt, 0);
                    if (n <= 0 || p == IntPtr.Zero) return null;
                    var bytes = new byte[n];
                    Marshal.Copy(p, bytes, 0, n);
                    return Encoding.UTF8.GetString(bytes);
                }
                finally { sqlite3_finalize(stmt); }
            }
            finally { sqlite3_close(db); }
        }
    }
}
