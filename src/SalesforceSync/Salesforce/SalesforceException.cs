using System.Net;

namespace SalesforceSync.Salesforce;

/// <summary>An error answered by Salesforce, with its error code when there is one.</summary>
public sealed class SalesforceException(string message, string? code = null, HttpStatusCode? status = null, Exception? inner = null)
    : Exception(message, inner)
{
    public string? Code { get; } = code;
    public HttpStatusCode? Status { get; } = status;

    public bool IsExpiredSession => Status == HttpStatusCode.Unauthorized || Code == "INVALID_SESSION_ID";

    /// <summary>The org has used up its API calls, so every other request would fail too.</summary>
    public bool IsLimitExceeded => Code == "REQUEST_LIMIT_EXCEEDED";

    /// <summary>The object cannot be read with a plain query, for example because it demands a filter.</summary>
    public bool IsNotQueryable => Code is "MALFORMED_QUERY" or "INVALID_TYPE_FOR_OPERATION" or "INVALID_TYPE"
        or "EXTERNAL_OBJECT_UNSUPPORTED_EXCEPTION" or "OPERATION_NOT_SUPPORTED" or "INVALID_FIELD" or "FUNCTIONALITY_NOT_ENABLED";

    /// <summary>Trying the same request again later can work.</summary>
    public bool IsTransient => Status is null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
        || (int?)Status >= 500 || Code is "QUERY_TIMEOUT" or "SERVER_UNAVAILABLE" or "UNABLE_TO_LOCK_ROW";
}
