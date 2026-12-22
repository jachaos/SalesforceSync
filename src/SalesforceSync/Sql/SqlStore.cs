using System.Data;
using Microsoft.Data.SqlClient;
using SalesforceSync.Salesforce;

namespace SalesforceSync.Sql;

/// <summary>The SQL Server side: the copied tables and the state of the synchronization.</summary>
public sealed class SqlStore : IAsyncDisposable
{
    private const int CommandTimeout = 600;

    private readonly SqlConnection _connection;
    private readonly SyncOptions _options;

    private SqlStore(SqlConnection connection, SyncOptions options)
    {
        _connection = connection;
        _options = options;
    }

    /// <summary>False once the connection has been lost.</summary>
    public bool IsOpen => _connection.State == ConnectionState.Open;

    private string StateTable => Metadata("SyncState");

    /// <summary>Connects, takes the lock that keeps two runs from overlapping, and creates what is missing.</summary>
    public static async Task<SqlStore> OpenAsync(SyncOptions options, CancellationToken cancel)
    {
        SqlConnection connection;
        try
        {
            connection = new SqlConnection(options.SqlConnection);
        }
        catch (ArgumentException ex)
        {
            throw new ConfigurationException("SFSYNC_SQL_CONNECTION is not a valid connection string: " + ex.Message);
        }

        var store = new SqlStore(connection, options);
        try
        {
            await connection.OpenAsync(cancel);
            await store.LockAsync(cancel);
            await store.CreateMetadataAsync(cancel);
            return store;
        }
        catch
        {
            await store.DisposeAsync();
            throw;
        }
    }

    public ValueTask DisposeAsync() => _connection.DisposeAsync();

    private async Task LockAsync(CancellationToken cancel)
    {
        // The lock belongs to the session, so it goes away with the connection even if the program is killed.
        await using var command = Command(
            "declare @r int; exec @r = sp_getapplock @Resource = @name, @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0; select @r",
            null, ("@name", "SalesforceSync:" + _options.MetadataSchema));
        if ((int)(await command.ExecuteScalarAsync(cancel))! < 0)
            throw new InvalidOperationException("Another synchronization is already running on this database.");
    }

    private async Task CreateMetadataAsync(CancellationToken cancel)
    {
        foreach (var schema in new[] { _options.Schema, _options.MetadataSchema })
            await ExecuteAsync("if schema_id(@schema) is null begin declare @sql nvarchar(300) = N'create schema ' + quotename(@schema); exec(@sql) end",
                null, cancel, ("@schema", schema));

        await CreateTableIfMissingAsync("TablesToSkip", "tableName varchar(128) not null", cancel);
        await CreateTableIfMissingAsync("SyncState", """
            ObjectName nvarchar(128) not null primary key,
            LoadedUntil datetime2(3) null,
            DeletedUntil datetime2(3) null,
            LastRun datetime2(3) null,
            LastError nvarchar(max) null
            """, cancel);
        await CreateTableIfMissingAsync("SyncObject", """
            Name nvarchar(128) not null primary key,
            Label nvarchar(400) null,
            KeyPrefix nvarchar(10) null,
            Queryable bit not null,
            Custom bit not null
            """, cancel);
        await CreateTableIfMissingAsync("SyncField", """
            ObjectName nvarchar(128) not null,
            Name nvarchar(128) not null,
            Label nvarchar(400) null,
            Type nvarchar(64) not null,
            Length int not null,
            Digits int not null,
            Precision int not null,
            Scale int not null,
            Updateable bit not null,
            Calculated bit not null,
            IdLookup bit not null,
            AutoNumber bit not null,
            ReferenceTo nvarchar(max) null,
            primary key (ObjectName, Name)
            """, cancel);
    }

    private Task CreateTableIfMissingAsync(string name, string columns, CancellationToken cancel) =>
        ExecuteAsync($"if object_id(@name, 'U') is null create table {Metadata(name)} ({columns})", null, cancel, ("@name", Metadata(name)));

