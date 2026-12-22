using System.Globalization;
using System.Text.Json;
using SalesforceSync.Salesforce;

namespace SalesforceSync.Sql;

public enum ColumnKind { Id, Text, Boolean, Int, Long, Decimal, Date, DateTime, Time }

/// <summary>A column of a copied table: how it is declared and how a JSON value turns into it.</summary>
/// <param name="Size">Characters for ids and texts (0 means max); digits after the point for decimals.</param>
public sealed record SqlColumn(string Name, ColumnKind Kind, int Size = 0)
{
    /// <summary>nvarchar(n) stops at 4,000 characters; anything longer has to be nvarchar(max).</summary>
    private const int MaxSizedText = 4000;

    /// <summary>Salesforce numbers have 18 digits at most, so 28 always leaves room for them.</summary>
    private const int DecimalPrecision = 28;

    public string SqlType => Kind switch
    {
        ColumnKind.Id => $"varchar({Size})",
        ColumnKind.Text => Size == 0 ? "nvarchar(max)" : $"nvarchar({Size})",
        ColumnKind.Boolean => "bit",
        ColumnKind.Int => "int",
        ColumnKind.Long => "bigint",
        ColumnKind.Decimal => $"decimal({DecimalPrecision},{Size})",
        ColumnKind.Date => "date",
        ColumnKind.DateTime => "datetime2(3)",
        ColumnKind.Time => "time(3)",
        _ => throw new InvalidOperationException("Unknown column kind " + Kind),
    };

    public Type ClrType => Kind switch
    {
        ColumnKind.Boolean => typeof(bool),
        ColumnKind.Int => typeof(int),
        ColumnKind.Long => typeof(long),
        ColumnKind.Decimal => typeof(decimal),
        ColumnKind.Date or ColumnKind.DateTime => typeof(DateTime),
        ColumnKind.Time => typeof(TimeSpan),
        _ => typeof(string),
    };

    /// <summary>The column for a Salesforce field, or null when the field is not copied.</summary>
    public static SqlColumn? For(SObjectField field, int maxTextLength)
    {
        switch (field.Type)
        {
            // Files are not copied, and the parts of an address or a location have their own fields.
            case "base64" or "address" or "location":
            case "textarea" when field.Length > maxTextLength:
                return null;
            case "id":
                return new(field.Name, ColumnKind.Id, 18);
            case "reference":
                return new(field.Name, ColumnKind.Id, Math.Max(field.Length, 18));
            case "boolean":
                return new(field.Name, ColumnKind.Boolean);
            case "int":
                return new(field.Name, ColumnKind.Int);
            case "long":
                return new(field.Name, ColumnKind.Long);
            case "double" or "currency" or "percent":
                return new(field.Name, ColumnKind.Decimal, Math.Clamp(field.Scale, 4, 18));
            case "date":
                return new(field.Name, ColumnKind.Date);
            case "datetime":
                return new(field.Name, ColumnKind.DateTime);
            case "time":
                return new(field.Name, ColumnKind.Time);
            default:
                // Salesforce counts characters, but an emoji takes two places in nvarchar(n).
                return new(field.Name, ColumnKind.Text, field.Length is > 0 and <= MaxSizedText / 2 ? field.Length * 2 : 0);
        }
    }

    public object Convert(JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return DBNull.Value;
        try
        {
            return Kind switch
            {
                ColumnKind.Boolean => value.GetBoolean(),
                // Salesforce writes whole numbers as 12 or as 12.0.
                ColumnKind.Int => decimal.ToInt32(value.GetDecimal()),
                ColumnKind.Long => decimal.ToInt64(value.GetDecimal()),
                ColumnKind.Decimal => Math.Round(value.GetDecimal(), Size, MidpointRounding.AwayFromZero),
                ColumnKind.Date => DateTime.ParseExact(value.GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture),
                ColumnKind.DateTime => ParseDateTime(value.GetString()!),
                ColumnKind.Time => TimeSpan.Parse(value.GetString()!.TrimEnd('Z'), CultureInfo.InvariantCulture),
                _ => Text(value),
            };
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or OverflowException)
        {
            throw new InvalidOperationException($"Field {Name} has a value that does not fit in {SqlType}.", ex);
        }
    }

    public static DateTime ParseDateTime(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).UtcDateTime;

    private string Text(JsonElement value)
    {
        var text = value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
        if (Size == 0 || text.Length <= Size) return text;
        return text[..(char.IsHighSurrogate(text[Size - 1]) ? Size - 1 : Size)];
    }
}
