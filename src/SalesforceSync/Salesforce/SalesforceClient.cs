using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace SalesforceSync.Salesforce;

/// <summary>The few calls of the Salesforce REST API that the synchronizer needs.</summary>
public sealed class SalesforceClient(HttpClient http, SyncOptions options)
{
    private const int MaxAttempts = 6;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private string? _token;
    private string _instanceUrl = "";

    /// <summary>First pause before trying a failed request again. It doubles each time.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Redirects are not followed, so that the access token only goes to the address Salesforce gave.</summary>
    public static HttpClient CreateHttpClient() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    {
        Timeout = TimeSpan.FromMinutes(5),
    };

    public async Task<IReadOnlyList<SObjectSummary>> DescribeGlobalAsync(CancellationToken cancel)
    {
        using var body = await GetAsync(DataPath("sobjects"), cancel);
        return body.Deserialize<DescribeGlobalResult>(Json)!.Sobjects;
    }

    public async Task<IReadOnlyList<SObjectField>> DescribeAsync(string sobject, CancellationToken cancel)
    {
        using var body = await GetAsync(DataPath($"sobjects/{Uri.EscapeDataString(sobject)}/describe"), cancel);
        return body.Deserialize<DescribeResult>(Json)!.Fields;
    }

    /// <summary>Runs a query and returns its pages. Each page is only valid until the next one is requested.</summary>
    /// <param name="includeAll">Also search the recycle bin and the archived activities.</param>
    public async IAsyncEnumerable<JsonElement> QueryAsync(string soql, bool includeAll, [EnumeratorCancellation] CancellationToken cancel)
    {
        var next = QueryPath(soql, includeAll);
        while (next != null)
        {
            using var body = await GetAsync(next, cancel);
            yield return body.RootElement.GetProperty("records");
            next = body.RootElement.TryGetProperty("nextRecordsUrl", out var url) ? url.GetString() : null;
        }
    }

    public string QueryPath(string soql, bool includeAll) =>
        DataPath((includeAll ? "queryAll" : "query") + "?q=" + Uri.EscapeDataString(soql));

    private string DataPath(string path) => $"/services/data/{options.ApiVersion}/{path}";

    private async Task<JsonDocument> GetAsync(string path, CancellationToken cancel)
    {
        if (!path.StartsWith("/services/data/", StringComparison.Ordinal))
            throw new SalesforceException("Salesforce returned an unexpected address for the next page.", status: HttpStatusCode.OK);

        var renewed = false;
        for (var attempt = 1; ; attempt++)
        {
            TimeSpan? retryAfter = null;
            try
            {
                if (_token == null) await LoginAsync(cancel);
                using var request = new HttpRequestMessage(HttpMethod.Get, _instanceUrl + path);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel);
                retryAfter = response.Headers.RetryAfter?.Delta;
                if (!response.IsSuccessStatusCode) throw await ReadErrorAsync(response, cancel);
                await using var stream = await response.Content.ReadAsStreamAsync(cancel);
                return await JsonDocument.ParseAsync(stream, cancellationToken: cancel);
            }
            catch (SalesforceException ex) when (ex.IsExpiredSession && _token != null && !renewed)
            {
                _token = null;
                renewed = true;
            }
            catch (Exception ex) when (IsTransient(ex, cancel))
            {
                if (attempt >= MaxAttempts)
                    throw ex as SalesforceException ?? new SalesforceException("Salesforce did not answer: " + ex.Message, inner: ex);
                var delay = RetryDelay * Math.Pow(2, attempt - 1);
                if (retryAfter > delay) delay = retryAfter.Value;
                await Task.Delay(delay < MaxDelay ? delay : MaxDelay, cancel);
            }
        }
    }

    private static readonly TimeSpan MaxDelay = TimeSpan.FromMinutes(2);

    private static bool IsTransient(Exception ex, CancellationToken cancel) => ex switch
    {
        SalesforceException s => s.IsTransient,
        // HttpClient reports its own timeout as a cancellation.
        OperationCanceledException => !cancel.IsCancellationRequested,
        // A connection cut half way through the body shows up as an IOException or as broken JSON.
        HttpRequestException or IOException or JsonException => true,
        _ => false,
    };

    private async Task LoginAsync(CancellationToken cancel)
    {
        var form = new Dictionary<string, string>
        {
            ["client_id"] = options.ClientId,
            ["client_secret"] = options.ClientSecret,
            ["grant_type"] = options.Username == null ? "client_credentials" : "password",
        };
        if (options.Username != null)
        {
            form["username"] = options.Username;
            form["password"] = options.Password + options.SecurityToken;
        }

        using var content = new FormUrlEncodedContent(form);
        using var response = await http.PostAsync(options.LoginUrl + "/services/oauth2/token", content, cancel);
        if (!response.IsSuccessStatusCode)
        {
            var error = await ReadErrorAsync(response, cancel);
            throw new SalesforceException("Salesforce rejected the login: " + error.Message, error.Code, error.Status);
        }

        var token = JsonSerializer.Deserialize<TokenResult>(await response.Content.ReadAsStringAsync(cancel), Json);
        if (string.IsNullOrEmpty(token?.AccessToken) || !Uri.TryCreate(token.InstanceUrl, UriKind.Absolute, out var instance)
            || (instance.Scheme != Uri.UriSchemeHttps && !instance.IsLoopback))
            throw new SalesforceException("Salesforce did not return a valid access token.", status: response.StatusCode);
        _instanceUrl = token.InstanceUrl!.TrimEnd('/');
        _token = token.AccessToken;
    }

    /// <summary>Errors come as [{errorCode, message}], or as {error, error_description} from the login.</summary>
    private static async Task<SalesforceException> ReadErrorAsync(HttpResponseMessage response, CancellationToken cancel)
    {
        var body = await response.Content.ReadAsStringAsync(cancel);
        string? code = null, message = null;
        try
        {
            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;
            if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0) root = root[0];
            if (root.ValueKind == JsonValueKind.Object)
            {
                code = Text(root, "errorCode") ?? Text(root, "error");
                message = Text(root, "message") ?? Text(root, "error_description");
            }
        }
        catch (JsonException)
        {
            // Proxies and overloaded servers answer HTML.
        }
        return new SalesforceException($"{code ?? "HTTP " + (int)response.StatusCode}: {message ?? response.ReasonPhrase}", code, response.StatusCode);
    }

    private static string? Text(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
