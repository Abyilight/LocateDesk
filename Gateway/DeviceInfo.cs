using System.Net;

namespace LocateDesk;

// Server-observed network identity. A DNS label is only for display.
public sealed record DevicePeer(string Address, string? Mac = null, string? HostName = null)
{
    public static readonly DevicePeer Server = new("127.0.0.1", null, Environment.MachineName);
    public bool Matches(Device d) => d.Address == Address && (d.Mac == null || d.Mac == Mac);
}

internal static class DeviceInfo
{
    // One-time upgrade from browser records. Never union different shortcut permissions.
    public static IEnumerable<Device> Merge(IEnumerable<Device> legacy, HashSet<IPAddress> local)
    {
        string Address(Device d)
        {
            if (!IPAddress.TryParse(d.Address, out var ip)) return d.Address;
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            return IPAddress.IsLoopback(ip) || local.Contains(ip) ? DevicePeer.Server.Address : ip.ToString();
        }
        foreach (var group in legacy.GroupBy(Address))
        {
            var rows = group.OrderByDescending(d => d.SeenAt ?? d.Created).ToArray();
            var status = rows.Any(d => d.Status == "blocked") ? "blocked" :
                rows.Any(d => d.Status == "active") ? "active" : "pending";
            var name = rows.FirstOrDefault(d => d.Name.Length > 0 &&
                !(LegacyKey(d.Id) && d.Name == "裝置 " + d.Id[..4]))?.Name ?? "";
            string[]? sites = null;
            foreach (var row in rows)
                if (row.Sites != null) sites = sites == null ? row.Sites : sites.Intersect(row.Sites).ToArray();
            yield return new(DeskState.RandomId(16), name, group.Key, rows.Min(d => d.Created), status, sites,
                rows[0].SeenAt ?? rows[0].Created, group.Key == DevicePeer.Server.Address ? Environment.MachineName : rows[0].HostName);
        }
    }

    public static bool LegacyKey(string value) => value.Length == 9 && value[4] == '-' &&
        value.AsSpan(0, 4).IndexOfAnyExcept("0123456789ABCDEF") < 0 &&
        value.AsSpan(5).IndexOfAnyExcept("0123456789ABCDEF") < 0;
}

/// <summary>Only the requesting device's label, access status and permitted sites are sent to the portal.</summary>
public sealed record ClientDevice(string Name, string Status, SiteSummary[] Sites);

/// <summary>Visible site metadata without credentials. Only the admin dashboard includes device rules.</summary>
public sealed record SiteSummary(string Id, string Name, string Url, bool Enabled, bool Demo, bool Shared,
    string? TestLoginCode = null, string? BrowserStatus = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string[]? DeviceIds = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    BrowserSettings? Settings = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    long? AccessVersion = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    long? SharingVersion = null);

/// <summary>One row of the administrator's equipment list. The key is for management requests only.</summary>
public sealed record DeviceRow(string Id, string Name, string Address, DateTimeOffset? Created, DateTimeOffset? SeenAt,
    bool Online, string Status, string[]? Sites, bool Renamed, string? HostName, long AccessVersion);

/// <summary>Live status and configuration visible to the signed-in administrator.</summary>
public sealed record Dashboard(DeviceRow[] Devices, SiteSummary[] Sites, Audit[] History, string? Lan, string CurrentAddress);
