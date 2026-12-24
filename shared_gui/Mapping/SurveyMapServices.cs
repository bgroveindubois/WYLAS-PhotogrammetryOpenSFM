using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Wylas.Gnss.Desktop.Mapping;

public enum PlssLayer { Township = 1, Section, Intersected }
public readonly record struct PlssPosition(double Longitude, double Latitude);
public readonly record struct PlssBounds(double West, double South, double East, double North);
public sealed record PlssFeature(string ObjectId, string TownshipId, string Label, string? State, string? Meridian,
    IReadOnlyList<IReadOnlyList<PlssPosition>> Rings);
public sealed record SurveyAddressMatch(string Label, PlssPosition Location);

/// <summary>Reads explicitly requested public map features. All result positions are longitude and latitude in degrees.</summary>
public sealed class SurveyMapServices(HttpClient? http = null)
{
    public const string PlssSource = "https://gis.blm.gov/natlplss/rest/services/Cadastral/BLM_Natl_PLSS_CadNSDI/MapServer";
    public const string AddressSource = "https://geocoding.geo.census.gov/geocoder/locations/onelineaddress";
    private const int PageSize = 400;
    private const int MaximumFeatures = 8000;
    private static readonly HttpClient SharedClient = new() { Timeout = TimeSpan.FromSeconds(25) };
    private static readonly Regex TownshipRangePattern = new(
        @"^T\s*(?<tn>\d{1,3})\s*(?<td>[NS])\s*R\s*(?<rn>\d{1,3})\s*(?<rd>[EW])(?:\s*,?\s*(?<state>[A-Z]{2}))?$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
    private readonly HttpClient _http = http ?? SharedClient;

    public async Task<IReadOnlyList<PlssFeature>> FindTownshipsAsync(string townshipRange, CancellationToken token = default)
    {
        var match = TownshipRangePattern.Match(townshipRange.Trim());
        if (!match.Success)
            throw new ArgumentException("Enter township and range such as T41NR108W, WY.", nameof(townshipRange));
        string TownshipValue(string group) => match.Groups[group].Value.ToUpperInvariant();
        var township = int.Parse(TownshipValue("tn"), CultureInfo.InvariantCulture);
        var range = int.Parse(TownshipValue("rn"), CultureInfo.InvariantCulture);
        var state = TownshipValue("state");
        var where = FormattableString.Invariant(
            $"TWNSHPNO IN ('{township}','{township:000}') AND TWNSHPDIR='{TownshipValue("td")}' AND RANGENO IN ('{range}','{range:000}') AND RANGEDIR='{TownshipValue("rd")}'");
        if (state.Length > 0)
            where += $" AND STATEABBR='{state}'";
        return await ReadPlssAsync(PlssLayer.Township, where, null, token).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<PlssFeature>> DownloadPlssAsync(PlssLayer layer, string? townshipId = null,
        int? section = null, PlssBounds? bounds = null, CancellationToken token = default)
    {
        if (!Enum.IsDefined(layer))
            throw new ArgumentOutOfRangeException(nameof(layer));
        if (townshipId is null && bounds is null)
            throw new ArgumentException("Select a township, point or area first.");
        if (townshipId is { } id && (id.Length is < 1 or > 50 || !id.All(char.IsAsciiLetterOrDigit)))
            throw new ArgumentException("The selected BLM township identifier is invalid.", nameof(townshipId));
        if (section is < 1 or > 36)
            throw new ArgumentOutOfRangeException(nameof(section), "Enter a section from 1 through 36.");
        var where = townshipId is null ? "1=1" : $"PLSSID='{townshipId}'";
        if (section is { } number && layer != PlssLayer.Township)
            where += FormattableString.Invariant($" AND FRSTDIVTYP='SN' AND FRSTDIVNO IN ('{number}','{number:00}','{number:000}')");
        return await ReadPlssAsync(layer, where, bounds, token).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SurveyAddressMatch>> FindAddressesAsync(string address, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(address))
            throw new ArgumentException("Enter a U.S. street address.", nameof(address));
        var url = $"{AddressSource}?address={Uri.EscapeDataString(address.Trim())}&benchmark=Public_AR_Current&format=json";
        using var response = await RequestAsync(url, token).ConfigureAwait(false);
        var result = new List<SurveyAddressMatch>();
        foreach (var match in response.RootElement.GetProperty("result").GetProperty("addressMatches").EnumerateArray())
        {
            var coordinates = match.GetProperty("coordinates");
            var longitude = coordinates.GetProperty("x").GetDouble();
            var latitude = coordinates.GetProperty("y").GetDouble();
            if (ValidPosition(longitude, latitude) && ReadText(match, "matchedAddress") is { Length: > 0 } label)
                result.Add(new(label, new(longitude, latitude)));
        }
        return result;
    }

    private async Task<IReadOnlyList<PlssFeature>> ReadPlssAsync(PlssLayer layer, string where, PlssBounds? bounds,
        CancellationToken token)
    {
        var geometry = string.Empty;
        if (bounds is { } box)
        {
            if (!ValidPosition(box.West, box.South) || !ValidPosition(box.East, box.North)
                || box.West > box.East || box.South > box.North)
                throw new ArgumentException("Select an area with valid longitude and latitude bounds.", nameof(bounds));
            var point = box.West == box.East && box.South == box.North;
            var coordinates = point
                ? FormattableString.Invariant($"{box.West:R},{box.South:R}")
                : FormattableString.Invariant($"{box.West:R},{box.South:R},{box.East:R},{box.North:R}");
            geometry = $"&geometryType={(point ? "esriGeometryPoint" : "esriGeometryEnvelope")}&geometry={Uri.EscapeDataString(coordinates)}&inSR=4326&spatialRel=esriSpatialRelIntersects";
        }
        var fields = layer switch
        {
            PlssLayer.Township => "OBJECTID,PLSSID,TWNSHPLAB,STATEABBR,PRINMER,SRVNAME",
            PlssLayer.Section => "OBJECTID,PLSSID,FRSTDIVLAB,FRSTDIVNO",
            _ => "OBJECTID,PLSSID,FRSTDIVLAB,STATEABBR,PRINMER,QSEC,QQSEC,GOVLOT,SECDIVLAB,SURVLAB"
        };
        var url = $"{PlssSource}/{(int)layer}/query?f=json&where={Uri.EscapeDataString(where)}&outFields={fields}&outSR=4326&returnGeometry=true&returnTrueCurves=false&orderByFields=OBJECTID%20ASC&resultRecordCount={PageSize}{geometry}";
        var result = new List<PlssFeature>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var offset = 0; ; offset += PageSize)
        {
            using var response = await RequestAsync($"{url}&resultOffset={offset}", token).ConfigureAwait(false);
            if (response.RootElement.TryGetProperty("spatialReference", out var spatialReference)
                && ReadText(spatialReference, "wkid") != "4326" && ReadText(spatialReference, "latestWkid") != "4326")
                throw new InvalidDataException("The BLM provider did not return the requested geographic reference system.");
            var page = response.RootElement.GetProperty("features");
            foreach (var item in page.EnumerateArray())
            {
                var feature = ParseFeature(item, layer);
                if (!seen.Add(feature.ObjectId))
                    throw new InvalidDataException("The BLM query returned repeated object IDs. Refresh the selection.");
                result.Add(feature);
            }
            var exceeded = response.RootElement.TryGetProperty("exceededTransferLimit", out var cap) && cap.ValueKind == JsonValueKind.True;
            if (!exceeded && page.GetArrayLength() < PageSize)
                return result;
            if (offset + PageSize >= MaximumFeatures)
                throw new InvalidDataException("The BLM selection exceeds the map layer's 8,000-feature limit. Choose a smaller area.");
        }
    }

    private static PlssFeature ParseFeature(JsonElement item, PlssLayer layer)
    {
        var fields = item.GetProperty("attributes");
        var id = ReadText(fields, "OBJECTID") ?? throw new InvalidDataException("A BLM record is missing its object ID.");
        var township = ReadText(fields, "PLSSID") ?? string.Empty;
        var label = layer switch
        {
            PlssLayer.Township => First(ReadText(fields, "TWNSHPLAB"), ReadText(fields, "SRVNAME"), township),
            PlssLayer.Section => First(ReadText(fields, "FRSTDIVLAB"), ReadText(fields, "FRSTDIVNO"), township),
            _ => First(ReadText(fields, "SECDIVLAB"), ReadText(fields, "SURVLAB"),
                string.Join(" ", new[] { ReadText(fields, "QQSEC"), ReadText(fields, "QSEC"), ReadText(fields, "GOVLOT") }
                    .Where(value => !string.IsNullOrWhiteSpace(value))), ReadText(fields, "FRSTDIVLAB"), township)
        };
        var rings = new List<IReadOnlyList<PlssPosition>>();
        if (item.TryGetProperty("geometry", out var geometry) && geometry.ValueKind == JsonValueKind.Object)
            foreach (var sourceRing in geometry.GetProperty("rings").EnumerateArray())
            {
                var ring = sourceRing.EnumerateArray().Select(vertex =>
                    new PlssPosition(vertex[0].GetDouble(), vertex[1].GetDouble())).ToArray();
                if (ring.Length < 4 || ring.Any(position => !ValidPosition(position.Longitude, position.Latitude)))
                    throw new InvalidDataException($"BLM polygon {id} contains an invalid ring.");
                rings.Add(ring);
            }
        return new(id, township, label, ReadText(fields, "STATEABBR"), ReadText(fields, "PRINMER"), rings);
    }

    private async Task<JsonDocument> RequestAsync(string url, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("WYLAS-GNSS-Studio/1.0");
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var document = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
        if (!document.RootElement.TryGetProperty("error", out var error))
            return document;
        var message = ReadText(error, "message") ?? "The map provider could not complete the query.";
        document.Dispose();
        throw new InvalidDataException(message);
    }

    private static bool ValidPosition(double longitude, double latitude) =>
        longitude is >= -180 and <= 180 && latitude is >= -90 and <= 90;
    private static string? ReadText(JsonElement fields, string name) =>
        fields.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.String or JsonValueKind.Number
            ? value.ToString() : null;
    private static string First(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;
}
