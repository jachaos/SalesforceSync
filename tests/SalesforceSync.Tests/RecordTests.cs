using static SalesforceSync.Tests.FakeSalesforce;

namespace SalesforceSync.Tests;

/// <summary>What ends up in the tables: new, changed and deleted records.</summary>
public class RecordTests : SyncFixture
{
    private static readonly Field Name = new("Name", "string", 255);

    [Fact]
    public async Task Copies_every_page_in_order()
    {
        Org.PageSize = 100;
        var account = Org.Add("Account", Name);
        for (var i = 0; i < 450; i++) account.Rows.Add(Row(1000 - i, T.AddSeconds(i / 10), ("Name", "n" + i)));

        await SyncCleanlyAsync();

        Assert.Equal(450, await CountAsync("Account"));
        Assert.Equal("n449", await ScalarAsync($"select Name from Account where Id = '{Id(551)}'"));
    }

    [Fact]
    public async Task Brings_only_what_changed_and_updates_in_place()
    {
        var account = Org.Add("Account", Name);
        for (var i = 1; i <= 3; i++) account.Rows.Add(Row(i, T.AddDays(i), ("Name", "old")));
        await SyncCleanlyAsync();
        account.Rows[0]["Name"] = "new";
        account.Rows[0]["SystemModstamp"] = Stamp(T.AddDays(5));
        account.Rows.Add(Row(4, T.AddDays(6), ("Name", "added")));

        await SyncCleanlyAsync();

        Assert.Equal(4, await CountAsync("Account"));
        Assert.Equal("new", await ScalarAsync($"select Name from Account where Id = '{Id(1)}'"));
        Assert.Contains(Log, l => l == "Account: 3 read, 0 deleted"); // the last one again, plus the two changes
    }

    [Fact]
    public async Task Finds_records_saved_with_an_earlier_date()
    {
        var account = Org.Add("Account", Name);
        account.Rows.Add(Row(1, T, ("Name", "first")));
        await SyncCleanlyAsync();
        account.Rows.Add(Row(2, T.AddMinutes(-5), ("Name", "slow transaction")));

        await SyncCleanlyAsync();

        Assert.Equal(2, await CountAsync("Account"));
    }

    [Fact]
    public async Task Removes_deleted_records_and_restores_undeleted_ones()
    {
        var account = Org.Add("Account", Name);
        for (var i = 1; i <= 3; i++) account.Rows.Add(Row(i, T, ("Name", "n")));
        await SyncCleanlyAsync();
        account.Rows[1]["IsDeleted"] = true;
        account.Rows[1]["SystemModstamp"] = Stamp(T.AddDays(1));

        await SyncCleanlyAsync();
        Assert.Equal(2, await CountAsync("Account"));

        account.Rows[1]["IsDeleted"] = false;
        account.Rows[1]["SystemModstamp"] = Stamp(T.AddDays(2));
        await SyncCleanlyAsync();
        Assert.Equal(3, await CountAsync("Account"));
    }

    [Fact]
    public async Task Removes_deleted_records_of_objects_without_SystemModstamp()
    {
        var history = Org.Add("AccountHistory", new Field("CreatedDate", "datetime"));
        history.Fields.RemoveAll(f => f.Name == "SystemModstamp");
        for (var i = 1; i <= 3; i++) history.Rows.Add(Row(i, T, ("CreatedDate", Stamp(T.AddDays(i)))));
        await SyncCleanlyAsync();
        history.Rows[0]["IsDeleted"] = true;

        await SyncCleanlyAsync();

        Assert.Equal(2, await CountAsync("AccountHistory"));
    }

    [Fact]
    public async Task Applies_deletions_that_failed_in_the_previous_run()
    {
        var account = Org.Add("Account");
        account.Rows.Add(Row(1, T));
        account.Rows.Add(Row(2, T));
        await SyncCleanlyAsync();
        account.Rows[0]["IsDeleted"] = true;
        account.Rows[0]["SystemModstamp"] = Stamp(T.AddDays(1));
        account.Rows[1]["SystemModstamp"] = Stamp(T.AddDays(9));
        Org.Intercept = url => url.Contains("IsDeleted%20%3D%20TRUE") ? (400, """[{"errorCode":"BAD","message":"no"}]""") : null;
        Assert.Equal(1, (await SyncAsync()).Failed);
        Org.Intercept = null;

        await SyncCleanlyAsync();

        Assert.Equal(1, await CountAsync("Account"));
    }

