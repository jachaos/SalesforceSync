using SalesforceSync.Sql;
using static SalesforceSync.Tests.FakeSalesforce;

namespace SalesforceSync.Tests;

/// <summary>How the tables are created, changed and dropped.</summary>
public class TableTests : SyncFixture
{
    [Fact]
    public async Task Never_touches_tables_it_did_not_create()
    {
        Org.Add("Account").Rows.Add(Row(1, T));
        await ScalarAsync("create table MyOwnData (x int); insert MyOwnData values (1)");

        await SyncCleanlyAsync(Options with { DropRemovedTables = true });

        Assert.Equal(1, await CountAsync("MyOwnData"));
    }

    [Fact]
    public async Task Refuses_an_existing_table_with_the_name_of_an_object()
    {
        Org.Add("Account").Rows.Add(Row(1, T));
        await ScalarAsync("create table Account (Id varchar(18) not null primary key, Mine int); insert Account values ('x', 1)");

        Assert.Equal(1, (await SyncAsync()).Failed);

        Assert.Equal(1, await CountAsync("Account where Mine = 1"));
    }

    [Fact]
    public async Task Adopts_a_table_of_the_previous_version()
    {
        var account = Org.Add("Account", new Field("Name", "string", 255), new Field("Rate", "percent", 0, 5, 2));
        account.Rows.Add(Row(1, T, ("Name", "Łódź"), ("Rate", 12.5)));
        await ScalarAsync("""
            create table Account (Id varchar(18) not null primary key, IsDeleted bit, SystemModstamp datetime, Name varchar(255), Rate decimal(6,3));
            create index I_Account_SM on Account (SystemModstamp);
            """);
        await ScalarAsync($"insert Account values ('{Id(1)}', 0, '2024-01-01T10:00:00', 'Lodz', 12.5)");

        await SyncCleanlyAsync(Options with { AdoptExistingTables = true });

        Assert.Equal("Łódź", await ScalarAsync("select Name from Account"));
        Assert.Equal("datetime2", await ScalarAsync("select type_name(user_type_id) from sys.columns where object_id = object_id('Account') and name = 'SystemModstamp'"));
        Assert.Equal(1, await ScalarAsync("select count(*) from sys.indexes where name = 'I_Account_SM'"));
    }

    [Fact]
    public async Task A_new_field_is_filled_for_the_old_records()
    {
        var account = Org.Add("Account");
        account.Rows.Add(Row(1, T));
        account.Rows.Add(Row(2, T.AddDays(30)));
        await SyncCleanlyAsync();
        await ScalarAsync("alter table Account add Mine int null");
        account.Fields.Add(new Field("Level__c", "string", 10));
        foreach (var row in account.Rows) row["Level__c"] = "gold";

        await SyncCleanlyAsync();

        Assert.Equal(2, await CountAsync("Account where Level__c = 'gold'"));
        Assert.Equal(1, await ScalarAsync("select count(*) from sys.columns where object_id = object_id('Account') and name = 'Mine'")); // not recreated
    }

    [Fact]
    public async Task Follows_fields_that_change_their_length_or_type()
    {
        var account = Org.Add("Account", new Field("Code", "string", 10), new Field("Level", "string", 10));
        account.Rows.Add(Row(1, T, ("Code", "short"), ("Level", "7")));
        await SyncCleanlyAsync();
        account.Fields[^2] = new Field("Code", "string", 50);
        account.Fields[^1] = new Field("Level", "double", 0, 5, 0);
        account.Rows[0]["Code"] = new string('x', 40);
        account.Rows[0]["Level"] = 7;

        await SyncCleanlyAsync();
        Assert.Equal(40, await ScalarAsync("select len(Code) from Account"));
        Assert.Equal(7m, await ScalarAsync("select Level from Account"));

        account.Fields[^2] = new Field("Code", "string", 45);
        Log.Clear();
        await SyncCleanlyAsync();
        Assert.Equal(40, await ScalarAsync("select len(Code) from Account"));
    }

