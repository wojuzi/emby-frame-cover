using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using DiscUtils.Udf;

namespace FrameCover
{
    /// <summary>可随机读取的 HTTP 流（Range + 块缓存）。用于按需读云端 ISO。</summary>
    internal sealed class HttpRangeStream : Stream
    {
        private readonly HttpClient _http;
        private readonly string _url;
        private readonly long _length;
        private long _pos;
        private const int BlockSize = 8 * 1024 * 1024;
        private const int MaxBlocks = 40;
        private readonly Dictionary<long, byte[]> _cache = new Dictionary<long, byte[]>();
        private readonly LinkedList<long> _lru = new LinkedList<long>();
        private readonly object _lock = new object();
        public long Requests;
        public long Downloaded;

        public HttpRangeStream(string url)
        {
            _url = url;
            var handler = new HttpClientHandler { AutomaticDecompression = DecompressionMethods.None };
            _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(180) };
            HttpRangeStream2.SetKeepAlive(_http);
            var req = new HttpRequestMessage(HttpMethod.Head, url);
            var resp = _http.SendAsync(req).GetAwaiter().GetResult();
            resp.EnsureSuccessStatusCode();
            _length = resp.Content.Headers.ContentLength ?? 0;
            if (_length <= 0) throw new IOException("拿不到文件大小");
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _length;
        public override long Position { get => _pos; set => _pos = value; }
        public override void Flush() { }

        private byte[] GetBlock(long index)
        {
            lock (_lock)
            {
                if (_cache.TryGetValue(index, out var hit)) { _lru.Remove(index); _lru.AddFirst(index); return hit; }
            }
            long start = index * BlockSize;
            long end = Math.Min(start + BlockSize - 1, _length - 1);
            var req = new HttpRequestMessage(HttpMethod.Get, _url);
            req.Headers.Range = new RangeHeaderValue(start, end);
            var resp = _http.SendAsync(req).GetAwaiter().GetResult();
            resp.EnsureSuccessStatusCode();
            var data = resp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            Interlocked.Increment(ref Requests);
            Interlocked.Add(ref Downloaded, data.Length);
            lock (_lock)
            {
                _cache[index] = data;
                _lru.AddFirst(index);
                while (_lru.Count > MaxBlocks) { var last = _lru.Last.Value; _lru.RemoveLast(); _cache.Remove(last); }
            }
            return data;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos >= _length) return 0;
            int total = 0;
            while (count > 0 && _pos < _length)
            {
                long bi = _pos / BlockSize;
                int inBlock = (int)(_pos % BlockSize);
                var blk = GetBlock(bi);
                if (inBlock >= blk.Length) break;
                int n = Math.Min(count, blk.Length - inBlock);
                n = (int)Math.Min(n, _length - _pos);
                Array.Copy(blk, inBlock, buffer, offset, n);
                _pos += n; offset += n; count -= n; total += n;
            }
            return total;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            long np = origin == SeekOrigin.Begin ? offset : origin == SeekOrigin.Current ? _pos + offset : _length + offset;
            _pos = Math.Max(0, np);
            return _pos;
        }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    internal static class HttpRangeStream2
    {
        public static void SetKeepAlive(HttpClient http)
        {
            try
            {
                http.DefaultRequestHeaders.ConnectionClose = false;
                http.DefaultRequestHeaders.UserAgent.ParseAdd("FrameCover/1.2");
            }
            catch { }
        }
    }

    /// <summary>把 ISO 里的某个文件用本地 HTTP 暴露出去，支持 Range，ffmpeg 可以直接当网络流播。</summary>
    internal sealed class M2tsBridge : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly Stream _file;
        private readonly long _length;
        private readonly object _ioLock = new object();
        private volatile bool _stop;

        public int Port { get; }
        public string FileName { get; }
        public long FileSize => _length;

        public M2tsBridge(Stream file)
        {
            _file = file;
            _length = file.Length;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            FileName = "main.m2ts";
            new Thread(AcceptLoop) { IsBackground = true, Name = "FrameCoverBridge" }.Start();
        }

