using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using SalesforceSync.Salesforce;
using SalesforceSync.Sql;

namespace SalesforceSync;

public sealed record SyncSummary(int Synchronized, int Skipped, int Failed);

/// <summary>Copies every object of the org into its table. A failure in one object does not stop the others.</summary>
public sealed class SyncEngine(SalesforceClient salesforce, SqlStore store, SyncOptions options, Action<string> log)
{
    /// <summary>Salesforce rejects addresses over 16,384 bytes; this leaves room for the conditions of the query.</summary>
    private const int MaxFieldsLength = 14_000;

    /// <summary>
    /// A record gets its date when it is saved, but nobody sees it until its transaction ends, which can be minutes
    /// later. Reading this much again on each run catches those records.
    /// </summary>
    private static readonly TimeSpan Overlap = TimeSpan.FromMinutes(10);

    /// <summary>Best first: SystemModstamp also changes when the system updates a record.</summary>
    private static readonly string[] DateFields = ["SystemModstamp", "LastModifiedDate", "CreatedDate", "LoginTime"];

    /// <summary>These can only be queried with a filter on a specific record.</summary>
    private static readonly string[] NeedFilter = ["ContentDocumentLink", "ContentFolderItem"];

    public async Task<SyncSummary> RunAsync(CancellationToken cancel)
    {
        log("Reading the list of objects");
        var objects = await salesforce.DescribeGlobalAsync(cancel);
        await store.SaveObjectsAsync(objects, cancel);

        var excluded = await store.ReadTablesToSkipAsync(cancel);
        var selected = objects.Where(o => IsSelected(o, excluded)).OrderBy(o => o.Name, StringComparer.Ordinal).ToList();
        await ReviewRemovedTablesAsync(objects, excluded, cancel);

        int synchronized = 0, skipped = 0, failed = 0;
        foreach (var name in options.Objects.Where(n => !selected.Any(o => Same(o.Name, n))))
        {
            log($"{name}: failed. It does not exist, cannot be queried or is excluded");
            failed++;
        }

        foreach (var o in selected)
        {
            try
            {
                var reason = await SynchronizeAsync(o.Name, cancel);
                if (reason == null)
                {
                    synchronized++;
                }
                else
                {
                    log($"{o.Name}: skipped. {reason}");
                    skipped++;
                }
            }
            catch (SalesforceException ex) when (ex.IsLimitExceeded)
            {
                throw new SalesforceException("The org has no API calls left. The next run continues from here. " + ex.Message, ex.Code, ex.Status, ex);
            }
            catch (Exception ex) when (ex is SalesforceException or SqlException or InvalidOperationException && store.IsOpen)
            {
                log($"{o.Name}: failed. {ex.Message}");
                failed++;
                await store.SaveErrorAsync(o.Name, ex.Message, cancel);
            }
        }

        log($"Finished: {synchronized} synchronized, {skipped} skipped, {failed} failed");
        return new SyncSummary(synchronized, skipped, failed);
    }

