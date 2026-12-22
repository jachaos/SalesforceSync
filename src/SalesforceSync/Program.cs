using Microsoft.Data.SqlClient;
using SalesforceSync;
using SalesforceSync.Salesforce;
using SalesforceSync.Sql;

const string help = """
    Copies the data of a Salesforce org into SQL Server and keeps it up to date.

    Usage: salesforcesync [--objects Account,Contact] [--reconcile]

      --objects     Synchronize only these objects.
      --reconcile   Also compare all the record ids, to remove rows deleted for good.
      --help        Show this text.

    The connection details are read from environment variables. See README.md.

    Exit code: 0 all fine, 1 something was not synchronized, 2 wrong configuration.
    """;

if (args.Any(a => a is "--help" or "-h"))
{
    Console.WriteLine(help);
    return 0;
}

using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancel.Cancel();
};

try
{
    var options = SyncOptions.Read(Environment.GetEnvironmentVariable, args);
    using var http = SalesforceClient.CreateHttpClient();
    var salesforce = new SalesforceClient(http, options);
    await using var store = await SqlStore.OpenAsync(options, cancel.Token);
    var summary = await new SyncEngine(salesforce, store, options, Log).RunAsync(cancel.Token);
    return summary.Failed == 0 ? 0 : 1;
}
catch (ConfigurationException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}
catch (OperationCanceledException) when (cancel.IsCancellationRequested)
{
    Console.Error.WriteLine("Cancelled. The next run continues where this one stopped.");
    return 1;
}
catch (Exception ex) when (ex is SalesforceException or SqlException or InvalidOperationException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

static void Log(string message) => Console.WriteLine($"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}Z  {message}");
