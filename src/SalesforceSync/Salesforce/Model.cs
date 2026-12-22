using System.Text.Json.Serialization;

namespace SalesforceSync.Salesforce;

public sealed record SObjectSummary
{
    public required string Name { get; init; }
    public string? Label { get; init; }
    public string? KeyPrefix { get; init; }
    public bool Queryable { get; init; }
    public bool Custom { get; init; }
    public bool CustomSetting { get; init; }
    public bool DeprecatedAndHidden { get; init; }
}

public sealed record SObjectField
{
    public required string Name { get; init; }
    public required string Type { get; init; }
    public string? Label { get; init; }
    public int Length { get; init; }
    public int Digits { get; init; }
    public int Precision { get; init; }
    public int Scale { get; init; }
    public bool Updateable { get; init; }
    public bool Calculated { get; init; }
    public bool IdLookup { get; init; }
    public bool AutoNumber { get; init; }
    public IReadOnlyList<string> ReferenceTo { get; init; } = [];
}

internal sealed record DescribeGlobalResult(IReadOnlyList<SObjectSummary> Sobjects);

internal sealed record DescribeResult(IReadOnlyList<SObjectField> Fields);

internal sealed record TokenResult(
    [property: JsonPropertyName("access_token")] string? AccessToken,
    [property: JsonPropertyName("instance_url")] string? InstanceUrl);
