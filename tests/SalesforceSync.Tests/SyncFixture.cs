using Microsoft.Data.SqlClient;
using SalesforceSync.Salesforce;
using SalesforceSync.Sql;

namespace SalesforceSync.Tests;

/// <summary>
/// Gives each test an empty database and a fake Salesforce. The server comes from SFSYNC_TEST_CONNECTION, whose user
/// must be able to create databases.
/// </summary>
public abstract class SyncFixture : IAsyncLifetime
{
    protected static readonly DateTime T = new(2024, 1, 1, 10, 0, 0, DateTimeKind.Utc);

    private readonly string _database = "sfsync_" + Guid.NewGuid().ToString("N");
    private string _server = "";

    protected FakeSalesforce Org { get; } = new();
    protected List<string> Log { get; } = [];
    protected SyncOptions Options { get; set; } = null!;

    public async Task InitializeAsync()
    {
        _server = Environment.GetEnvironmentVariable("SFSYNC_TEST_CONNECTION")
            ?? throw new InvalidOperationException("Set SFSYNC_TEST_CONNECTION to a SQL Server where these tests can create databases.");
        await RunOnServerAsync($"create database [{_database}]");
        Options = new SyncOptions
        {
            SqlConnection = new SqlConnectionStringBuilder(_server) { InitialCatalog = _database }.ConnectionString,
            ClientId = "id",
            ClientSecret = "secret",
            LoginUrl = Org.Url,
        };
    }

    public async Task DisposeAsync()
    {
        Org.Dispose();
        await RunOnServerAsync($"alter database [{_database}] set single_user with rollback immediate; drop database [{_database}]");
    }

    protected async Task<SyncSummary> SyncAsync(SyncOptions? options = null)
    {
        options ??= Options;
        using var http = SalesforceClient.CreateHttpClient();
        var client = new SalesforceClient(http, options) { RetryDelay = TimeSpan.FromMilliseconds(1) };
        await using var store = await SqlStore.OpenAsync(options, default);
        return await new SyncEngine(client, store, options, Log.Add).RunAsync(default);
    }

    protected async Task SyncCleanlyAsync(SyncOptions? options = null)
    {
        var summary = await SyncAsync(options);
        Assert.True(summary.Failed == 0, string.Join(Environment.NewLine, Log));
    }

    protected Task<object?> ScalarAsync(string sql) => ScalarAsync(Options.SqlConnection, sql);

    protected async Task<int> CountAsync(string table) => (int)(await ScalarAsync($"select count(*) from {table}"))!;

    private Task RunOnServerAsync(string sql) => ScalarAsync(_server, sql);

    private static async Task<object?> ScalarAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }
}