    [Fact]
    public async Task Reads_objects_too_wide_for_one_query()
    {
        Org.PageSize = 2;
        AddWideObject(i => T.AddDays(i));

        await SyncCleanlyAsync();

        Assert.Equal(7, await CountAsync(CompleteWideRows));
        Assert.Contains(Log, l => l == "Wide: 7 read, 0 deleted");
    }

    [Fact]
    public async Task Wide_objects_with_many_records_of_the_same_instant()
    {
        Org.PageSize = 2;
        AddWideObject(_ => T);
        await SyncCleanlyAsync();
        Assert.Equal(7, await CountAsync(CompleteWideRows));
        Assert.True(Org.Queries.Count(q => q.Contains("_0799__c")) == 1); // read once, not once per page
    }

    [Fact]
    public async Task Wide_objects_also_continue_an_interrupted_load()
    {
        Org.PageSize = 2;
        AddWideObject(i => T.AddDays(i));
        var pages = 0;
        Org.Intercept = url => url.Contains("_0799__c") && ++pages == 3 ? (400, """[{"errorCode":"BAD","message":"no"}]""") : null;
        Assert.Equal(1, (await SyncAsync()).Failed);
        Org.Intercept = null;
        Log.Clear();

        await SyncCleanlyAsync();

        Assert.Equal(7, await CountAsync(CompleteWideRows));
        Assert.Contains(Log, l => l == "Wide: 4 read, 0 deleted");
    }

    private const string CompleteWideRows = "Wide where A_Long_Custom_Field_Name_0000__c % 1000 = 0 and A_Long_Custom_Field_Name_0799__c % 1000 = 799";

    private void AddWideObject(Func<int, DateTime> modified)
    {
        var wide = Org.Add("Wide", Enumerable.Range(0, 800).Select(i => new Field($"A_Long_Custom_Field_Name_{i:D4}__c", "int")).ToArray());
        for (var id = 1; id <= 7; id++)
        {
            var row = Row(id, modified(id));
            for (var i = 0; i < 800; i++) row[$"A_Long_Custom_Field_Name_{i:D4}__c"] = id * 1000 + i;
            wide.Rows.Add(row);
        }
    }

    [Fact]
    public async Task Tables_of_removed_objects_are_dropped_only_when_asked()
    {
        Org.Add("Account").Rows.Add(Row(1, T));
        Org.Add("Old__c").Rows.Add(Row(1, T));
        await SyncCleanlyAsync();
        Org.Objects.Remove("Old__c");

        await SyncCleanlyAsync();
        Assert.Equal(1, await CountAsync("Old__c"));
        await SyncCleanlyAsync(Options with { DropRemovedTables = true });
        Assert.Equal(DBNull.Value, await ScalarAsync("select object_id('Old__c')"));
    }

    [Fact]
    public async Task TablesToSkip_also_excludes_the_history()
    {
        foreach (var name in new[] { "Account", "Invoice__c", "Invoice__History", "AccountFeed", "pi__Mail__c" }) Org.Add(name);
        await SyncCleanlyAsync(Options with { Objects = ["Account"] });
        await ScalarAsync("insert data.TablesToSkip values ('invoice__c')");

        await SyncCleanlyAsync();

        Assert.Equal("Account", await ScalarAsync("select string_agg(ObjectName, ',') from data.SyncState"));
    }

    [Fact]
    public async Task Uses_the_schema_it_is_given()
    {
        Org.Add("Account").Rows.Add(Row(1, T));
        await SyncCleanlyAsync(Options with { Schema = "crm", MetadataSchema = "crm]meta" });
        Assert.Equal(1, await CountAsync("crm.Account"));
        Assert.Equal(1, await CountAsync("[crm]]meta].SyncState"));
    }

    [Fact]
    public async Task Only_one_run_at_a_time()
    {
        await using (await SqlStore.OpenAsync(Options, default))
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SqlStore.OpenAsync(Options, default));
            Assert.Contains("already running", error.Message);
        }
        await using var next = await SqlStore.OpenAsync(Options, default);
    }
}
