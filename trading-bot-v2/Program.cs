if (args.Length == 1 && args[0].Equals("--list-tickers", StringComparison.OrdinalIgnoreCase))
{
    Console.WriteLine(string.Join(", ", TickerCatalog.All));
    return;
}
if (args.Length == 1 && args[0] == "--test-connection")
{
    await ConnectionCheck.RunAsync();
    return;
}
if (args.Any(argument => argument.StartsWith("--backfill", StringComparison.OrdinalIgnoreCase)
    || argument.StartsWith("--resume", StringComparison.OrdinalIgnoreCase)))
{
    Console.Error.WriteLine("Backfill operations are not available in this application.");
    Environment.ExitCode = 2;
    return;
}
var app = ApiApplication.Build(args);
await app.RunAsync();