        public string Url => $"http://127.0.0.1:{Port}/{FileName}";

        private void AcceptLoop()
        {
            while (!_stop)
            {
                TcpClient c;
                try { c = _listener.AcceptTcpClient(); } catch { return; }
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try { Handle(c); }
                    catch { }
                    finally { try { c.Close(); } catch { } }
                });
            }
        }

        private void Handle(TcpClient c)
        {
            c.ReceiveTimeout = 120000;
            c.SendTimeout = 120000;
            var ns = c.GetStream();
            var reader = new StreamReader(ns, Encoding.ASCII, false, 1024, true);
            string requestLine = reader.ReadLine();
            if (string.IsNullOrEmpty(requestLine)) return;

            long from = 0;
            long to = _length - 1;
            bool hasRange = false;
            string h;
            while (!string.IsNullOrEmpty(h = reader.ReadLine()))
            {
                if (h.StartsWith("Range:", StringComparison.OrdinalIgnoreCase))
                {
                    hasRange = true;
                    var v = h.Substring(6).Trim();
                    int eq = v.IndexOf('=');
                    if (eq >= 0) v = v.Substring(eq + 1);
                    var parts = v.Split('-');
                    long.TryParse(parts[0], out from);
                    if (parts.Length > 1 && !string.IsNullOrWhiteSpace(parts[1])) long.TryParse(parts[1], out to);
                    if (to >= _length) to = _length - 1;
                }
            }
            if (from > to) { from = to; }

            long size = to - from + 1;
            var head = (hasRange ? "HTTP/1.1 206 Partial Content" : "HTTP/1.1 200 OK") + "\r\n" +
                       "Content-Type: video/mp2t\r\n" +
                       "Accept-Ranges: bytes\r\n" +
                       "Content-Length: " + size.ToString() + "\r\n" +
                       (hasRange ? "Content-Range: bytes " + from + "-" + to + "/" + _length + "\r\n" : "") +
                       "Connection: close\r\n\r\n";
            var hb = Encoding.ASCII.GetBytes(head);
            ns.Write(hb, 0, hb.Length);

            if (requestLine.StartsWith("HEAD", StringComparison.OrdinalIgnoreCase)) return;

            var buf = new byte[262144];
            long left = size;
            long pos = from;
            while (left > 0 && !_stop)
            {
                int want = (int)Math.Min(buf.Length, left);
                int n;
                lock (_ioLock)
                {
                    _file.Seek(pos, SeekOrigin.Begin);
                    n = _file.Read(buf, 0, want);
                }
                if (n <= 0) break;
                ns.Write(buf, 0, n);
                pos += n;
                left -= n;
            }
        }

        public void Dispose()
        {
            _stop = true;
            try { _listener.Stop(); } catch { }
            try { _file.Dispose(); } catch { }
        }
    }

    /// <summary>ISO 原盘 → m2ts 的解析与桥接，带缓存，避免每次抽帧都重新解析。</summary>
    internal static class IsoBridge
    {
        private sealed class Entry
        {
            public M2tsBridge Bridge;
            public DateTime LastUsed;
            public string M2tsName;
            public long IsoSize;
        }

        private static readonly object _lock = new object();
        private static readonly Dictionary<string, Entry> _cache = new Dictionary<string, Entry>();

        public static bool IsDiscImage(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            var l = s.ToLowerInvariant();
            return l.EndsWith(".iso") || l.EndsWith(".img") || l.EndsWith(".mdf") || l.EndsWith(".nrg")
                || l.Contains(".iso?") || l.Contains(".iso&") || l.Contains(".iso\"");
        }

        /// <summary>拿到可播放的 m2ts 本地地址；失败返回 null 并给出原因。</summary>
        public static string Resolve(string isoLocation, out string log)
        {
            log = "";
            try
            {
                lock (_lock)
                {
                    Prune();
                    if (_cache.TryGetValue(isoLocation, out var e))
                    {
                        e.LastUsed = DateTime.UtcNow;
                        log = "复用已解析的 ISO：" + e.M2tsName;
                        return e.Bridge.Url;
                    }
                }

                var sw = Stopwatch.StartNew();
                Stream src;
                bool isHttp = isoLocation.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                              isoLocation.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
                if (isHttp) src = new HttpRangeStream(isoLocation);
                else src = new FileStream(isoLocation, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, true);

                var udf = new UdfReader(src);

                // 注意：下面全部用显式循环，不用捕获 udf 的 lambda。
                // 捕获会把 UdfReader 变成编译器生成类的字段类型，Emby 启动反射扫描时会因此报一堆找不到 DiscUtils 的错误。
                string bdmv = null;
                var topNames = new List<string>();
                foreach (var p in udf.GetDirectories(""))
                {
                    var leaf = Leaf(p);
                    topNames.Add(leaf);
                    if (bdmv == null && leaf.Equals("BDMV", StringComparison.OrdinalIgnoreCase)) bdmv = p;
                }
                if (bdmv == null)
                {
                    log = "ISO 里没有 BDMV 目录（可能是 DVD 或数据盘），目录有：" + string.Join(",", topNames);
                    src.Dispose();
                    return null;
                }

                string streamDir = null;
                foreach (var p in udf.GetDirectories(bdmv))
                {
                    if (Leaf(p).Equals("STREAM", StringComparison.OrdinalIgnoreCase)) { streamDir = p; break; }
                }
                if (streamDir == null) { log = "BDMV 里没有 STREAM 目录"; src.Dispose(); return null; }

                long bestLen = -1;
                string bestPath = null, bestName = null;
                int m2tsCount = 0;
                foreach (var p in udf.GetFiles(streamDir))
                {
                    m2tsCount++;
                    long len = udf.GetFileInfo(p).Length;
                    if (len > bestLen) { bestLen = len; bestPath = p; bestName = Leaf(p); }
                }
                if (bestPath == null) { log = "BDMV/STREAM 里没有 m2ts"; src.Dispose(); return null; }

                var fs = udf.OpenFile(bestPath, FileMode.Open, FileAccess.Read);
                var bridge = new M2tsBridge(fs);

                lock (_lock)
                {
                    _cache[isoLocation] = new Entry { Bridge = bridge, LastUsed = DateTime.UtcNow, M2tsName = bestName, IsoSize = src.Length };
                }
                log = string.Format("ISO 解析成功：{0}（{1:F1}GB 里的 {2}，{3:F1}GB），耗时 {4:F1}s，共 {5} 个 m2ts",
                    Leaf(isoLocation), src.Length / 1073741824.0, bestName, bestLen / 1073741824.0,
                    sw.Elapsed.TotalSeconds, m2tsCount);
                return bridge.Url;
            }
            catch (Exception ex)
            {
                log = "ISO 解析失败：" + ex.GetType().Name + " " + ex.Message;
                return null;
            }
        }

        // DiscUtils 返回的路径分隔符跟系统有关（Linux 下会是 "\BDMV\STREAM"），统一按末段比
        private static string Leaf(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            var parts = path.Split('/', '\\');
            for (int i = parts.Length - 1; i >= 0; i--)
            {
                if (!string.IsNullOrEmpty(parts[i])) return parts[i];
            }
            return "";
        }

        private static void Prune()
        {
            var now = DateTime.UtcNow;
            var dead = _cache.Where(kv => (now - kv.Value.LastUsed).TotalMinutes > 10).Select(kv => kv.Key).ToList();
            foreach (var k in dead)
            {
                try { _cache[k].Bridge.Dispose(); } catch { }
                _cache.Remove(k);
            }
        }

        public static void Shutdown()
        {
            lock (_lock)
            {
                foreach (var e in _cache.Values) { try { e.Bridge.Dispose(); } catch { } }
                _cache.Clear();
            }
        }
    }
}
