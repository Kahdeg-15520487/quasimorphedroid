using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using UnityEngine.Networking;

namespace QuasimorphDroid
{
    /// <summary>
    /// Small HTTP helper for the on-device Workshop downloader.
    ///
    /// Mono's managed HttpWebRequest cannot do HTTPS in the Unity Android player (it throws a
    /// NullReferenceException inside TLS setup), while UnityWebRequest uses the player's native
    /// networking stack and works. UnityWebRequest is customised from the main thread, so calls
    /// from the downloader's worker thread are queued here and driven by <see cref="Pump"/>,
    /// which DroidOverlay.Update calls every frame. The worker waits on the job's signal.
    /// </summary>
    public static class DroidHttp
    {
        sealed class Job
        {
            public string Url;
            public string Method;
            public byte[] Body;
            public string ContentType;
            public UnityWebRequest Req;
            public byte[] Bytes;
            public string Text;
            public string Error;
            public int StatusCode;
            public string EResult;
            public string ErrorMessage;
            public Dictionary<string, string> Headers;
            public int TimeoutMs = 60000;
            public readonly ManualResetEventSlim Signal = new ManualResetEventSlim(false);
        }

        /// <summary>A completed HTTP exchange: body text, status and the Steam `x-eresult` / `x-error_message` headers.</summary>
        public sealed class Result
        {
            public byte[] Bytes;
            public string Text;
            public string Error;        // transport error (null on an HTTP response)
            public int StatusCode;
            public string EResult;      // raw x-eresult header, e.g. "1" or "5"
            public string ErrorMessage; // x-error_message header
            public int EResultCode => int.TryParse(EResult, out var n) ? n : 0;
        }

        static readonly Queue<Job> Pending = new Queue<Job>();
        static Job _active;

        public static byte[] Get(string url, int timeoutMs = 30000)
        {
            string ignored;
            return Run(url, UnityWebRequest.kHttpVerbGET, null, null, timeoutMs, out ignored);
        }

        public static byte[] Get(string url, int timeoutMs, out string error)
        {
            return Run(url, UnityWebRequest.kHttpVerbGET, null, null, timeoutMs, out error);
        }

        public static string GetText(string url, int timeoutMs = 30000)
        {
            string error;
            var bytes = Run(url, UnityWebRequest.kHttpVerbGET, null, null, timeoutMs, out error);
            if (error != null) throw new Exception(error);
            return Encoding.UTF8.GetString(bytes);
        }

        public static string PostForm(string url, string body, int timeoutMs = 30000)
        {
            string error;
            var bytes = Run(url, UnityWebRequest.kHttpVerbPOST, Encoding.UTF8.GetBytes(body),
                "application/x-www-form-urlencoded", timeoutMs, out error);
            if (error != null) throw new Exception(error);
            return Encoding.UTF8.GetString(bytes);
        }

        /// <summary>
        /// POST a form (application/x-www-form-urlencoded) and return the body plus the status and the
        /// Steam `x-eresult` / `x-error_message` response headers. Steam's Web API reports a failed call
        /// as HTTP 200 with an `x-eresult` (EResult) header, so the caller needs the headers.
        /// </summary>
        public static Result PostFormEx(string url, string body, int timeoutMs = 30000)
        {
            return RunEx(url, UnityWebRequest.kHttpVerbPOST,
                body == null ? null : Encoding.UTF8.GetBytes(body),
                "application/x-www-form-urlencoded", timeoutMs);
        }

        /// <summary>GET a URL and return the body plus status / `x-eresult` headers.</summary>
        public static Result GetEx(string url, int timeoutMs = 30000)
        {
            return RunEx(url, UnityWebRequest.kHttpVerbGET, null, null, timeoutMs);
        }

        /// <summary>
        /// PUT raw bytes to a URL with extra request headers (Steam Cloud uploads PUT the file body to a
        /// signed Google Storage URL with the headers Steam's ClientBeginFileUpload handed out).
        /// Content-Length is left to UnityWebRequest (it sets the upload length itself).
        /// </summary>
        public static Result Put(string url, byte[] body, Dictionary<string, string> headers, int timeoutMs = 120000)
        {
            var r = RunEx(url, "PUT", body ?? new byte[0], null, timeoutMs, headers);
            return r;
        }