    private bool IsSelected(SObjectSummary o, HashSet<string> excluded)
    {
        if (options.Objects.Count > 0 && !options.Objects.Any(n => Same(n, o.Name))) return false;
        if (!o.Queryable || o.DeprecatedAndHidden || o.CustomSetting || IsExcluded(o.Name, excluded)) return false;
        if (o.Name.EndsWith("Feed", StringComparison.Ordinal) || o.Name.EndsWith("Share", StringComparison.Ordinal) || o.Name.EndsWith("Tag", StringComparison.Ordinal)) return false;
        return !NeedFilter.Contains(o.Name)
            && !options.SkipNamespaces.Any(n => o.Name.StartsWith(n + "__", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Excluding an object also excludes its history: AccountHistory, or Invoice__History for Invoice__c.</summary>
    private static bool IsExcluded(string name, HashSet<string> excluded)
    {
        if (excluded.Contains(name)) return true;
        if (name == "LoginHistory" || !name.EndsWith("History", StringComparison.Ordinal)) return false;
        var parent = name[..^"History".Length];
        return excluded.Contains(parent.EndsWith("__", StringComparison.Ordinal) ? parent + "c" : parent);
    }

    /// <summary>
    /// Tables of objects that are gone or excluded. An object also disappears from the list when the user loses
    /// permission to see it, so dropping has to be asked for. Tables this program did not create are never touched.
    /// </summary>
    private async Task ReviewRemovedTablesAsync(IReadOnlyList<SObjectSummary> objects, HashSet<string> excluded, CancellationToken cancel)
    {
        foreach (var table in await store.ReadManagedTablesAsync(cancel))
        {
            if (objects.Any(o => Same(o.Name, table)) && !IsExcluded(table, excluded)) continue;
            if (options.DropRemovedTables)
            {
                await store.DropTableAsync(table, cancel);
                log($"{table}: table dropped, the object is gone or excluded");
            }
            else
            {
                log($"{table}: the object is gone or excluded. The table stays as it was");
            }
        }
    }

    /// <returns>Null when it was synchronized, or the reason why it cannot be.</returns>
    private async Task<string?> SynchronizeAsync(string name, CancellationToken cancel)
    {
        var fields = await salesforce.DescribeAsync(name, cancel);
        await store.SaveFieldsAsync(name, fields, cancel);

        var dateField = DateFields.Select(d => fields.FirstOrDefault(f => Same(f.Name, d))).FirstOrDefault(f => f != null)?.Name;
        if (dateField == null) return "It has no modification date";
        if (!fields.Any(f => f.Name == "Id")) return "It has no Id";
        var hasDeleted = fields.Any(f => f.Name == "IsDeleted");
        var columns = fields.Select(f => SqlColumn.For(f, options.MaxTextLength)).OfType<SqlColumn>().ToList();

        // Ask before creating the table, so that objects which cannot be queried leave nothing behind.
        var managed = await store.ReadManagedTablesAsync(cancel);
        if (!managed.Contains(name))
        {
            try
            {
                await foreach (var _ in salesforce.QueryAsync($"SELECT Id FROM {name} ORDER BY {dateField} LIMIT 1", hasDeleted, cancel)) { }
            }
            catch (SalesforceException ex) when (ex.IsNotQueryable)
            {
                return "It cannot be read as a whole. " + ex.Message;
            }
        }

        var state = await store.PrepareTableAsync(name, columns, dateField, cancel);
        var firstLoad = state.Loaded == null && await store.IsEmptyAsync(name, cancel);

        var (read, loadedUntil) = await LoadAsync(name, columns, dateField, hasDeleted, state.Loaded, cancel);
        var deleted = 0;
        if (hasDeleted && !firstLoad) deleted = await ApplyDeletionsAsync(name, dateField, state.Deleted, cancel);
        if (options.Reconcile) deleted += await ReconcileAsync(name, hasDeleted, cancel);

        await store.SaveStateAsync(name, new SyncState(loadedUntil, loadedUntil), cancel);
        log($"{name}: {read:N0} read, {deleted:N0} deleted");
        return null;
    }

    private async Task<(long Read, DateTime? LoadedUntil)> LoadAsync(
        string name, List<SqlColumn> columns, string dateField, bool hasDeleted, DateTime? since, CancellationToken cancel)
    {
        var groups = SplitColumns(columns, dateField);
        long read = 0;
        var loadedUntil = since;

        for (var i = 0; i < groups.Count; i++)
        {
            var conditions = new List<string>();
            if (hasDeleted) conditions.Add("IsDeleted = FALSE");
            if (since != null) conditions.Add($"{dateField} >= {SoqlDate(since.Value - Overlap)}");
            var soql = $"SELECT {string.Join(",", groups[i].Select(c => c.Name))} FROM {name}"
                + (conditions.Count > 0 ? " WHERE " + string.Join(" AND ", conditions) : "")
                + $" ORDER BY {dateField}";

            // queryAll also returns the activities that Salesforce archives after a year.
            await foreach (var records in salesforce.QueryAsync(soql, hasDeleted, cancel))
            {
                var page = ToTable(records, groups[i]);
                if (i == 0)
                {
                    read += page.Rows.Count;
                    loadedUntil = Latest(page, dateField, loadedUntil);
                }
                // The records come in order of date, so an interrupted load can go on from its last page. With several
                // groups of columns a row is not complete until the last one, and the progress is saved at the end.
                await store.UpsertAsync(name, page, groups.Count == 1 ? loadedUntil : null, cancel);
            }
        }
        return (read, loadedUntil);
    }

    /// <summary>Splits the columns of very wide objects over several queries. All of them carry the id and the date.</summary>
    private static List<List<SqlColumn>> SplitColumns(List<SqlColumn> columns, string dateField)
    {
        var common = columns.Where(c => c.Name == "Id" || c.Name == dateField).ToList();
        var groups = new List<List<SqlColumn>> { new(common) };
        var length = 0;
        foreach (var column in columns.Except(common))
        {
            var size = column.Name.Length + 3; // the comma is written as %2C
            if (length + size > MaxFieldsLength)
            {
                groups.Add(new(common));
                length = 0;
            }
            groups[^1].Add(column);
            length += size;
        }
        return groups;
    }

    private async Task<int> ApplyDeletionsAsync(string name, string dateField, DateTime? since, CancellationToken cancel)
    {
        var soql = $"SELECT Id FROM {name} WHERE IsDeleted = TRUE";
        // Deleting a record changes its SystemModstamp, but not the other dates.
        if (since != null && dateField == "SystemModstamp") soql += $" AND {dateField} >= {SoqlDate(since.Value - Overlap)}";

        var deleted = 0;
        await foreach (var records in salesforce.QueryAsync(soql, true, cancel))
            deleted += await store.DeleteAsync(name, ToTable(records, [IdColumn]), cancel);
        return deleted;
    }

    private async Task<int> ReconcileAsync(string name, bool hasDeleted, CancellationToken cancel)
    {
        await store.StartIdsAsync(cancel);
        var soql = $"SELECT Id FROM {name}" + (hasDeleted ? " WHERE IsDeleted = FALSE" : "");
        await foreach (var records in salesforce.QueryAsync(soql, hasDeleted, cancel))
            await store.AddIdsAsync(ToTable(records, [IdColumn]), cancel);
        return await store.DeleteMissingAsync(name, cancel);
    }

    private static readonly SqlColumn IdColumn = new("Id", ColumnKind.Id, 18);

    private static DataTable ToTable(JsonElement records, List<SqlColumn> columns)
    {
        var table = new DataTable();
        foreach (var column in columns) table.Columns.Add(column.Name, column.ClrType);
        foreach (var record in records.EnumerateArray())
        {
            var row = table.NewRow();
            for (var i = 0; i < columns.Count; i++)
                row[i] = record.TryGetProperty(columns[i].Name, out var value) ? columns[i].Convert(value) : DBNull.Value;
            table.Rows.Add(row);
        }
        return table;
    }

    private static DateTime? Latest(DataTable page, string dateField, DateTime? current)
    {
        foreach (DataRow row in page.Rows)
            if (row[dateField] is DateTime date && (current == null || date > current)) current = date;
        return current;
    }

    // The invariant culture matters: in others the hours are not separated by colons.
    private static string SoqlDate(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