    /// <summary>Names a person wrote in TablesToSkip.</summary>
    public async Task<HashSet<string>> ReadTablesToSkipAsync(CancellationToken cancel) =>
        await ReadNamesAsync($"select tableName from {Metadata("TablesToSkip")}", cancel);

    /// <summary>Tables that this program created or took over, and may therefore change or drop.</summary>
    public async Task<HashSet<string>> ReadManagedTablesAsync(CancellationToken cancel) =>
        await ReadNamesAsync($"select ObjectName from {StateTable}", cancel);

    private async Task<HashSet<string>> ReadNamesAsync(string sql, CancellationToken cancel)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var command = Command(sql, null);
        await using var reader = await command.ExecuteReaderAsync(cancel);
        while (await reader.ReadAsync(cancel)) names.Add(reader.GetString(0).Trim());
        return names;
    }

    public async Task SaveObjectsAsync(IEnumerable<SObjectSummary> objects, CancellationToken cancel)
    {
        var table = new DataTable();
        table.Columns.Add("Name");
        table.Columns.Add("Label");
        table.Columns.Add("KeyPrefix");
        table.Columns.Add("Queryable", typeof(bool));
        table.Columns.Add("Custom", typeof(bool));
        foreach (var o in objects) table.Rows.Add(o.Name, o.Label, o.KeyPrefix, o.Queryable, o.Custom);

        await using var transaction = await BeginAsync(cancel);
        await ExecuteAsync($"delete from {Metadata("SyncObject")}", transaction, cancel);
        await BulkCopyAsync(table, Metadata("SyncObject"), transaction, cancel);
        await transaction.CommitAsync(cancel);
    }

    public async Task SaveFieldsAsync(string objectName, IEnumerable<SObjectField> fields, CancellationToken cancel)
    {
        var table = new DataTable();
        foreach (var name in new[] { "ObjectName", "Name", "Label", "Type" }) table.Columns.Add(name);
        foreach (var name in new[] { "Length", "Digits", "Precision", "Scale" }) table.Columns.Add(name, typeof(int));
        foreach (var name in new[] { "Updateable", "Calculated", "IdLookup", "AutoNumber" }) table.Columns.Add(name, typeof(bool));
        table.Columns.Add("ReferenceTo");
        foreach (var f in fields)
            table.Rows.Add(objectName, f.Name, f.Label, f.Type, f.Length, f.Digits, f.Precision, f.Scale,
                f.Updateable, f.Calculated, f.IdLookup, f.AutoNumber, f.ReferenceTo.Count == 0 ? null : string.Join(",", f.ReferenceTo));

        await using var transaction = await BeginAsync(cancel);
        await ExecuteAsync($"delete from {Metadata("SyncField")} where ObjectName = @name", transaction, cancel, ("@name", objectName));
        await BulkCopyAsync(table, Metadata("SyncField"), transaction, cancel);
        await transaction.CommitAsync(cancel);
    }

    /// <summary>
    /// Creates the table, or brings an existing one up to date without losing its rows.
    /// Whenever a column has to be filled again, the object is marked to be read from the start.
    /// </summary>
    public async Task<SyncState> PrepareTableAsync(string name, IReadOnlyList<SqlColumn> columns, string dateColumn, CancellationToken cancel)
    {
        var table = Table(name);
        var state = await ReadStateAsync(name, cancel);
        var existing = await ReadColumnTypesAsync(table, cancel);

        if (existing.Count > 0 && state == null && !_options.AdoptExistingTables)
            throw new InvalidOperationException(
                $"The table {table} already exists and was not created by SalesforceSync. Rename it, or set SFSYNC_ADOPT_EXISTING_TABLES=true to take it over.");

        await using var transaction = await BeginAsync(cancel);
        var restart = false;
        if (existing.Count == 0)
        {
            var declarations = columns.Select(c => $"{Quote(c.Name)} {c.SqlType} {(IsKey(c) ? "not null primary key" : "null")}");
            await ExecuteAsync($"create table {table} ({string.Join(", ", declarations)})", transaction, cancel);
            restart = true;
        }
        else
        {
            if (!existing.ContainsKey("Id")) throw new InvalidOperationException($"The table {table} has no Id column.");
            foreach (var column in columns.Where(c => !IsKey(c)))
            {
                if (existing.TryGetValue(column.Name, out var type))
                {
                    if (type == column.SqlType || IsNarrowerText(column, type)) continue;
                    if (IsWiderText(column, type))
                    {
                        await ExecuteAsync($"alter table {table} alter column {Quote(column.Name)} {column.SqlType} null", transaction, cancel);
                        restart = true;
                        continue;
                    }
                    await ExecuteAsync($"drop index if exists {Quote(IndexName(name))} on {table}", transaction, cancel);
                    await ExecuteAsync($"alter table {table} drop column {Quote(column.Name)}", transaction, cancel);
                }
                await ExecuteAsync($"alter table {table} add {Quote(column.Name)} {column.SqlType} null", transaction, cancel);
                restart = true;
            }
        }

        await ExecuteAsync($"""
            if not exists (select 1 from sys.indexes where object_id = object_id(@table) and name = @index)
                create index {Quote(IndexName(name))} on {table} ({Quote(dateColumn)})
            """, transaction, cancel, ("@table", table), ("@index", IndexName(name)));

        if (restart || state == null)
        {
            state = new SyncState(null, null);
            await ExecuteAsync($"""
                delete from {StateTable} where ObjectName = @name;
                insert into {StateTable} (ObjectName) values (@name)
                """, transaction, cancel, ("@name", name));
        }
        await transaction.CommitAsync(cancel);
        return state;
    }

    private static bool IsKey(SqlColumn column) => column.Name.Equals("Id", StringComparison.OrdinalIgnoreCase);

    // Shortening a column could cut the values it already holds, so a wider column stays as it is.
    private static bool IsNarrowerText(SqlColumn column, string existing) =>
        column.Kind is ColumnKind.Text or ColumnKind.Id && Parse(existing) is var (type, size)
        && type == Parse(column.SqlType).Type && size >= Parse(column.SqlType).Size;

    private static bool IsWiderText(SqlColumn column, string existing) =>
        column.Kind is ColumnKind.Text or ColumnKind.Id && Parse(existing).Type == Parse(column.SqlType).Type;

    private static (string Type, int Size) Parse(string sqlType)
    {
        var open = sqlType.IndexOf('(');
        if (open < 0) return (sqlType, 0);
        var size = sqlType[(open + 1)..^1];
        return (sqlType[..open], size == "max" ? int.MaxValue : int.TryParse(size, out var n) ? n : 0);
    }

    /// <summary>The columns of a table with their types written as <see cref="SqlColumn.SqlType"/> writes them.</summary>
    private async Task<Dictionary<string, string>> ReadColumnTypesAsync(string table, CancellationToken cancel)
    {
        var columns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using var command = Command("""
            select c.name, t.name + case
                when t.name in ('varchar', 'char', 'binary', 'varbinary') then '(' + iif(c.max_length = -1, 'max', cast(c.max_length as varchar)) + ')'
                when t.name in ('nvarchar', 'nchar') then '(' + iif(c.max_length = -1, 'max', cast(c.max_length / 2 as varchar)) + ')'
                when t.name in ('decimal', 'numeric') then '(' + cast(c.precision as varchar) + ',' + cast(c.scale as varchar) + ')'
                when t.name in ('datetime2', 'time', 'datetimeoffset') then '(' + cast(c.scale as varchar) + ')'
                else '' end
            from sys.columns c join sys.types t on t.user_type_id = c.user_type_id
            where c.object_id = object_id(@table)
            """, null, ("@table", table));
        await using var reader = await command.ExecuteReaderAsync(cancel);
        while (await reader.ReadAsync(cancel)) columns[reader.GetString(0)] = reader.GetString(1);
        return columns;
    }

    private async Task<SyncState?> ReadStateAsync(string name, CancellationToken cancel)
    {
        await using var command = Command($"select LoadedUntil, DeletedUntil from {StateTable} where ObjectName = @name", null, ("@name", name));
        await using var reader = await command.ExecuteReaderAsync(cancel);
        if (!await reader.ReadAsync(cancel)) return null;
        DateTime? Date(int i) => reader.IsDBNull(i) ? null : DateTime.SpecifyKind(reader.GetDateTime(i), DateTimeKind.Utc);
        return new SyncState(Date(0), Date(1));
    }

    public async Task<bool> IsEmptyAsync(string name, CancellationToken cancel)
    {
        await using var command = Command($"select iif(exists (select 1 from {Table(name)}), 0, 1)", null);
        return (int)(await command.ExecuteScalarAsync(cancel))! == 1;
    }

    /// <summary>
    /// Inserts the new rows of a page and updates the ones already there, in one transaction together with the
    /// progress. Only the columns of <paramref name="page"/> are touched.
    /// </summary>
    public async Task UpsertAsync(string name, DataTable page, DateTime? loadedUntil, CancellationToken cancel)
    {
        if (page.Rows.Count == 0) return;
        var table = Table(name);
        var columns = page.Columns.Cast<DataColumn>().Select(c => Quote(c.ColumnName)).ToList();
        var updates = page.Columns.Cast<DataColumn>().Where(c => !c.ColumnName.Equals("Id", StringComparison.OrdinalIgnoreCase))
            .Select(c => $"{Quote(c.ColumnName)} = s.{Quote(c.ColumnName)}").ToList();

        await using var transaction = await BeginAsync(cancel);
        await ExecuteAsync($"drop table if exists #page; select top 0 {string.Join(", ", columns.Select(c => $"{c} as {c}"))} into #page from {table}", transaction, cancel);
        await BulkCopyAsync(page, "#page", transaction, cancel);
        if (updates.Count > 0)
            await ExecuteAsync($"update t set {string.Join(", ", updates)} from {table} t join #page s on s.Id = t.Id", transaction, cancel);
        await ExecuteAsync($"""
            insert into {table} ({string.Join(", ", columns)})
            select {string.Join(", ", columns.Select(c => "s." + c))} from #page s where not exists (select 1 from {table} t where t.Id = s.Id)
            """, transaction, cancel);
        if (loadedUntil != null) await SaveProgressAsync(name, loadedUntil.Value, transaction, cancel);
        await transaction.CommitAsync(cancel);
    }

    public Task SaveProgressAsync(string name, DateTime loadedUntil, CancellationToken cancel) =>
        SaveProgressAsync(name, loadedUntil, null, cancel);

    private Task SaveProgressAsync(string name, DateTime loadedUntil, SqlTransaction? transaction, CancellationToken cancel) =>
        ExecuteAsync($"update {StateTable} set LoadedUntil = @until where ObjectName = @name", transaction, cancel,
            ("@until", loadedUntil), ("@name", name));

    public Task SaveStateAsync(string name, SyncState state, CancellationToken cancel) =>
        ExecuteAsync($"""
            update {StateTable} set LoadedUntil = @loaded, DeletedUntil = @deleted, LastRun = sysutcdatetime(), LastError = null
            where ObjectName = @name
            """, null, cancel, ("@loaded", state.Loaded), ("@deleted", state.Deleted), ("@name", name));

    public Task SaveErrorAsync(string name, string error, CancellationToken cancel) =>
        ExecuteAsync($"update {StateTable} set LastRun = sysutcdatetime(), LastError = @error where ObjectName = @name", null, cancel,
            ("@error", error), ("@name", name));

    /// <summary>Deletes the rows with these ids and returns how many there were.</summary>
    public async Task<int> DeleteAsync(string name, DataTable ids, CancellationToken cancel)
    {
        if (ids.Rows.Count == 0) return 0;
        await StartIdsAsync(cancel);
        await AddIdsAsync(ids, cancel);
        return await ExecuteAsync($"delete t from {Table(name)} t join #ids i on i.Id = t.Id", null, cancel);
    }

    /// <summary>Prepares an empty list of ids. See <see cref="DeleteMissingAsync"/>.</summary>
    public Task StartIdsAsync(CancellationToken cancel) =>
        ExecuteAsync("drop table if exists #ids; create table #ids (Id varchar(18) collate database_default not null primary key with (ignore_dup_key = on))", null, cancel);

    public Task AddIdsAsync(DataTable ids, CancellationToken cancel) => BulkCopyAsync(ids, "#ids", null, cancel);

    /// <summary>Deletes the rows whose id is not in the list. Refuses to empty a table.</summary>
    public async Task<int> DeleteMissingAsync(string name, CancellationToken cancel)
    {
        await using (var command = Command("select count(*) from #ids", null))
        {
            if ((int)(await command.ExecuteScalarAsync(cancel))! == 0)
            {
                if (await IsEmptyAsync(name, cancel)) return 0;
                throw new InvalidOperationException("Salesforce returned no ids at all, so nothing was removed. Check the permissions of the integration user.");
            }
        }
        return await ExecuteAsync($"delete t from {Table(name)} t where not exists (select 1 from #ids i where i.Id = t.Id)", null, cancel);
    }

    /// <summary>Drops a table created by this program, and forgets its state.</summary>
    public async Task DropTableAsync(string name, CancellationToken cancel)
    {
        await using var transaction = await BeginAsync(cancel);
        await ExecuteAsync($"drop table if exists {Table(name)}", transaction, cancel);
        await ExecuteAsync($"delete from {StateTable} where ObjectName = @name", transaction, cancel, ("@name", name));
        await transaction.CommitAsync(cancel);
    }

    private static string IndexName(string table) => $"I_{table}_SM";
    private static string Quote(string name) => "[" + name.Replace("]", "]]") + "]";
    private string Table(string name) => Quote(_options.Schema) + "." + Quote(name);
    private string Metadata(string name) => Quote(_options.MetadataSchema) + "." + Quote(name);

    private async Task<SqlTransaction> BeginAsync(CancellationToken cancel) =>
        (SqlTransaction)await _connection.BeginTransactionAsync(cancel);

    private SqlCommand Command(string sql, SqlTransaction? transaction, params (string Name, object? Value)[] parameters)
    {
        var command = new SqlCommand(sql, _connection, transaction) { CommandTimeout = CommandTimeout };
        foreach (var (name, value) in parameters)
        {
            var parameter = command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            // The default for dates is datetime, which rounds to 3 milliseconds.
            if (value is DateTime) parameter.SqlDbType = SqlDbType.DateTime2;
        }
        return command;
    }

    private async Task<int> ExecuteAsync(string sql, SqlTransaction? transaction, CancellationToken cancel, params (string Name, object? Value)[] parameters)
    {
        await using var command = Command(sql, transaction, parameters);
        return await command.ExecuteNonQueryAsync(cancel);
    }

    private async Task BulkCopyAsync(DataTable rows, string destination, SqlTransaction? transaction, CancellationToken cancel)
    {
        using var copy = new SqlBulkCopy(_connection, SqlBulkCopyOptions.Default, transaction)
        {
            DestinationTableName = destination,
            BulkCopyTimeout = CommandTimeout,
        };
        foreach (DataColumn column in rows.Columns) copy.ColumnMappings.Add(column.Ordinal, column.ColumnName);
        await copy.WriteToServerAsync(rows, cancel);
    }
}
