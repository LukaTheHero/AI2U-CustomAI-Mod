using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using UnityEngine;

namespace AI2UCustomAI
{
    /// <summary>
    /// ThreadPool-backed HttpWebRequest transport used across chat, extras,
    /// OpenRouter/model discovery, Azure TTS, and custom cloud TTS.
    /// Avoids UnityWebRequest's plain-HTTP block on LAN servers, infinite
    /// timeout=0 hangs, main-thread stalls, and missing error-body / Retry-After capture.
    /// </summary>
    internal static class HttpTransport
    {
        internal sealed class RequestOptions
        {
            public string Method = "POST";
            public string Url = "";
            public byte[] BodyBytes;
            public string ContentType = "application/json";
            public Dictionary<string, string> Headers;
            public int TimeoutMs = 45000;
            public bool WantBytes;
        }

        internal sealed class Response
        {
            public bool Ok;
            public int StatusCode;
            public string Error = "";
            public string Text = "";
            public byte[] Bytes;
            public string ContentType = "";
            public string RetryAfter = "";
            public bool TimedOut;
        }

        static readonly object _initLock = new object();
        static bool _servicePointConfigured;

        static void EnsureServicePoint()
        {
            lock (_initLock)
            {
                if (_servicePointConfigured) return;
                _servicePointConfigured = true;
                try
                {
                    // Enable TLS 1.2 (3072) alongside default protocols on older Mono runtimes.
                    ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
                }
                catch { }
                try
                {
                    ServicePointManager.DefaultConnectionLimit = Math.Max(
                        ServicePointManager.DefaultConnectionLimit, 16);
                }
                catch { }
            }
        }

        internal static int ConfiguredTimeoutMs(int floorMs = 10000, int ceilingMs = 180000)
        {
            int sec = 45;
            if (Plugin.CfgRequestTimeoutSeconds != null)
                sec = Plugin.CfgRequestTimeoutSeconds.Value;
            int ms = sec * 1000;
            if (ms < floorMs) ms = floorMs;
            if (ms > ceilingMs) ms = ceilingMs;
            return ms;
        }

