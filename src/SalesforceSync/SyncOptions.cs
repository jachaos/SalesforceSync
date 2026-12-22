namespace SalesforceSync;

/// <summary>Raised when the configuration is missing or wrong. The message is safe to show.</summary>
public sealed class ConfigurationException(string message) : Exception(message);

/// <summary>Everything the synchronizer needs to know, read from environment variables.</summary>
public sealed record SyncOptions
{
    public required string SqlConnection { get; init; }
    public required string ClientId { get; init; }
    public required string ClientSecret { get; init; }

    /// <summary>The My Domain URL of the org. login/test.salesforce.com only work with a user name and password.</summary>
    public string LoginUrl { get; init; } = "https://login.salesforce.com";
    public string? Username { get; init; }
    public string? Password { get; init; }
    public string? SecurityToken { get; init; }
    public string ApiVersion { get; init; } = "v67.0";

    /// <summary>Schema of the copied tables.</summary>
    public string Schema { get; init; } = "dbo";
    /// <summary>Schema of the tables the synchronizer keeps for itself.</summary>
    public string MetadataSchema { get; init; } = "data";

    /// <summary>When not empty, only these objects are synchronized.</summary>
    public IReadOnlyCollection<string> Objects { get; init; } = [];
    public IReadOnlyCollection<string> SkipNamespaces { get; init; } = DefaultSkipNamespaces;
    /// <summary>Text areas longer than this are not copied.</summary>
    public int MaxTextLength { get; init; } = 32768;

    /// <summary>Take over tables that already exist and were not created by this program.</summary>
    public bool AdoptExistingTables { get; init; }
    /// <summary>Drop the tables this program created once their object is gone or skipped.</summary>
    public bool DropRemovedTables { get; init; }
    /// <summary>Compare all the record ids, to remove rows that were deleted for good in Salesforce.</summary>
    public bool Reconcile { get; init; }

    public static readonly string[] DefaultSkipNamespaces =
        ["ffirule", "ffpd_dm", "ffvat", "ffbf", "fferpcore", "ffps", "pi", "PowerLoader"];

    public static SyncOptions Read(Func<string, string?> variable, IReadOnlyList<string> args)
    {
        string? Get(string name) => variable("SFSYNC_" + name) is { } v && !string.IsNullOrWhiteSpace(v) ? v : null;
        var missing = new List<string>();
        string Required(string name)
        {
            if (Get(name) is { } value) return value;
            missing.Add("SFSYNC_" + name);
            return "";
        }
        bool Flag(string name) => Get(name)?.Trim().ToLowerInvariant() switch
        {
            null or "0" or "false" or "no" => false,
            "1" or "true" or "yes" => true,
            var other => throw new ConfigurationException($"SFSYNC_{name} must be true or false, not '{other}'."),
        };

        var options = new SyncOptions
        {
            SqlConnection = Required("SQL_CONNECTION"),
            ClientId = Required("CLIENT_ID"),
            ClientSecret = Required("CLIENT_SECRET"),
            Username = Get("USERNAME"),
            Password = Get("PASSWORD"),
            SecurityToken = Get("SECURITY_TOKEN"),
            AdoptExistingTables = Flag("ADOPT_EXISTING_TABLES"),
            DropRemovedTables = Flag("DROP_REMOVED_TABLES"),
        };
        if (missing.Count > 0) throw new ConfigurationException("Missing environment variables: " + string.Join(", ", missing) + ".");

        if (Get("LOGIN_URL") is { } url) options = options with { LoginUrl = url.Trim().TrimEnd('/') };
        if (Get("API_VERSION") is { } api) options = options with { ApiVersion = "v" + api.Trim().TrimStart('v', 'V') };
        if (Get("SCHEMA") is { } schema) options = options with { Schema = schema.Trim() };
        if (Get("METADATA_SCHEMA") is { } metadata) options = options with { MetadataSchema = metadata.Trim() };
        if (Get("OBJECTS") is { } objects) options = options with { Objects = List(objects) };
        // An empty value is meaningful here: it means that no namespace is skipped.
        if (variable("SFSYNC_SKIP_NAMESPACES") is { } namespaces) options = options with { SkipNamespaces = List(namespaces) };
        if (Get("MAX_TEXT_LENGTH") is { } length)
            options = options with
            {
                MaxTextLength = int.TryParse(length, out var n) && n > 0 ? n : throw new ConfigurationException("SFSYNC_MAX_TEXT_LENGTH must be a positive number."),
            };

        for (var i = 0; i < args.Count; i++)
        {
            options = args[i] switch
            {
                "--reconcile" => options with { Reconcile = true },
                "--objects" when i + 1 < args.Count => options with { Objects = List(args[++i]) },
                _ => throw new ConfigurationException($"Unknown argument '{args[i]}'. Run with --help to see the options."),
            };
        }

        options.Validate();
        return options;
    }

    private void Validate()
    {
        if (!Uri.TryCreate(LoginUrl, UriKind.Absolute, out var login) || (login.Scheme != Uri.UriSchemeHttps && !login.IsLoopback))
            throw new ConfigurationException("SFSYNC_LOGIN_URL must be an https address.");
        if (Username == null != (Password == null))
            throw new ConfigurationException("Set both SFSYNC_USERNAME and SFSYNC_PASSWORD, or neither.");
        if (Username == null && login.Host is ("login.salesforce.com" or "test.salesforce.com"))
            throw new ConfigurationException("The client credentials flow needs SFSYNC_LOGIN_URL to be your My Domain address, such as https://example.my.salesforce.com.");
        if (string.Equals(Schema, MetadataSchema, StringComparison.OrdinalIgnoreCase))
            throw new ConfigurationException("SFSYNC_SCHEMA and SFSYNC_METADATA_SCHEMA must be different.");
    }

    private static string[] List(string value) =>
        value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
