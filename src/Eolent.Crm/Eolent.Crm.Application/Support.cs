using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Eolent.Kernel.Errors;

namespace Eolent.Crm.Application;

/// <summary>Small helpers for text that comes from a client.</summary>
public static class CrmText
{
    /// <summary>Trims a text; an empty one is null.</summary>
    public static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>The normalised address that the duplicate check compares: trimmed and lower case; null for an empty text.</summary>
    public static string? EmailKey(string? email) => Clean(email)?.ToLowerInvariant();

    /// <summary>The lower-case text the list search looks in.</summary>
    public static string SearchKey(string? name, string? emailKey, string? company) => string.Join(' ', new[] { name, emailKey, company }.Where(static v => v is not null)).ToLowerInvariant();

    /// <summary>Whether the text looks like an address: one at-sign with text on both sides and no space.</summary>
    public static bool LooksLikeEmail(string email)
    {
        var at = email.IndexOf('@', StringComparison.Ordinal);
        return at > 0 && at == email.LastIndexOf('@') && at < email.Length - 1 && !email.Any(char.IsWhiteSpace);
    }
}

/// <summary>
/// A JSON Merge Patch of text properties (RFC 7396): an absent property is left alone, <c>null</c> clears it, text sets it; any other type is a validation error naming the property.
/// </summary>
public sealed class MergePatch
{
    private readonly Dictionary<string, string?> _values = new(StringComparer.Ordinal);

    private MergePatch()
    {
    }

    /// <summary>Reads the named properties of a JSON object: text, and for the names in <paramref name="numbers"/> also a JSON number (kept as its text).</summary>
    public static MergePatch Read(JsonElement body, IReadOnlyCollection<string> names, IReadOnlyCollection<string>? numbers = null)
    {
        ArgumentNullException.ThrowIfNull(names);
        if (body.ValueKind != JsonValueKind.Object)
        {
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        }

        var patch = new MergePatch();
        var problems = new List<ValidationItem>();
        foreach (var name in names)
        {
            if (!body.TryGetProperty(name, out var value))
            {
                continue;
            }

            switch (value.ValueKind)
            {
                case JsonValueKind.Null:
                    patch._values[name] = null;
                    break;
                case JsonValueKind.String:
                    patch._values[name] = value.GetString();
                    break;
                case JsonValueKind.Number when numbers is not null && numbers.Contains(name):
                    patch._values[name] = value.GetRawText();
                    break;
                default:
                    problems.Add(ValidationItem.Invalid(name));
                    break;
            }
        }

        if (problems.Count > 0)
        {
            throw new EolentValidationException(problems);
        }

        return patch;
    }

    /// <summary>Whether the patch names the property.</summary>
    public bool Has(string name) => _values.ContainsKey(name);

    /// <summary>The value of the property in the patch, or <paramref name="current"/> when it is not named.</summary>
    public string? Apply(string name, string? current) => _values.TryGetValue(name, out var value) ? value : current;

    /// <summary>Formats a date as the cursors do.</summary>
    public static string Stamp(DateTimeOffset at) => at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
}
