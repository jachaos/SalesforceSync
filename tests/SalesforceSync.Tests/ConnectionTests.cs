using SalesforceSync.Salesforce;
using static SalesforceSync.Tests.FakeSalesforce;

namespace SalesforceSync.Tests;

/// <summary>Logins, expired sessions and errors of the service.</summary>
public class ConnectionTests : SyncFixture
{
    private const string ServerError = """[{"errorCode":"SERVER_UNAVAILABLE","message":"busy"}]""";

    [Fact]
    public async Task Logs_in_again_when_the_session_expires()
    {
        Org.PageSize = 2;
        var account = Org.Add("Account");
        for (var i = 0; i < 6; i++) account.Rows.Add(Row(i, T));
        var expired = false;
        Org.Intercept = url =>
        {
            if (!expired && url.EndsWith("-2", StringComparison.Ordinal))
            {
                expired = true;
                Org.ExpireSession();
            }
            return null;
        };

        await SyncCleanlyAsync();

        Assert.Equal(6, await CountAsync("Account"));
        Assert.Equal(2, Org.Logins.Count);
    }

    [Fact]
    public async Task Tries_again_after_a_passing_error()
    {
        Org.Add("Account").Rows.Add(Row(1, T));
        var failures = 3;
        Org.Intercept = url => url.Contains("queryAll") && failures-- > 0 ? (503, ServerError) : null;
        await SyncCleanlyAsync();
        Assert.Equal(1, await CountAsync("Account"));
    }

    [Fact]
    public async Task Gives_up_after_a_few_attempts_and_goes_on_with_the_next_object()
    {
        Org.Add("Account").Rows.Add(Row(1, T));
        Org.Add("Contact").Rows.Add(Row(1, T));
        var attempts = 0;
        Org.Intercept = url =>
        {
            if (!url.Contains("Account/describe")) return null;
            attempts++;
            return (500, ServerError);
        };

        var summary = await SyncAsync();

        Assert.Equal(new SyncSummary(1, 0, 1), summary);
        Assert.Equal(6, attempts);
        Assert.Equal(1, await CountAsync("Contact"));
    }

    [Fact]
    public async Task Skips_objects_that_demand_a_filter()
    {
        Org.Add("Account").Rows.Add(Row(1, T));
        Org.Add("Vote").QueryError = "MALFORMED_QUERY";

        Assert.Equal(new SyncSummary(1, 1, 0), await SyncAsync());

        Assert.Equal(DBNull.Value, await ScalarAsync("select object_id('Vote')"));
    }

    [Fact]
    public async Task A_rejected_query_is_an_error_once_the_object_has_been_copied()
    {
        var account = Org.Add("Account");
        account.Rows.Add(Row(1, T));
        await SyncCleanlyAsync();
        account.QueryError = "MALFORMED_QUERY";
        Assert.Equal(1, (await SyncAsync()).Failed);
        Assert.NotEqual(DBNull.Value, await ScalarAsync("select LastError from data.SyncState"));
    }

    [Fact]
    public async Task Stops_when_the_org_has_no_calls_left()
    {
        Org.Add("Account");
        Org.Add("Contact");
        Org.Intercept = url => url.Contains("/describe") ? (403, """[{"errorCode":"REQUEST_LIMIT_EXCEEDED","message":"TotalRequests Limit exceeded."}]""") : null;
        var error = await Assert.ThrowsAsync<SalesforceException>(() => SyncAsync());
        Assert.True(error.IsLimitExceeded);
        Assert.DoesNotContain(Log, l => l.StartsWith("Contact", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Uses_the_login_flow_that_matches_the_configuration()
    {
        await SyncCleanlyAsync();
        await SyncCleanlyAsync(Options with { Username = "u", Password = "p&=", SecurityToken = "t" });

        var logins = Org.Logins.ToArray();
        Assert.Equal("client_credentials", logins[0]["grant_type"]);
        Assert.False(logins[0].ContainsKey("password"));
        Assert.Equal("password", logins[1]["grant_type"]);
        Assert.Equal("p&=t", logins[1]["password"]);
    }

    [Fact]
    public async Task A_rejected_login_is_reported_at_once()
    {
        var attempts = 0;
        Org.Intercept = url =>
        {
            if (!url.Contains("token")) return null;
            attempts++;
            return (400, """{"error":"invalid_grant","error_description":"authentication failure"}""");
        };
        var error = await Assert.ThrowsAsync<SalesforceException>(() => SyncAsync());
        Assert.Contains("authentication failure", error.Message);
        Assert.Equal(1, attempts);
    }
}
