using Microsoft.Extensions.Configuration;
using System.Text.Json;

// Require deliberate recovery; default invocation never reads secrets or accesses the network.
if (args.Length != 1 || args[0] != "--resume-existing-2026")
{
    Console.WriteLine("The 2026 backfill is archived and disabled by default.");
    Console.WriteLine("To recover an interrupted existing job, explicitly pass --resume-existing-2026.");
    Environment.ExitCode = args.Length == 0 ? 0 : 2;
    return;
}

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; cancellation.Cancel(); };
try
{
    var configuration = new ConfigurationBuilder().AddUserSecrets<Program>().AddEnvironmentVariables().Build();
    await BackfillCommand.RunAsync(configuration, cancellation.Token);
}
catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
{
    Console.Error.WriteLine("Recovery stopped; unfinished symbols remain resumable.");
    Environment.ExitCode = 130;
}
catch (Exception error) when (error is InvalidOperationException or HttpRequestException or JsonException or FormatException)
{
    Console.Error.WriteLine(error.Message);
    Environment.ExitCode = 1;
}
