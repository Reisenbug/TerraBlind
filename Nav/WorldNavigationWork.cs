using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Terraria;
using Terraria.ModLoader;

namespace TerraBlind;

public sealed class WorldNavigationWork : ModSystem
{
    static readonly object gate = new();
    static readonly HashSet<Task> jobs = new();
    static CancellationTokenSource lifetime = new();

    public override void Load()
    {
        On_WorldGen.clearWorld += BeforeClearWorld;
        On_Main.UnloadContent += BeforeUnloadContent;
        if (Main.instance != null) Main.instance.Exiting += BeforeExit;
    }

    public override void Unload()
    {
        StopAndWait();
        On_WorldGen.clearWorld -= BeforeClearWorld;
        On_Main.UnloadContent -= BeforeUnloadContent;
        if (Main.instance != null) Main.instance.Exiting -= BeforeExit;
    }

    public override void OnWorldLoad()
    {
        StopAndWait();
        lock (gate)
        {
            lifetime.Dispose();
            lifetime = new CancellationTokenSource();
        }
    }

    public override void OnWorldUnload() => StopAndWait();

    static void BeforeClearWorld(On_WorldGen.orig_clearWorld original)
    {
        StopAndWait();
        original();
    }

    static void BeforeUnloadContent(On_Main.orig_UnloadContent original, Main game)
    {
        StopAndWait();
        original(game);
    }

    static void BeforeExit(object sender, EventArgs args) => StopAndWait();

    internal static Task Run(Action<CancellationToken> work) => Run(token => { work(token); return true; });

    internal static Task<T> Run<T>(Func<CancellationToken, T> work) => RunAsync(token => Task.FromResult(work(token)));

    internal static Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> work)
    {
        lock (gate)
        {
            var token = lifetime.Token;
            if (token.IsCancellationRequested) return Task.FromCanceled<T>(token);
            jobs.RemoveWhere(job => job.IsCompleted);
            var task = Task.Run(() => work(token), token);
            jobs.Add(task);
            return task;
        }
    }

    static void StopAndWait()
    {
        Task[] pending;
        lock (gate)
        {
            lifetime.Cancel();
            pending = jobs.Where(job => !job.IsCompleted).ToArray();
        }
        if (pending.Length == 0) return;
        try { Task.WhenAll(pending).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        catch (Exception error) { DiagLog.Write($"[nav-world] plan stopped with {error.GetType().Name}"); }
        DiagLog.Write($"[nav-world] drained {pending.Length} background navigation jobs");
    }
}
