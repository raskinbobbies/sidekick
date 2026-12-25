using System;
using System.IO;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Sidekick;

internal static class Probe
{
    public static bool Valid(string id) => Regex.IsMatch(id, @"\A[A-Za-z0-9][A-Za-z0-9:_-]{0,199}\z", RegexOptions.CultureInvariant);
    public static async Task<string> Read(string id, CancellationToken token)
    {
        using var data = await Query(id, 0, token);
        return data.RootElement.GetProperty("thread").GetProperty("status").GetString() switch
        {
            "running" => "Working",
            "idle" => "Idle",
            "completed" => "Completed",
            "failed" => "Failed",
            "waiting" => "Waiting",
            "queued" => "Queued",
            _ => "Other"
        };
    }
    public static async Task<JsonDocument> Query(string id, int messages, CancellationToken token)
    {
        if (!Valid(id) || messages is not (0 or 1)) throw new ArgumentException("Invalid thread query.");
        var bin = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".t3", "bin");
        if (!File.Exists(Path.Combine(bin, "t3.cmd"))) throw new FileNotFoundException();
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                WorkingDirectory = bin,
                Arguments = $@"/d /v:off /c .\t3.cmd thread show {id} --messages {messages} --json",
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(6));
        process.Start();
        try
        {
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, deadline.Token);
            var buf = new char[65536];
            var count = await process.StandardOutput.ReadBlockAsync(buf.AsMemory(), deadline.Token);
            if (count == buf.Length) throw new InvalidDataException();
            await process.WaitForExitAsync(deadline.Token);
            await errors;
            if (process.ExitCode != 0) throw new InvalidDataException();
            var data = JsonDocument.Parse(buf.AsMemory(0, count));
            var thread = data.RootElement.GetProperty("thread");
            if (thread.GetProperty("threadId").GetString() != id) { data.Dispose(); throw new InvalidDataException(); }
            return data;
        }
        finally
        {
            if (!process.HasExited) { try { process.Kill(true); } catch (InvalidOperationException) { } }
        }
    }
}

internal sealed class Trial : IDisposable
{
    public readonly int Mode;
    public readonly long Start = Environment.TickCount64;
    private readonly string id;
    private readonly CancellationTokenSource stop = new();
    private long nextRead;
    private bool reading;
    private long nextDisplay;
    public int Cycles { get; private set; }
    public int Changes;
    public int Faults;
    private int samples;
    private string last = "–";
    public string? Error;
    public bool Visible { get; private set; }
    public bool Done { get; private set; }
    public Trial(int mode, string id) { Mode = mode; this.id = id; }
    public string Summary => $"{Cycles} cycles   ·   {Changes} foreground changes   ·   {Faults} focus faults\n{samples} CLI reads   ·   {last}";
    public void Step(long now)
    {
        long ms = now - Start;
        Done = ms >= (Mode == 0 ? 60000 : 300000);
        if (Mode >= 3 && !Done && ms >= nextRead && !reading)
        {
            nextRead = ms + 10000;
            _ = Sample(stop.Token);
        }
        if (Mode is 0 or 2 or 4)
        {
            int interval = Mode == 0 ? 600 : 3000;
            // Never credit skipped cycles after a stalled dispatcher.
            if (Done || ms >= nextDisplay)
            {
                if (Visible) Cycles++;
                Visible = !Done && !Visible;
                nextDisplay = Math.Max(nextDisplay + interval / 2, ms + 1);
            }
        }
    }
    private async Task Sample(CancellationToken token)
    {
        reading = true;
        var sw = Stopwatch.StartNew();
        try
        {
            var state = await Probe.Read(id, token);
            samples++;
            last = $"{state} in {sw.ElapsedMilliseconds} ms";
        }
        catch (Exception) { if (!token.IsCancellationRequested) Error = "Could not read that T3 thread. Check ID and CLI."; }
        finally { reading = false; }
    }
    public void Dispose() { stop.Cancel(); stop.Dispose(); }
}
