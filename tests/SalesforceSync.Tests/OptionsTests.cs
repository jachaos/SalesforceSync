namespace SalesforceSync.Tests;

public class OptionsTests
{
    private static readonly Dictionary<string, string> Minimum = new()
    {
        ["SFSYNC_SQL_CONNECTION"] = "Server=x", ["SFSYNC_CLIENT_ID"] = "id", ["SFSYNC_CLIENT_SECRET"] = "s", ["SFSYNC_LOGIN_URL"] = "https://a.my.salesforce.com/",
    };

    private static SyncOptions Read(string[] args, params (string Name, string? Value)[] changes)
    {
        var all = new Dictionary<string, string>(Minimum);
        foreach (var (name, value) in changes)
            if (value == null) all.Remove("SFSYNC_" + name);
            else all["SFSYNC_" + name] = value;
        return SyncOptions.Read(all.GetValueOrDefault, args);
    }

    [Fact]
    public void Reads_the_minimum()
    {
        var options = Read([]);
        Assert.Equal("https://a.my.salesforce.com", options.LoginUrl);
        Assert.Equal("v67.0", options.ApiVersion);
        Assert.Contains("pi", options.SkipNamespaces);
        Assert.False(options.AdoptExistingTables || options.DropRemovedTables || options.Reconcile);
    }

    [Fact]
    public void Reads_the_rest()
    {
        var options = Read(["--reconcile", "--objects", "Account, Contact"], ("API_VERSION", "60.0"), ("SKIP_NAMESPACES", ""), ("DROP_REMOVED_TABLES", "TRUE"));
        Assert.Equal("v60.0", options.ApiVersion);
        Assert.Empty(options.SkipNamespaces);
        Assert.True(options.DropRemovedTables && options.Reconcile);
        Assert.Equal(["Account", "Contact"], options.Objects);
    }

    [Theory]
    [InlineData("CLIENT_ID", null, "SFSYNC_CLIENT_ID")]
    [InlineData("LOGIN_URL", "http://a.my.salesforce.com", "https")]
    [InlineData("LOGIN_URL", null, "My Domain")]
    [InlineData("USERNAME", "u", "SFSYNC_PASSWORD")]
    [InlineData("SCHEMA", "DATA", "different")]
    [InlineData("MAX_TEXT_LENGTH", "-1", "positive")]
    [InlineData("ADOPT_EXISTING_TABLES", "maybe", "true or false")]
    public void Explains_what_is_wrong(string name, string? value, string expected) =>
        Assert.Contains(expected, Assert.Throws<ConfigurationException>(() => Read([], (name, value))).Message);

    [Fact]
    public void Rejects_unknown_arguments() =>
        Assert.Throws<ConfigurationException>(() => Read(["--objects"]));
}
