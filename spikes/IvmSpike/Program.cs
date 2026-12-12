using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using IvmSpike;

var started = Stopwatch.StartNew();
var opts = new Dictionary<string, string>(StringComparer.Ordinal);
for (var i = 1; i < args.Length; i++)
{
    if (args[i].StartsWith("--", StringComparison.Ordinal))
    {
        opts[args[i][2..]] = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[++i] : "true";
    }
}
int Int(string k, int d) => opts.TryGetValue(k, out var v) ? int.Parse(v, CultureInfo.InvariantCulture) : d;
string Str(string k, string d) => opts.TryGetValue(k, out var v) ? v : d;
ISource Source(string mode) => mode switch
{
    "c" => new CdcSource(),
    "t" => new TemporalSource(),
    _ => throw new ArgumentException("--mode c|t"),
};
var stateRoot = Str("state", Path.Combine(AppContext.BaseDirectory, "state"));

switch (args.Length > 0 ? args[0] : "")
{
    case "setup":
        Db.Setup(Int("orders", 200_000), Int("customers", 2_000));
        if (Directory.Exists(stateRoot)) Directory.Delete(stateRoot, recursive: true);
        break;

    case "stopjob":
        using (var c = Db.Open()) Db.StopCaptureJob(c);
        break;

    case "work":
        Db.Work(Int("txns", 100), Int("ops", 5), Int("seed", 1));
        break;

    case "hold":
        Db.Hold(Int("ms", 8000), Int("seed", 1));
        break;

    case "refresh":
    {
        // One cold refresh in a fresh process, as a scheduler task would run it.
        var mv = new Mv(Source(Str("mode", "c")), stateRoot);
        mv.Compile();
        var restored = await mv.RestoreAsync();
        await mv.RefreshAsync(crashAfterApply: opts.ContainsKey("crash-after-apply"));
        mv.Timings["mode"] = mv.Mode;
        mv.Timings["restored"] = restored;
        mv.Timings["process_ms"] = Math.Round(started.Elapsed.TotalMilliseconds, 1);
        mv.Timings["peak_ws_mb"] = Process.GetCurrentProcess().PeakWorkingSet64 / (1024 * 1024);
        Console.WriteLine(JsonSerializer.Serialize(mv.Timings));
        break;
    }

    case "loop":
    {
        // Warm: one process keeps the circuit; each round writes, then refreshes.
        var mv = new Mv(Source(Str("mode", "c")), stateRoot);
        mv.Compile();
        await mv.RestoreAsync();
        var rounds = Int("rounds", 5);
        for (var r = 0; r < rounds; r++)
        {
            Db.Work(Int("txns", 100), Int("ops", 5), Int("seed", 1) + r);
            if (mv.Mode == "t") Thread.Sleep(1200); // the sealed bound trails now by 1 s
            mv.Timings.Clear();
            await mv.RefreshAsync(snapshot: opts.ContainsKey("snapshot"));
            mv.Timings["round"] = r;
            var (missing, extra, groups) = Db.Verify(mv.Mode, asOfCursor: false);
            mv.Timings["verify"] = $"missing={missing} extra={extra} groups={groups}";
            Console.WriteLine(JsonSerializer.Serialize(mv.Timings));
        }
        break;
    }

    case "verify":
    {
        var mode = Str("mode", "c");
        var (missing, extra, groups) = Db.Verify(mode, asOfCursor: opts.ContainsKey("as-of-cursor"));
        Console.WriteLine($"verify {mode}{(opts.ContainsKey("as-of-cursor") ? " as of cursor" : "")}: missing={missing} extra={extra} groups={groups}");
        if (missing + extra != 0) Environment.Exit(1);
        break;
    }

    case "compare":
    {
        var d = Db.CompareTargets();
        Console.WriteLine($"compare mv_c vs mv_t: {d} differing rows");
        if (d != 0) Environment.Exit(1);
        break;
    }

    default:
        Console.Error.WriteLine("usage: setup | work | hold | refresh --mode c|t [--crash-after-apply] | loop | verify | compare");
        Environment.Exit(2);
        break;
}
