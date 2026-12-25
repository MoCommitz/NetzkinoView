using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.NetzkinoView;

public sealed record Film(long Id, string Title, int? Year, string? Imdb, int? Fsk,
    bool? Drm, long? Start, long? End, long[] Categories, string[] Countries,
    string[] Offers, string[] Genres, string[] Stars, string? Director, string? Streaming)
{
    private static JsonElement Field(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) ? value : default;

    private static IEnumerable<string> Values(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
                foreach (var text in Values(item)) yield return text;
        }
        else if (value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
        {
            var text = value.ToString().Trim();
            if (text.Length != 0) yield return text;
        }
    }

    private static long Key(string? text) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0
            ? n : throw new InvalidDataException("Ungültige ID.");

    private static long? Utc(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt)
            ? dt.ToUnixTimeMilliseconds() : null;

    public static Film Parse(JsonElement post)
    {
        var fields = Field(post, "custom_fields");
        string? Custom(string name) => Values(Field(fields, name)).FirstOrDefault();
        int? Number(string name) => int.TryParse(Custom(name), out var n) ? n : null;
        static string[] List(JsonElement obj, string name) => Values(Field(obj, name))
            .SelectMany(s => s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        var imdb = Regex.Match(Custom("IMDb-Link") ?? "", @"tt[0-9]+");
        var id = Field(post, "id");
        return new Film(Key(id.ValueKind is JsonValueKind.Number or JsonValueKind.String ? id.ToString() : null),
            Values(Field(post, "title")).FirstOrDefault() ?? throw new InvalidDataException("Titel fehlt."),
            Number("Jahr"), imdb.Success ? imdb.Value : null, Number("FSK"),
            bool.TryParse(Custom("drm"), out var drm) ? drm : null,
            Utc(Custom("licenseStart")), Utc(Custom("licenseEnd")),
            Values(Field(post, "categories")).Select(Key).Distinct().ToArray(),
            List(fields, "activeCountries"), List(post, "properties"), List(post, "genres"),
            List(fields, "Stars"), Custom("Regisseur"), Custom("Streaming"));
    }
}
