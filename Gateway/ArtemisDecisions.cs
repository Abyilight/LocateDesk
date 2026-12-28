using System.Globalization;
using System.Text.Json;
using Microsoft.Playwright;

namespace LocateDesk;

// The public Pay for Short client quotes with POST, cancels with POST /cancel,
// restarts with DELETE and sends the user's final choices with PUT. Inspect
// just the IDs, choices, offer deadlines and receipts; never rebuild a request.
internal static class ArtemisDecisions
{
    internal static bool Endpoint(string address) => IsPath(address, "/pay-for-short");

    internal static bool CancelEndpoint(string address) => IsPath(address, "/pay-for-short/cancel");

    private static bool IsPath(string address, string path) =>
        Uri.TryCreate(address, UriKind.Absolute, out var url) && ArtemisSite.Matches(url) &&
        url.AbsolutePath.TrimEnd('/') == path;

    private static readonly JsonDocumentOptions StrictJson = new() { AllowDuplicateProperties = false };

    internal static Dictionary<string, string>? Choices(byte[]? body)
    {
        if (body is not { Length: > 0 and <= 65536 }) return null;
        try
        {
            using var json = JsonDocument.Parse(body, StrictJson);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 1 ||
                !root.TryGetProperty("decisions", out var decisions) ||
                decisions.ValueKind != JsonValueKind.Object) return null;
            var choices = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in decisions.EnumerateObject())
            {
                if (pair.Name.Length is 0 or > 128 || pair.Value.ValueKind != JsonValueKind.String) return null;
                var choice = pair.Value.GetString();
                if (choice is not ("accept" or "reject") || !choices.TryAdd(pair.Name, choice)) return null;
            }
            return choices.Count == 0 ? null : choices;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; }
    }

    internal sealed record Item(string Status, DateTimeOffset? Expires);

    internal static async Task<Dictionary<string, Item>?> Items(IResponse response)
    {
        if (response.Status != 200 || !Endpoint(response.Url) ||
            !response.Headers.TryGetValue("content-type", out var mime) ||
            !mime.Split(';', 2)[0].Trim().Equals("application/json", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            var bytes = await response.BodyAsync();
            if (bytes.Length > 2 * 1024 * 1024) return null;
            using var json = JsonDocument.Parse(bytes, StrictJson);
            if (!json.RootElement.TryGetProperty("props", out var props) ||
                !props.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return null;
            if (props.TryGetProperty("errors", out var errors) && errors.ValueKind != JsonValueKind.Null &&
                !(errors.ValueKind == JsonValueKind.Object && !errors.EnumerateObject().Any()) &&
                !(errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() == 0)) return null;
            var result = new Dictionary<string, Item>(StringComparer.Ordinal);
            foreach (var row in items.EnumerateArray())
            {
                if (row.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null ||
                    !row.TryGetProperty("pay_for_short", out var item) || item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("pay_for_short_id", out var id) ||
                    id.ValueKind is not (JsonValueKind.String or JsonValueKind.Number) ||
                    !item.TryGetProperty("status", out var status) || status.GetString() is not { } value) continue;
                DateTimeOffset? expires = null;
                if (value == "offered" && item.TryGetProperty("offer_expires_at", out var date) &&
                    date.ValueKind != JsonValueKind.Null)
                {
                    if (date.ValueKind != JsonValueKind.String || !DateTimeOffset.TryParse(date.GetString(),
                        CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var deadline)) return null;
                    expires = deadline;
                }
                if (!result.TryAdd(id.ToString(), new(value, expires))) return null;
            }
            return result;
        }
        catch (Exception ex) when (ex is PlaywrightException or JsonException or InvalidOperationException) { return null; }
    }

    internal static bool Confirmed(Dictionary<string, string> choices, Dictionary<string, Item>? items) =>
        items != null && choices.All(pair => items.TryGetValue(pair.Key, out var item) &&
            item.Status == (pair.Value == "accept" ? "accepted" : "rejected"));
}
