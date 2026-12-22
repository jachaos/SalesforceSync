using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace SalesforceSync.Tests;

/// <summary>A small in-memory Salesforce: OAuth token, describe, query and queryAll with a subset of SOQL.</summary>
public sealed class FakeSalesforce : IDisposable
{
    public sealed record Field(string Name, string Type, int Length = 0, int Precision = 0, int Scale = 0);

    public sealed class SObject
    {
        public required string Name { get; init; }
        public bool Layoutable { get; init; } = true;
        /// <summary>When set, every query on the object is rejected with this error code.</summary>
        public string? QueryError { get; set; }
        public List<Field> Fields { get; } = new();
        public List<Dictionary<string, object?>> Rows { get; } = new();
    }

    private readonly HttpListener _listener = new();
    private readonly ConcurrentDictionary<string, (List<Dictionary<string, object?>> Rows, string[] Fields, string SObject)> _locators = new();
    private int _locator;
    private int _session = 1;

    public FakeSalesforce()
    {
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            Url = "http://localhost:" + ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        _listener.Prefixes.Add(Url + "/");
        _listener.Start();
        _ = Task.Run(ServeAsync);
    }

    public string Url { get; }
    public int PageSize { get; set; } = 2000;
    public Dictionary<string, SObject> Objects { get; } = new(StringComparer.OrdinalIgnoreCase);
    public ConcurrentQueue<string> Queries { get; } = new();
    public ConcurrentQueue<Dictionary<string, string>> Logins { get; } = new();
    public string AccessToken => "token-" + _session;
    /// <summary>Lets a test answer a request itself: return null to let the server handle it.</summary>
    public Func<string, (int Status, string Body)?>? Intercept { get; set; }

    public void ExpireSession() => _session++;

    public SObject Add(string name, params Field[] fields)
    {
        var o = new SObject { Name = name };
        o.Fields.Add(new Field("Id", "id", 18));
        o.Fields.Add(new Field("IsDeleted", "boolean"));
        o.Fields.Add(new Field("SystemModstamp", "datetime"));
        o.Fields.AddRange(fields);
        Objects[name] = o;
        return o;
    }

    public static string Id(int n) => "001" + n.ToString("D15", CultureInfo.InvariantCulture);
    public static string Stamp(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'+0000'", CultureInfo.InvariantCulture);

    public static Dictionary<string, object?> Row(int id, DateTime modified, params (string Name, object? Value)[] values)
    {
        var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Id"] = Id(id), ["IsDeleted"] = false, ["SystemModstamp"] = Stamp(modified),
        };
        foreach (var (name, value) in values) row[name] = value;
        return row;
    }

    public void Dispose() => _listener.Close();

