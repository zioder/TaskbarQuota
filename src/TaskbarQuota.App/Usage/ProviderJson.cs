using System;
using System.Globalization;
using System.Text.Json;

namespace TaskbarQuota.Usage
{
    /// <summary>
    /// Shared JsonElement reading helpers for provider API payloads.
    /// </summary>
    internal static class ProviderJson
    {
        public static bool TryGetFirstProperty(JsonElement obj, out JsonElement value, params string[] names)
        {
            if (obj.ValueKind == JsonValueKind.Object)
            {
                foreach (var name in names)
                {
                    if (obj.TryGetProperty(name, out value) && value.ValueKind != JsonValueKind.Null)
                        return true;
                }
            }

            value = default;
            return false;
        }

        public static bool TryGetObject(JsonElement obj, string name, out JsonElement result)
        {
            if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out result) && result.ValueKind == JsonValueKind.Object)
                return true;

            result = default;
            return false;
        }

        public static string? GetString(JsonElement obj, string name)
            => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

        public static string? GetString(JsonElement obj, params string[] names)
        {
            if (obj.ValueKind != JsonValueKind.Object) return null;
            foreach (var name in names)
            {
                if (obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                    return value.GetString();
            }

            return null;
        }

        public static double? GetDouble(JsonElement obj, string name)
        {
            if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var value)) return null;
            return value.ValueKind switch
            {
                JsonValueKind.Number => value.GetDouble(),
                JsonValueKind.String when double.TryParse(value.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed) => parsed,
                _ => null,
            };
        }

        public static double? GetDouble(JsonElement obj, params string[] names)
        {
            if (obj.ValueKind != JsonValueKind.Object) return null;
            foreach (var name in names)
            {
                if (GetDouble(obj, name) is { } value)
                    return value;
            }

            return null;
        }

        public static int? GetInt32(JsonElement obj, string name)
        {
            if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var value)) return null;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number)) return number;
            if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number)) return number;
            return null;
        }

        public static bool? GetBool(JsonElement obj, params string[] names)
        {
            if (obj.ValueKind != JsonValueKind.Object) return null;
            foreach (var name in names)
            {
                if (obj.TryGetProperty(name, out var value))
                {
                    if (value.ValueKind == JsonValueKind.True) return true;
                    if (value.ValueKind == JsonValueKind.False) return false;
                }
            }

            return null;
        }

        public static DateTimeOffset? GetDateTimeOffset(
            JsonElement obj,
            string name,
            DateTimeStyles styles = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal)
        {
            if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
                return null;

            return DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, styles, out var parsed)
                ? parsed
                : null;
        }
    }
}