    [Fact]
    public async Task Reconcile_removes_rows_deleted_for_good()
    {
        Org.PageSize = 2;
        var account = Org.Add("Account");
        for (var i = 1; i <= 5; i++) account.Rows.Add(Row(i, T));
        await SyncCleanlyAsync();
        account.Rows.RemoveAt(1);

        await SyncCleanlyAsync();
        Assert.Equal(5, await CountAsync("Account"));
        await SyncCleanlyAsync(Options with { Reconcile = true });
        Assert.Equal(4, await CountAsync("Account"));
    }

    [Fact]
    public async Task Reconcile_never_empties_a_table()
    {
        var account = Org.Add("Account");
        account.Rows.Add(Row(1, T));
        await SyncCleanlyAsync();
        account.Rows.Clear();

        Assert.Equal(1, (await SyncAsync(Options with { Reconcile = true })).Failed);

        Assert.Equal(1, await CountAsync("Account"));
    }

    [Fact]
    public async Task Continues_an_interrupted_first_load()
    {
        Org.PageSize = 10;
        var account = Org.Add("Account");
        for (var i = 0; i < 50; i++) account.Rows.Add(Row(i, T.AddHours(i)));
        Org.Intercept = url => url.EndsWith("-30", StringComparison.Ordinal) ? (400, """[{"errorCode":"INVALID_QUERY_LOCATOR","message":"expired"}]""") : null;
        Assert.Equal(1, (await SyncAsync()).Failed);
        Assert.Equal(30, await CountAsync("Account"));
        Org.Intercept = null;
        Log.Clear();

        await SyncCleanlyAsync();

        Assert.Equal(50, await CountAsync("Account"));
        Assert.Contains(Log, l => l == "Account: 21 read, 0 deleted");
    }

    [Fact]
    public async Task Keeps_the_exact_values()
    {
        var contact = Org.Add("Contact",
            Name, new("Text", "textarea", 32000), new("Birthdate", "date"), new("Start", "time"), new("Percent", "percent", 0, 18, 2),
            new("Latitude", "double", 0, 18, 15), new("Employees", "int"), new("Active", "boolean"), new("MailingAddress", "address"), new("Photo", "base64"));
        contact.Rows.Add(Row(1, T.AddMilliseconds(123),
            ("Name", "2024-01-01T00:00:00Z"), ("Text", "Łódź 東京"), ("Birthdate", "0202-05-10"), ("Start", "10:30:15.500Z"), ("Percent", 1500.5),
            ("Latitude", 40.416775123456), ("Employees", 12), ("Active", true)));

        await SyncCleanlyAsync();

        Assert.Equal("2024-01-01T00:00:00Z|Łódź 東京|0202-05-10|10:30:15.500|1500.5000|40.416775123456000|12|1|2024-01-01T10:00:00.123", await ScalarAsync("""
            select concat_ws('|', Name, Text, convert(varchar, Birthdate, 23), Start, [Percent], Latitude, Employees, Active, convert(varchar, SystemModstamp, 126))
            from Contact
            """));
        Assert.Equal(0, await ScalarAsync("select count(*) from sys.columns where object_id = object_id('Contact') and name in ('MailingAddress', 'Photo')"));
    }

    [Fact]
    public async Task Emojis_fit_in_a_full_field()
    {
        var text = string.Concat(Enumerable.Repeat("😀", 255));
        Org.Add("Account", Name).Rows.Add(Row(1, T, ("Name", text)));
        await SyncCleanlyAsync();
        Assert.Equal(text, await ScalarAsync("select Name from Account"));
    }

    [Theory]
    [InlineData("abcdef", "abcd")]
    [InlineData("abc😀", "abc")]
    public void A_text_that_does_not_fit_is_cut_between_characters(string value, string expected)
    {
        using var json = System.Text.Json.JsonDocument.Parse($"\"{value}\"");
        Assert.Equal(expected, new SalesforceSync.Sql.SqlColumn("X", SalesforceSync.Sql.ColumnKind.Text, 4).Convert(json.RootElement));
    }

    [Fact]
    public async Task Works_under_any_culture()
    {
        var previous = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = new("fi-FI");
            Org.Add("Account").Rows.Add(Row(1, T));
            await SyncCleanlyAsync();
            await SyncCleanlyAsync();
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = previous;
        }
    }
}