    private async Task ServeAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync(); }
            catch (Exception) { return; }

            int status;
            string body;
            try { (status, body) = await HandleAsync(context.Request); }
            catch (Exception ex) { (status, body) = Error(400, "MALFORMED_QUERY", ex.Message); }

            var bytes = Encoding.UTF8.GetBytes(body);
            context.Response.StatusCode = status;
            context.Response.ContentType = "application/json;charset=UTF-8";
            try
            {
                await context.Response.OutputStream.WriteAsync(bytes);
                context.Response.Close();
            }
            catch (Exception) { /* the client went away */ }
        }
    }

    private static (int, string) Error(int status, string code, string message) =>
        (status, JsonSerializer.Serialize(new[] { new { errorCode = code, message } }));

    private async Task<(int, string)> HandleAsync(HttpListenerRequest request)
    {
        var raw = request.RawUrl!;
        if (raw.Length > 16384) return (414, "<html>URI Too Long</html>");
        if (Intercept?.Invoke(raw) is { } answer) return answer;

        var path = request.Url!.AbsolutePath;
        if (path.EndsWith("/oauth2/token", StringComparison.Ordinal))
        {
            using var reader = new StreamReader(request.InputStream);
            var form = (await reader.ReadToEndAsync()).Split('&').Select(p => p.Split('='))
                .ToDictionary(p => p[0], p => WebUtility.UrlDecode(p[1]));
            Logins.Enqueue(form);
            return (200, JsonSerializer.Serialize(new { access_token = AccessToken, instance_url = Url }));
        }

        if (request.Headers["Authorization"] != "Bearer " + AccessToken)
            return Error(401, "INVALID_SESSION_ID", "Session expired or invalid");

        var parts = path.Trim('/').Split('/').Skip(3).ToArray(); // services/data/vNN.N/...
        if (parts[0] == "sobjects" && parts.Length == 1)
            return (200, JsonSerializer.Serialize(new
            {
                sobjects = Objects.Values.Select(o => new
                {
                    name = o.Name, label = o.Name, keyPrefix = "001", queryable = true, layoutable = o.Layoutable,
                    deprecatedAndHidden = false, customSetting = false, custom = o.Name.EndsWith("__c", StringComparison.Ordinal),
                }),
            }));

        if (parts[0] == "sobjects")
        {
            if (!Objects.TryGetValue(parts[1], out var o)) return Error(404, "NOT_FOUND", "The requested resource does not exist");
            return (200, JsonSerializer.Serialize(new
            {
                name = o.Name,
                fields = o.Fields.Select(f => new
                {
                    name = f.Name, label = f.Name, type = f.Type, length = f.Length, precision = f.Precision, scale = f.Scale,
                    digits = 0, updateable = true, calculated = false, idLookup = false, autoNumber = false,
                    referenceTo = Array.Empty<string>(), picklistValues = Array.Empty<object>(),
                }),
            }));
        }

        if (parts.Length == 2)
        {
            var cursor = parts[1].Split('-');
            if (!_locators.TryGetValue(cursor[0], out var saved)) return Error(400, "INVALID_QUERY_LOCATOR", "invalid query locator");
            return Page(saved.Rows, saved.Fields, saved.SObject, cursor[0], int.Parse(cursor[1], CultureInfo.InvariantCulture));
        }

        var soql = WebUtility.UrlDecode(request.Url.Query[(request.Url.Query.IndexOf("q=", StringComparison.Ordinal) + 2)..]);
        Queries.Enqueue(soql);
        return Query(soql, includeDeleted: parts[0].Equals("queryAll", StringComparison.OrdinalIgnoreCase));
    }

    private (int, string) Query(string soql, bool includeDeleted)
    {
        var m = Regex.Match(soql.Trim(), @"^SELECT (?<f>.+?) FROM (?<o>\w+)(?: +WHERE (?<w>.+?))?(?: +ORDER BY (?<s>.+?))?(?: +LIMIT (?<l>\d+))?$", RegexOptions.IgnoreCase);
        if (!m.Success) return Error(400, "MALFORMED_QUERY", "unexpected token: " + soql);
        var name = m.Groups["o"].Value;

        List<Dictionary<string, object?>> source;
        if (name == "EntityDefinition")
        {
            source = Objects.Values.Select(o => new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["QualifiedApiName"] = o.Name, ["DeveloperName"] = o.Name, ["DurableId"] = o.Name, ["KeyPrefix"] = "001", ["Label"] = o.Name,
                ["IsSearchable"] = true, ["IsRetrieveable"] = true, ["IsFeedEnabled"] = false, ["IsCustomizable"] = true, ["IsQueryable"] = true,
                ["IsLayoutable"] = o.Layoutable, ["IsDeprecatedAndHidden"] = false, ["IsCustomSetting"] = false, ["NamespacePrefix"] = null,
            }).ToList();
        }
        else
        {
            if (!Objects.TryGetValue(name, out var o)) return Error(400, "INVALID_TYPE", "sObject type '" + name + "' is not supported.");
            if (o.QueryError != null) return Error(400, o.QueryError, "The query was rejected");
            source = o.Rows.Where(r => includeDeleted || r.GetValueOrDefault("IsDeleted") is not true).ToList();
        }

        IEnumerable<Dictionary<string, object?>> rows = source;
        if (m.Groups["w"].Success)
        {
            var filter = new Filter(m.Groups["w"].Value);
            rows = rows.Where(filter.Matches);
        }
        if (m.Groups["f"].Value == "COUNT()")
            return (200, JsonSerializer.Serialize(new { totalSize = rows.Count(), done = true, records = Array.Empty<object>() }));

        IOrderedEnumerable<Dictionary<string, object?>>? sorted = null;
        foreach (var key in m.Groups["s"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var column = key.Split(' ')[0];
            string Key(Dictionary<string, object?> r) => r.GetValueOrDefault(column)?.ToString() ?? "";
            sorted = sorted == null ? rows.OrderBy(Key, StringComparer.Ordinal) : sorted.ThenBy(Key, StringComparer.Ordinal);
        }
        rows = sorted ?? rows;
        if (m.Groups["l"].Success) rows = rows.Take(int.Parse(m.Groups["l"].Value, CultureInfo.InvariantCulture));

        // Like the real service, a query locator is a snapshot of the results.
        var snapshot = rows.Select(r => new Dictionary<string, object?>(r, StringComparer.OrdinalIgnoreCase)).ToList();
        var fields = m.Groups["f"].Value.Split(',', StringSplitOptions.TrimEntries);
        var id = "01g" + ++_locator;
        _locators[id] = (snapshot, fields, name);
        return Page(snapshot, fields, name, id, 0);
    }

    private (int, string) Page(List<Dictionary<string, object?>> rows, string[] fields, string sobject, string locator, int offset)
    {
        var next = offset + PageSize;
        var done = next >= rows.Count;
        if (!done && sobject == "EntityDefinition")
            return Error(400, "EXCEEDED_ID_LIMIT", "EntityDefinition does not support queryMore(), use LIMIT to restrict the results to a single batch");
        var body = new Dictionary<string, object?>
        {
            ["totalSize"] = rows.Count,
            ["done"] = done,
            ["records"] = rows.Skip(offset).Take(PageSize).Select(r =>
            {
                var record = new Dictionary<string, object?> { ["attributes"] = new { type = sobject } };
                foreach (var f in fields) record[f] = r.GetValueOrDefault(f);
                return record;
            }),
        };
        if (!done) body["nextRecordsUrl"] = $"/services/data/v67.0/query/{locator}-{next}";
        return (200, JsonSerializer.Serialize(body));
    }

    /// <summary>Evaluates the WHERE conditions the synchronizer writes: comparisons, AND, OR and parentheses.</summary>
    private sealed class Filter
    {
        private readonly List<string> _tokens;
        private int _position;
        private Dictionary<string, object?> _row = null!;

        public Filter(string where) =>
            _tokens = Regex.Matches(where, @"'[^']*'|[()]|>=|<=|[<>=]|[^\s()<>=]+").Select(t => t.Value).ToList();

        public bool Matches(Dictionary<string, object?> row)
        {
            _row = row;
            _position = 0;
            var result = Or();
            if (_position != _tokens.Count) throw new InvalidOperationException("unexpected token: " + _tokens[_position]);
            return result;
        }

        private bool Accept(string token)
        {
            if (_position >= _tokens.Count || !_tokens[_position].Equals(token, StringComparison.OrdinalIgnoreCase)) return false;
            _position++;
            return true;
        }

        private bool Or() { var r = And(); while (Accept("OR")) r = And() | r; return r; }
        private bool And() { var r = Term(); while (Accept("AND")) r = Term() & r; return r; }

        private bool Term()
        {
            if (Accept("("))
            {
                var inner = Or();
                return Accept(")") ? inner : throw new InvalidOperationException("missing )");
            }
            var value = _row.GetValueOrDefault(_tokens[_position++]);
            var op = _tokens[_position++];
            var literal = _tokens[_position++];
            if (value == null) return false;
            var c = Compare(value, literal);
            return op switch { "=" => c == 0, ">" => c > 0, ">=" => c >= 0, "<" => c < 0, "<=" => c <= 0, _ => throw new InvalidOperationException(op) };
        }

        private static int Compare(object value, string literal)
        {
            if (value is bool b) return b.CompareTo(bool.Parse(literal));
            if (literal.StartsWith('\'')) return string.CompareOrdinal(value.ToString(), literal.Trim('\''));
            // Dates in SOQL are never quoted, and must be ISO 8601 with an offset.
            if (!Regex.IsMatch(literal, @"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?(Z|[+-]\d\d:?\d\d)$")) throw new InvalidOperationException("unexpected token: " + literal);
            return DateTimeOffset.Parse(value.ToString()!, CultureInfo.InvariantCulture)
                .CompareTo(DateTimeOffset.Parse(literal, CultureInfo.InvariantCulture));
        }
    }
}
