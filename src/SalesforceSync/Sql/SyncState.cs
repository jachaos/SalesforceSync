namespace SalesforceSync.Sql;

/// <summary>How far an object has been synchronized. All the dates are UTC.</summary>
/// <param name="Loaded">Modification date of the last record copied, or null when nothing is.</param>
/// <param name="Deleted">Deletions up to this date have already been applied.</param>
public sealed record SyncState(DateTime? Loaded, DateTime? Deleted);
