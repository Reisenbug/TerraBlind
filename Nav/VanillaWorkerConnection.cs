using System;
using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Terraria;
using Terraria.ID;

namespace TerraBlind;

public sealed class VanillaWorkerConnection : IDisposable
{
    Process process;
    TcpClient client;
    StreamReader reader;
    NetworkStream stream;
    readonly ArrayBufferWriter<byte> outgoing = new();
    readonly SemaphoreSlim serial = new(1);
    readonly object scheduling = new();
    CancellationTokenSource lookahead;
    readonly SemaphoreSlim writes = new(1);
    long nextRequest;
    TextWriter log;
    readonly object lifetime = new();
    bool started, disposed;
    public JsonObject StartupTiming { get; } = new();
    public bool Alive => !disposed && process != null && started && !process.HasExited;

    public static async Task<VanillaWorkerConnection> Start(byte[] package, string world, CancellationToken cancellation)
    {
        var worker = new VanillaWorkerConnection();
        var timer = Stopwatch.StartNew();
        try
        {
            string root = Path.Combine(Path.GetTempPath(), "terrablind-vnav-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(root, "Mods"));
            await File.WriteAllBytesAsync(Path.Combine(root, "Mods", "Forecast.tmod"), package, cancellation);
            await File.WriteAllTextAsync(Path.Combine(root, "Mods", "enabled.json"), "[\"Forecast\"]", cancellation);
            File.Copy(world, Path.Combine(root, "World.wld"));
            worker.StartupTiming["files_ready_ms"] = timer.Elapsed.TotalMilliseconds;
            var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
            string assembly = typeof(Terraria.Main).Assembly.Location;
            var info = new ProcessStartInfo(Environment.ProcessPath) { WorkingDirectory = Path.GetDirectoryName(assembly),
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string arg in new[] { assembly, "-server", "-nosteam", "-tmlsavedirectory", root, "-world", Path.Combine(root, "World.wld"),
                "-vanillaforecastport", port.ToString() }) info.ArgumentList.Add(arg);
            var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            worker.log = TextWriter.Synchronized(new StreamWriter(Path.Combine(root, "worker.log")) { AutoFlush = true });
            worker.process = new Process { StartInfo = info, EnableRaisingEvents = true };
            worker.process.OutputDataReceived += (_, output) =>
            {
                if (output.Data == null) return;
                lock (worker.lifetime)
                {
                    double elapsed = timer.Elapsed.TotalMilliseconds;
                    worker.log?.WriteLine($"[{elapsed:0.000} ms] {output.Data}");
                    string stage = output.Data.StartsWith("Finding Mods") ? "mods_begin_ms"
                        : output.Data.StartsWith("Loading world data") ? "world_begin_ms"
                        : output.Data.StartsWith("Settling liquids") ? "liquids_begin_ms"
                        : output.Data.Contains("Running engine preload") ? "preload_begin_ms"
                        : output.Data.Contains("VANILLA_FORECAST_READY") ? "ready_ms" : null;
                    if (stage != null && !worker.StartupTiming.ContainsKey(stage)) worker.StartupTiming[stage] = elapsed;
                }
                if (output.Data.Contains("VANILLA_FORECAST_READY")) ready.TrySetResult(true);
            };
            worker.process.ErrorDataReceived += (_, output) => { if (output.Data != null) lock (worker.lifetime) worker.log?.WriteLine(output.Data); };
            worker.process.Exited += (_, _) => ready.TrySetException(new IOException("推演进程退出：" + root + "/worker.log"));
            lock (worker.lifetime)
            {
                AppDomain.CurrentDomain.ProcessExit += worker.OnProcessExit;
                worker.process.Start();
                worker.started = true;
            }
            worker.process.BeginOutputReadLine(); worker.process.BeginErrorReadLine();
            using var registration = cancellation.Register(worker.Dispose);
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(90), cancellation);
            worker.client = new TcpClient { NoDelay = true };
            await worker.client.ConnectAsync(IPAddress.Loopback, port, cancellation);
            worker.stream = worker.client.GetStream();
            worker.reader = new StreamReader(worker.stream);
            lock (worker.lifetime) worker.StartupTiming["connected_ms"] = timer.Elapsed.TotalMilliseconds;
            return worker;
        }
        catch { worker.client?.Dispose(); worker.Dispose(); throw; }
    }