        internal static bool IsPrivateOrLanUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) return false;
            try
            {
                Uri uri;
                if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out uri)) return false;
                return IsPrivateOrLanHost(uri.Host);
            }
            catch { return false; }
        }

        internal static bool IsPrivateOrLanHost(string host)
        {
            if (string.IsNullOrEmpty(host)) return false;
            if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
            if (host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)) return true;
            if (host.IndexOf('.') < 0) return true; // single-label intranet hostname

            IPAddress ip;
            if (!IPAddress.TryParse(host, out ip)) return false;
            if (IPAddress.IsLoopback(ip)) return true;

            byte[] b = ip.GetAddressBytes();
            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && b.Length == 4)
            {
                if (b[0] == 10) return true;
                if (b[0] == 127) return true;
                if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
                if (b[0] == 192 && b[1] == 168) return true;
                if (b[0] == 169 && b[1] == 254) return true;
            }
            else if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            {
                if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal) return true;
                if (b.Length >= 1 && (b[0] & 0xFE) == 0xFC) return true; // fc00::/7 unique local
            }
            return false;
        }

        static bool ValidatePrivateLanCert(
            object sender, X509Certificate cert, X509Chain chain, SslPolicyErrors sslErrors)
        {
            if (sslErrors == SslPolicyErrors.None) return true;
            HttpWebRequest req = sender as HttpWebRequest;
            if (req == null) return false;
            Uri effectiveUri = req.Address ?? req.RequestUri;
            if (effectiveUri == null) return false;
            if (Plugin.CfgAllowSelfSignedHttps == null || !Plugin.CfgAllowSelfSignedHttps.Value)
                return false;
            return IsPrivateOrLanHost(effectiveUri.Host);
        }

        internal static IEnumerator SendCoroutine(RequestOptions options, Action<Response> onComplete)
        {
            if (options == null || string.IsNullOrEmpty(options.Url))
            {
                if (onComplete != null)
                {
                    onComplete(new Response { Ok = false, StatusCode = 0, Error = "Empty URL" });
                }
                yield break;
            }

            EnsureServicePoint();

            int timeoutMs = options.TimeoutMs > 0 ? options.TimeoutMs : ConfiguredTimeoutMs();
            float deadline = Time.realtimeSinceStartup + (timeoutMs / 1000f) + 5f;

            bool done = false;
            bool aborted = false;
            Response result = null;
            HttpWebRequest activeReq = null;
            object reqLock = new object();

            ThreadPool.QueueUserWorkItem(_ =>
            {
                Response r = ExecuteWorker(options, timeoutMs, req =>
                {
                    lock (reqLock)
                    {
                        activeReq = req;
                        if (aborted && req != null)
                        {
                            try { req.Abort(); } catch { }
                        }
                    }
                });
                lock (reqLock)
                {
                    activeReq = null;
                }
                result = r;
                Thread.MemoryBarrier();
                done = true;
            });

            while (!done)
            {
                if (Time.realtimeSinceStartup >= deadline && !aborted)
                {
                    aborted = true;
                    lock (reqLock)
                    {
                        if (activeReq != null)
                        {
                            try { activeReq.Abort(); } catch { }
                        }
                    }
                    result = new Response
                    {
                        Ok = false,
                        StatusCode = 0,
                        TimedOut = true,
                        Error = "Request timed out after " + (timeoutMs / 1000) + "s"
                    };
                    break;
                }
                yield return null;
            }

            if (result == null)
            {
                result = new Response { Ok = false, StatusCode = 0, Error = "No response" };
            }
            if (onComplete != null) onComplete(result);
        }

        internal static Response ExecuteSync(RequestOptions options)
        {
            if (options == null || string.IsNullOrEmpty(options.Url))
                return new Response { Ok = false, StatusCode = 0, Error = "Empty URL" };
            EnsureServicePoint();
            int timeoutMs = options.TimeoutMs > 0 ? options.TimeoutMs : ConfiguredTimeoutMs();
            return ExecuteWorker(options, timeoutMs, null);
        }

        static Response ExecuteWorker(
            RequestOptions options, int timeoutMs, Action<HttpWebRequest> registerRequest)
        {
            Response res = new Response();
            HttpWebRequest req = null;
            try
            {
                Uri uri = new Uri(options.Url);
                req = (HttpWebRequest)WebRequest.Create(uri);
                req.Method = string.IsNullOrEmpty(options.Method) ? "POST" : options.Method;
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                req.ServicePoint.Expect100Continue = false;
                req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;

                if (string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
                    && Plugin.CfgAllowSelfSignedHttps != null
                    && Plugin.CfgAllowSelfSignedHttps.Value
                    && IsPrivateOrLanHost(uri.Host))
                {
                    req.AllowAutoRedirect = false;
                    req.ServerCertificateValidationCallback = ValidatePrivateLanCert;
                }

                if (!string.IsNullOrEmpty(options.ContentType))
                    req.ContentType = options.ContentType;

                if (options.Headers != null)
                {
                    foreach (KeyValuePair<string, string> kv in options.Headers)
                    {
                        if (string.IsNullOrEmpty(kv.Key)) continue;
                        if (string.Equals(kv.Key, "Content-Type", StringComparison.OrdinalIgnoreCase))
                        {
                            req.ContentType = kv.Value ?? "";
                        }
                        else if (string.Equals(kv.Key, "Accept", StringComparison.OrdinalIgnoreCase))
                        {
                            req.Accept = kv.Value ?? "";
                        }
                        else if (string.Equals(kv.Key, "User-Agent", StringComparison.OrdinalIgnoreCase))
                        {
                            req.UserAgent = kv.Value ?? "";
                        }
                        else
                        {
                            req.Headers[kv.Key] = kv.Value ?? "";
                        }
                    }
                }

                if (registerRequest != null) registerRequest(req);

                if (options.BodyBytes != null
                    && !string.Equals(req.Method, "GET", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(req.Method, "HEAD", StringComparison.OrdinalIgnoreCase))
                {
                    req.ContentLength = options.BodyBytes.Length;
                    using (Stream s = req.GetRequestStream())
                    {
                        s.Write(options.BodyBytes, 0, options.BodyBytes.Length);
                    }
                }
                else if (string.Equals(req.Method, "POST", StringComparison.OrdinalIgnoreCase))
                {
                    req.ContentLength = 0;
                }

                using (HttpWebResponse httpResp = (HttpWebResponse)req.GetResponse())
                {
                    ReadHttpWebResponse(httpResp, options.WantBytes, res);
                    res.Ok = res.StatusCode >= 200 && res.StatusCode < 300;
                }
            }
            catch (WebException wex)
            {
                res.Ok = false;
                if (wex.Status == WebExceptionStatus.Timeout || wex.Status == WebExceptionStatus.RequestCanceled)
                {
                    res.TimedOut = true;
                }

                HttpWebResponse errResp = wex.Response as HttpWebResponse;
                if (errResp != null)
                {
                    using (errResp)
                    {
                        ReadHttpWebResponse(errResp, false, res);
                    }
                }

                string msg = wex.Message ?? "WebException";
                if (wex.InnerException != null && !string.IsNullOrEmpty(wex.InnerException.Message))
                    msg += " (" + wex.InnerException.Message + ")";
                res.Error = msg;
            }
            catch (Exception ex)
            {
                res.Ok = false;
                string msg = ex.Message ?? "Transport error";
                if (ex.InnerException != null && !string.IsNullOrEmpty(ex.InnerException.Message))
                    msg += " (" + ex.InnerException.Message + ")";
                res.Error = msg;
            }
            return res;
        }

        static void ReadHttpWebResponse(HttpWebResponse httpResp, bool wantBytes, Response res)
        {
            if (httpResp == null) return;
            res.StatusCode = (int)httpResp.StatusCode;
            res.ContentType = httpResp.ContentType ?? "";

            try
            {
                string ra = httpResp.Headers["Retry-After"];
                if (string.IsNullOrEmpty(ra)) ra = httpResp.Headers["retry-after-ms"];
                if (string.IsNullOrEmpty(ra)) ra = httpResp.Headers["x-ratelimit-reset-after"];
                if (!string.IsNullOrEmpty(ra)) res.RetryAfter = ra.Trim();
            }
            catch { }

            using (Stream stream = httpResp.GetResponseStream())
            {
                if (stream == null) return;
                using (MemoryStream ms = new MemoryStream())
                {
                    byte[] buf = new byte[8192];
                    int read;
                    while ((read = stream.Read(buf, 0, buf.Length)) > 0)
                    {
                        ms.Write(buf, 0, read);
                    }
                    byte[] data = ms.ToArray();
                    if (wantBytes)
                    {
                        res.Bytes = data;
                    }
                    else
                    {
                        res.Text = Encoding.UTF8.GetString(data);
                    }
                }
            }
        }
    }
}
