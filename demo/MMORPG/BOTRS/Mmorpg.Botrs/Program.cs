using System.Diagnostics;
using Mmorpg.Botrs;

// Mmorpg.Botrs --tokens <file> [--count N] [--endpoint tcp://127.0.0.1:5401] [--connect-rate 200] [--seconds 0] [--seed 1]
var o = BotOptions.Parse(args);
var tokens = File.ReadAllLines(o.TokensFile).Where(l => l.Length > 0).Take(o.Count).ToArray();
Console.WriteLine($"botrs: {tokens.Length} bots -> {o.Endpoint}, connect {o.ConnectRatePerSecond}/s, seed {o.Seed}");

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

if (o.Seconds > 0)
{
    cts.CancelAfter(TimeSpan.FromSeconds(o.Seconds));
}

var fleet = new Fleet(o, tokens);
var run = fleet.RunAsync(cts.Token);
var sw = Stopwatch.StartNew();
while (!run.IsCompleted)
{
    await Task.WhenAny(run, Task.Delay(5000));
    Console.WriteLine($"[{sw.Elapsed:mm\\:ss}] {fleet.Report()}");
}

await run;
Console.WriteLine($"final: {fleet.Report()}");
