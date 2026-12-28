using System.Collections.Generic;
using System.IO;
using Terraria;

namespace TerraBlind
{
    public static class DiagLog
    {
        private static readonly object _lock = new object();
        private static readonly Queue<(string path, string line)> _pending = new();
        private static System.Threading.Tasks.Task _writer;

        internal static void Append(string path, string line)
        {
            lock (_lock)
            {
                while (_pending.Count >= RingSize) System.Threading.Monitor.Wait(_lock);
                _pending.Enqueue((path, line));
                _writer ??= System.Threading.Tasks.Task.Run(Drain);
            }
        }

        private static void Drain()
        {
            while (true)
            {
                string path, line;
                lock (_lock)
                {
                    if (_pending.Count == 0)
                    {
                        _writer = null;
                        return;
                    }
                    (path, line) = _pending.Dequeue();
                    if (_pending.Count > 0 && _pending.Peek().path == path)
                    {
                        var batch = new System.Text.StringBuilder(line);
                        while (_pending.Count > 0 && _pending.Peek().path == path)
                            batch.Append(_pending.Dequeue().line);
                        line = batch.ToString();
                    }
                    System.Threading.Monitor.PulseAll(_lock);
                }
                try { File.AppendAllText(path, line); } catch { }
            }
        }

        internal static void Flush()
        {
            System.Threading.Tasks.Task writer;
            lock (_lock) writer = _writer;
            writer?.Wait();
        }
        private static string _logPath;
        private static string _eventsPath;
        private static string _runPath;   // when set, Write goes here (one file per execution) instead of the shared log
        private static string _runsDir;
        private static readonly Dictionary<string, int> _runNumbers = new();

        // Begin a per-execution log file. name = caller-built "sx_sy__gx_gy"; collisions get _2, _3, ... suffixes so
        // repeated runs between the same cells stay separate. all subsequent Write() calls land in this file until the
        // next StartRun / EndRun. returns the final path.
        public static string StartRun(string name)
        {
            _ = LogPath;
            lock (_lock)
            {
                try
                {
                    if (_runsDir == null)
                    {
                        _runsDir = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(_logPath), "runs");
                        Directory.CreateDirectory(_runsDir);
                    }
                    _runNumbers.TryGetValue(name, out int n);
                    do
                    {
                        n++;
                        _runPath = Path.Combine(_runsDir, n == 1 ? name + ".log" : $"{name}_{n}.log");
                    } while (File.Exists(_runPath));
                    _runNumbers[name] = n;
                }
                catch { _runPath = null; }
                return _runPath;
            }
        }

        public static void EndRun() { lock (_lock) { _runPath = null; } }

        private const int RingSize = 1800;
        private static readonly string[] _ring = new string[RingSize];
        private static int _ringHead = 0;

        // 换目录了就把缓存的路径丢掉,下次写日志重新取 --- 不清的话第二局还写第一局的文件
        internal static void ResetPaths()
        {
            lock (_lock)
            {
                _runNumbers.Clear();
                _logPath = _eventsPath = _runsDir = _runPath = null;
            }
        }

        private static string LogPath
        {
            get
            {
                if (_logPath != null) return _logPath;
                try
                {
                    string dir = LogRoot.Dir;
                    if (string.IsNullOrEmpty(dir)) { _logPath = ""; return _logPath; }
                    _logPath = System.IO.Path.Combine(dir, "jump_trace.log");
                    _eventsPath = System.IO.Path.Combine(dir, "nav_events.jsonl");
                }
                catch { _logPath = ""; }
                return _logPath;
            }
        }

        // 逐帧追踪默认关:候选表/邻居/分段每行几千字符,8370 行里 5000 行是它们,真正的事件淹在里面。
        // 追某个具体 bug 时用 /trace 打开。事件走 EventLog,不受这个开关影响。
        public static bool Trace = false;

        public static void Write(string msg)
        {
            string p = _runPath ?? LogPath;
            if (string.IsNullOrEmpty(p)) return;
            Append(p, $"{Main.GameUpdateCount} {msg}\n");
        }

        // 高频逐帧诊断走这个。Trace 关着就是一次布尔判断,零 IO、零字符串拼接(调用方用 interpolation 时仍会拼,
        // 所以热点处要自己先判 if (DiagLog.Trace))。
        public static void Trc(string msg) { if (Trace) Write(msg); }

        public static void JumpTrace(string msg) => Write(msg);

        public static void WriteEvent(string json)
        {
            _ = LogPath;
            if (string.IsNullOrEmpty(_eventsPath)) return;
            try
            {
                lock (_lock)
                {
                    _ring[_ringHead] = json;
                    _ringHead = (_ringHead + 1) % RingSize;
                    Append(_eventsPath, json + "\n");
                }
            }
            catch { }
        }

        public static List<string> FlushWindow(int maxEvents = 1200)
        {
            lock (_lock)
            {
                var result = new List<string>();
                for (int i = 0; i < RingSize; i++)
                {
                    int idx = (_ringHead - 1 - i + RingSize) % RingSize;
                    if (_ring[idx] == null) break;
                    result.Add(_ring[idx]);
                    if (result.Count >= maxEvents) break;
                }
                result.Reverse();
                return result;
            }
        }

        public static string BuildReportDir()
        {
            _ = LogPath;
            if (string.IsNullOrEmpty(_eventsPath)) return "";
            return System.IO.Path.Combine(System.IO.Path.GetDirectoryName(_eventsPath), "debug_reports");
        }

        public static void WriteDebugReport(string triggeredBy, string triggerReason)
        {
            string dir = BuildReportDir();
            if (string.IsNullOrEmpty(dir)) return;
            try
            {
                Directory.CreateDirectory(dir);
                var p = Main.LocalPlayer;
                int pcx = p != null ? (int)((p.position.X + p.width / 2f) / 16f) : 0;
                int pcy = p != null ? (int)((p.position.Y + p.height) / 16f) : 0;
                float vx = p?.velocity.X ?? 0f;
                float vy = p?.velocity.Y ?? 0f;

                var window = FlushWindow(300);
                var sb = new System.Text.StringBuilder();
                sb.Append("{\"triggered_by\":{\"reason\":\"").Append(triggerReason)
                  .Append("\",\"triggered_by\":\"").Append(triggeredBy)
                  .Append("\",\"tick\":").Append(Main.GameUpdateCount).Append("}");

                sb.Append(",\"pre_window\":[");
                for (int i = 0; i < window.Count; i++) { if (i > 0) sb.Append(','); sb.Append(window[i]); }
                sb.Append("]");

                sb.Append(",\"state\":{\"px\":").Append(pcx).Append(",\"py\":").Append(pcy)
                  .Append(",\"vx\":").Append(vx.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture))
                  .Append(",\"vy\":").Append(vy.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture))
                  .Append(",\"nav_state\":\"").Append(NavCoordinator.State).Append("\"")
                  .Append(",\"fail_reason\":\"").Append(NavCoordinator.FailReason).Append("\"")
                  .Append("}");

                sb.Append("}");

                string fname = System.IO.Path.Combine(dir, $"{Main.GameUpdateCount}_{triggeredBy}.json");
                lock (_lock) { File.WriteAllText(fname, sb.ToString()); }
                Write($"[debug] report written: {fname}");
            }
            catch { }
        }
    }
}
