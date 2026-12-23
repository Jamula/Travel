using System.Text.Json;

namespace Travel.Web;

public static class TripPreferences
{
    public static string? Format(JsonElement? preference)
    {
        if (preference is not { ValueKind: not JsonValueKind.Null } value) return null;
        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString()!;
            return IsJsonInput(text) || text != text.Trim() || HasLineBreak(text) ? JsonSerializer.Serialize(text) : text;
        }
        if (value.ValueKind == JsonValueKind.Array)
        {
            var items = value.EnumerateArray().ToArray();
            if (items.Length > 0 && items.All(item => item.ValueKind == JsonValueKind.String &&
                item.GetString() is { } text && !string.IsNullOrWhiteSpace(text) && text == text.Trim() && !text.Contains(',') && !HasLineBreak(text)))
            {
                var text = string.Join(", ", items.Select(item => item.GetString()));
                if (!IsJsonInput(text)) return text;
            }
        }
        return JsonSerializer.Serialize(value);
    }

    public static bool TryParse(string? input, JsonElement? original, out JsonElement? preference, out string? error)
    {
        preference = null;
        error = null;
        if (string.IsNullOrWhiteSpace(input)) return true;
        if (IsJsonInput(input))
        {
            try
            {
                using var document = JsonDocument.Parse(input);
                var value = document.RootElement;
                if (value.ValueKind is not (JsonValueKind.String or JsonValueKind.Array or JsonValueKind.Object) ||
                    value.ValueKind == JsonValueKind.Array && value.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String) ||
                    value.ValueKind == JsonValueKind.Object && value.EnumerateObject().Any(item => item.Value.ValueKind != JsonValueKind.String))
                {
                    error = "Preferences must be a string, a list of strings, or an object with string values.";
                    return false;
                }
                preference = value.Clone();
                return true;
            }
            catch (JsonException)
            {
                error = "Enter valid JSON for preferences, or separate items with commas.";
                return false;
            }
        }
        preference = original is { ValueKind: JsonValueKind.String }
            ? JsonSerializer.SerializeToElement(input.Trim())
            : JsonSerializer.SerializeToElement(input.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        return true;
    }

    private static bool IsJsonInput(string text)
    {
        var trimmed = text.AsSpan().TrimStart();
        return !trimmed.IsEmpty && trimmed[0] is '{' or '[' or '"';
    }

    private static bool HasLineBreak(string text) => text.Contains('\r') || text.Contains('\n');
}