    static JsonObject WorkerRequest(JsonObject request)
    {
        if (request["snapshot"] is not JsonObject state || state["tiles"] == null) return request;
        var data = VanillaFrame.ReadTiles(state);
        bool changed = false;
        for (int i = 0; i < data.Length; i += 10)
        {
            if (data[i + 2] >= WallID.Count)
            {
                data[i + 2] = 0;
                changed = true;
            }
            int type = data[i + 1];
            if (type < TileID.Count) continue;
            changed = true;
            if (type >= Main.tileSolid.Length) throw new InvalidDataException($"Unknown terrain type {type}");
            // The worker has its own content registry. Preserve collision, never send a foreign ID.
            if (Main.tileSolidTop[type]) data[i + 1] = TileID.Platforms;
            else if (Main.tileSolid[type]) data[i + 1] = TileID.Stone;
            else if (Main.tileRope[type]) data[i + 1] = TileID.Rope;
            else data[i] = data[i + 1] = 0;
            data[i + 3] = data[i + 4] = 0;
        }
        if (!changed) return request;
        var wire = request.DeepClone().AsObject();
        wire["snapshot"]["tiles"] = VanillaFrame.PackInts(data);
        return wire;
    }

    async Task Write(JsonObject request)
    {
        await writes.WaitAsync();
        try
        {
            outgoing.ResetWrittenCount();
            using (var json = new Utf8JsonWriter(outgoing)) WorkerRequest(request).WriteTo(json);
            outgoing.GetSpan(1)[0] = (byte)'\n';
            outgoing.Advance(1);
            await stream.WriteAsync(outgoing.WrittenMemory);
        }
        finally { writes.Release(); }
    }

    async Task Cancel(long id)
    {
        try { await Write(new JsonObject { ["command"] = "cancel", ["request_id"] = id }); }
        catch (Exception error) when (error is IOException or ObjectDisposedException) { }
    }

    internal bool ReadyForOptionalRequest => serial.CurrentCount > 0;

    public async Task<JsonObject> Send(JsonObject request, CancellationToken cancellation = default, bool waitForSlot = true)
    {
        long queuedAt = Stopwatch.GetTimestamp();
        var caller = cancellation;
        if (waitForSlot)
        {
            Task slot;
            lock (scheduling)
            {
                slot = serial.WaitAsync(cancellation);
                if (!slot.IsCompleted) lookahead?.Cancel();
            }
            await slot;
        }
        else
        {
            bool speculative = request["terminal"]?.GetValue<bool>() == false;
            lock (scheduling)
            {
                if (!serial.Wait(0, cancellation)) return null;
                if (speculative)
                {
                    lookahead = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                    cancellation = lookahead.Token;
                }
            }
        }
        try
        {
            var timer = Stopwatch.StartNew();
            double queueMs = Stopwatch.GetElapsedTime(queuedAt).TotalMilliseconds;
            cancellation.ThrowIfCancellationRequested();
            long id = Interlocked.Increment(ref nextRequest);
            request["request_id"] = id;
            long writeStartedAt = Stopwatch.GetTimestamp();
            await Write(request);
            double writeMs = Stopwatch.GetElapsedTime(writeStartedAt).TotalMilliseconds;
            using var registration = cancellation.Register(() => _ = Cancel(id));
            long responseStartedAt = Stopwatch.GetTimestamp();
            string line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(request["command"]?.GetValue<string>() == "reachability" ? 120 : 20));
            double responseMs = Stopwatch.GetElapsedTime(responseStartedAt).TotalMilliseconds;
            var result = JsonNode.Parse(line ?? throw new IOException("推演连接已断开")).AsObject();
            cancellation.ThrowIfCancellationRequested();
            if (result["request_id"]?.GetValue<long>() != id && result["error"] == null)
                throw new IOException("推演响应与请求不匹配");
            if (result["error"] != null) throw new InvalidOperationException(result["error"].GetValue<string>());
            result["roundtrip_ms"] = timer.Elapsed.TotalMilliseconds;
            result["queue_ms"] = queueMs;
            result["write_ms"] = writeMs;
            result["response_wait_ms"] = responseMs;
            return result;
        }
        catch (OperationCanceledException) when (lookahead != null && !caller.IsCancellationRequested && cancellation.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            lock (scheduling)
            {
                lookahead?.Dispose();
                lookahead = null;
                serial.Release();
            }
        }
    }

    void OnProcessExit(object sender, EventArgs args) => Dispose();

    public void Dispose()
    {
        lock (lifetime)
        {
            if (disposed) return;
            disposed = true;
            try
            {
                client?.Dispose();
                if (started && !process.HasExited) process.Kill(true);
                if (started) process.WaitForExit(1000);
            }
            catch (InvalidOperationException) when (started && process.HasExited) { }
            finally
            {
                AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
                process?.Dispose(); process = null;
                log?.Dispose(); log = null;
            }
        }
    }
}