        /// <summary>Returns the body, or null with <paramref name="error"/> set. Never throws on network errors.</summary>
        static byte[] Run(string url, string method, byte[] body, string contentType, int timeoutMs, out string error)
        {
            var r = RunEx(url, method, body, contentType, timeoutMs);
            error = r.Error;
            return r.Error == null ? r.Bytes : null;
        }

        static Result RunEx(string url, string method, byte[] body, string contentType, int timeoutMs, Dictionary<string, string> headers = null)
        {
            var job = new Job { Url = url, Method = method, Body = body, ContentType = contentType, Headers = headers, TimeoutMs = timeoutMs };
            lock (Pending) Pending.Enqueue(job);
            if (!job.Signal.Wait(timeoutMs))
            {
                return new Result { Error = "http timeout: " + url };
            }
            return new Result
            {
                Error = job.Error,
                Bytes = job.Error == null ? job.Bytes : null,
                Text = job.Error == null ? job.Text : null,
                StatusCode = job.StatusCode,
                EResult = job.EResult,
                ErrorMessage = job.ErrorMessage
            };
        }

        /// <summary>Main thread only: start the next queued request and harvest the active one.</summary>
        public static void Pump()
        {
            try
            {
                if (_active == null)
                {
                    lock (Pending)
                    {
                        if (Pending.Count > 0) _active = Pending.Dequeue();
                    }
                    if (_active != null) Start(_active);
                }
                if (_active != null && _active.Req.isDone)
                {
                    var job = _active;
                    _active = null;
                    Finish(job);
                }
            }
            catch (Exception e)
            {
                DroidLog.Write("http pump: " + e);
                if (_active != null)
                {
                    var job = _active;
                    _active = null;
                    try { job.Req?.Dispose(); } catch { }
                    job.Error = "http pump: " + e.Message;
                    job.Signal.Set();
                }
            }
        }

        static void Start(Job job)
        {
            var req = new UnityWebRequest(job.Url, job.Method);
            if (job.Body != null)
            {
                req.uploadHandler = new UploadHandlerRaw(job.Body);
                if (!string.IsNullOrEmpty(job.ContentType)) req.SetRequestHeader("Content-Type", job.ContentType);
            }
            if (job.Headers != null)
            {
                foreach (var kv in job.Headers)
                {
                    if (string.IsNullOrEmpty(kv.Key) || kv.Value == null) continue;
                    if (string.Equals(kv.Key, "Content-Length", StringComparison.OrdinalIgnoreCase)) continue;  // set from the upload handler
                    if (string.Equals(kv.Key, "Content-Type", StringComparison.OrdinalIgnoreCase) && job.ContentType != null) continue;
                    try { req.SetRequestHeader(kv.Key, kv.Value); } catch { }
                }
            }
            req.downloadHandler = new DownloadHandlerBuffer();
            req.timeout = Math.Max(5, job.TimeoutMs / 1000);
            req.SendWebRequest();
            job.Req = req;
        }

        static void Finish(Job job)
        {
            var req = job.Req;
            try
            {
                job.StatusCode = (int)req.responseCode;
                try { job.EResult = req.GetResponseHeader("x-eresult"); } catch { }
                try { job.ErrorMessage = req.GetResponseHeader("x-error_message"); } catch { }
                job.Text = req.downloadHandler != null ? req.downloadHandler.text : null;
                if (req.result == UnityWebRequest.Result.Success)
                {
                    job.Bytes = req.downloadHandler.data;
                }
                else if (req.responseCode >= 200 && req.responseCode < 300)
                {
                    // Steam answers failed service calls with HTTP 200 + x-eresult; keep the body
                    job.Error = null;
                }
                else
                {
                    job.Error = "http " + req.responseCode + " " + req.error + " (" + job.Url + ")";
                }
            }
            catch (Exception e)
            {
                job.Error = "http: " + e.Message;
            }
            finally
            {
                try { req.Dispose(); } catch { }
                job.Signal.Set();
            }
        }
    }
}
