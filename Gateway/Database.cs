using System.Net.NetworkInformation;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LocateDesk;

public sealed record Device(string Id, string Name, string Address, DateTimeOffset? Created,
    string Status, string[]? Sites, DateTimeOffset? SeenAt = null, string? HostName = null, string? Mac = null,
    long AccessVersion = 0)
{
    public string DisplayName() => Name != "" ? Name : HostName ?? "Unnamed device";
}

// Only these non-secret compatibility settings survive a browser restart.
public sealed record BrowserSettings(bool TabMode = false, string[]? Domains = null, string? StartUrl = null);

public sealed record Site(string Id, string Name, string Url, bool Enabled, string? SealedToken,
    string Adapter = "proxy", string? TestLoginCode = null, string[]? DeviceIds = null, BrowserSettings? Settings = null,
    long AccessVersion = 0, long SharingVersion = 0)
{
    public bool Demo => Id is "pulse" or "board";
    public bool Shared => Demo || SealedToken is not null || Browser;
    internal bool Browser => Adapter == BrowserAdapter.KindName;
    // Do not run the viewer on an origin that has hosted upstream JavaScript.
    internal string OriginId => Browser ? "view-" + Id : Id;
    // Existing login-test shortcuts were stored with the default proxy adapter.
    internal string Handler => Url == TestSite.Url ? TestSite.AdapterName : Adapter;
    // Not an administrator entry. Only the gateway can mint this type of origin.
    internal bool OnDemand => Id.StartsWith("web-", StringComparison.Ordinal);
    // Null inherits device assignments (including future approvals). An empty
    // selection is intentionally private. Never match a reused IP or label.
    internal bool Includes(string deviceId) => DeviceIds == null || DeviceIds.Contains(deviceId);
}

public sealed record Audit(DateTimeOffset At, string Action, string Subject, string Address)
{
    internal static string DeviceCount(int count) => count == 1 ? "1 device" : $"{count} devices";

    // Old builds stored translated labels, not action codes. Keep the audit trail
    // intact and translate only known system text when displaying those events.
    internal Audit ForDisplay(IEnumerable<Device> devices)
    {
        var label = Action switch
        {
            "申請授權" => "Device connected",
            "更新裝置" => "Device updated",
            "移除裝置" => "Device removed",
            "建立管理員" => "Admin account created",
            "管理員登入" => "Admin signed in",
            "更新密碼" => "Password changed",
            "新設備連線" => "Device connected",
            "設備變更，等待授權" => "Device changed, approval required",
            "開啟授權" => "Access allowed",
            "關閉授權" => "Access blocked",
            "更新設備" => "Device updated",
            "移除設備" => "Device removed",
            "全部開啟存取" => "Access allowed for all",
            "全部關閉存取" => "Access blocked for all",
            "新增網站" => "Website added",
            "啟用網站" => "Website enabled",
            "停用網站" => "Website disabled",
            "更新網站" => "Website updated",
            "更新網站授權" => "Website access updated",
            "移除網站" => "Website removed",
            _ => null
        };
        if (label == null) return this;

        var subject = Subject;
        if (Action is "全部開啟存取" or "全部關閉存取")
        {
            if (int.TryParse(Subject.Split(' ')[0], out int count)) subject = DeviceCount(count);
        }
        else if (Action is "申請授權" or "開啟授權" or "關閉授權" or "更新裝置" or "移除裝置"
            or "新設備連線" or "設備變更，等待授權" or "更新設備" or "移除設備")
        {
            var key = Subject.Split(" · ")[^1];
            if (DeviceInfo.LegacyKey(key))
                subject = devices.FirstOrDefault(d => d.Id == key)?.DisplayName() ?? "Removed device";
            else if (Subject == "未命名設備" || Subject.StartsWith("未命名設備 · ", StringComparison.Ordinal))
                subject = "Unnamed device" + Subject["未命名設備".Length..];
        }
        else if (Action is "啟用網站" or "停用網站" or "更新網站")
        {
            subject = Subject switch { "即時訊號台" => "Signal monitor", "團隊留言板" => "Team board", _ => Subject };
        }
        return this with { Action = label, Subject = subject };
    }
}

// Small control-plane records only. The forwarding path never reads or writes SQLite.
public sealed class Database : IDisposable
{
    private readonly SqliteConnection _connection;
    public Database(Hosting options)
    {
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(options.DataDirectory, "desk.db"),
            Pooling = false
        }.ToString());
        _connection.Open();
        using var command = _connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS records (kind TEXT, id TEXT, data TEXT NOT NULL, PRIMARY KEY (kind, id));
            CREATE TABLE IF NOT EXISTS audit (id INTEGER PRIMARY KEY, data TEXT NOT NULL);
            """;
        command.ExecuteNonQuery();
    }

    public Dictionary<string,T> Load<T>(string kind)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT id,data FROM records WHERE kind=$kind";
        command.Parameters.AddWithValue("$kind", kind);
        using var rows = command.ExecuteReader();
        var result = new Dictionary<string,T>();
        while (rows.Read()) result.Add(rows.GetString(0), JsonSerializer.Deserialize<T>(rows.GetString(1))!);
        return result;
    }

    public List<Audit> History()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT data FROM audit ORDER BY id DESC LIMIT 100";
        using var rows = command.ExecuteReader();
        var result = new List<Audit>();
        while (rows.Read()) result.Add(JsonSerializer.Deserialize<Audit>(rows.GetString(0))!);
        return result;
    }

    public Dictionary<string,Device> LoadDevices()
    {
        // Retain the old records for rollback, but never import them twice, even after a removal.
        if (!Load<string>("settings").ContainsKey("machinePolicies"))
        {
            var legacy = Load<Device>("device");
            using var txn = _connection.BeginTransaction();
            if (legacy.Count != 0)
            {
                var local = NetworkInterface.GetAllNetworkInterfaces()
                    .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address).ToHashSet();
                foreach (var d in DeviceInfo.Merge(legacy.Values, local))
                    SetRecord(txn, "machine", d.Address, d);
            }
            SetRecord(txn, "settings", "machinePolicies", "1");
            txn.Commit();
        }
        return Load<Device>("machine");
    }

    // Seed the offline diagnostic once, including on upgrade. Record the
    // decision with the shortcut so a later removal survives every restart.
    internal Dictionary<string, Site> LoadSites()
    {
        var sites = Load<Site>("site");
        if (Load<string>("settings").ContainsKey("testSiteInstalled")) return sites;
        using var txn = _connection.BeginTransaction();
        if (sites.Values.All(s => s.Url != TestSite.Url) && sites.Values.Count(s => !s.Demo) < 100)
        {
            var site = new Site("s-" + DeskState.RandomId(6), "Test site", TestSite.Url, true, null);
            sites.Add(site.Id, site);
            SetRecord(txn, "site", site.Id, site);
        }
        SetRecord(txn, "settings", "testSiteInstalled", "1");
        txn.Commit();
        return sites;
    }

    public void Write(string kind, string id, object? value, Audit? audit)
    {
        using var txn = _connection.BeginTransaction();
        SetRecord(txn, kind, id, value);
        if (audit != null) AddAudit(txn, audit);
        txn.Commit();
    }

    public void WriteDevices(IEnumerable<Device> devices, Audit audit)
    {
        using var txn = _connection.BeginTransaction();
        foreach (var d in devices) SetRecord(txn, "machine", d.Address, d);
        AddAudit(txn, audit);
        txn.Commit();
    }

    private void AddAudit(SqliteTransaction txn, Audit audit)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = txn;
        command.CommandText = """
            INSERT INTO audit(data) VALUES($event);
            DELETE FROM audit WHERE id <= (SELECT MAX(id) FROM audit) - 2000;
            """;
        command.Parameters.AddWithValue("$event", JsonSerializer.Serialize(audit));
        command.ExecuteNonQuery();
    }

    private void SetRecord(SqliteTransaction txn, string kind, string id, object? value)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = txn;
        command.CommandText = value is null ? "DELETE FROM records WHERE kind=$kind AND id=$id" :
            "INSERT OR REPLACE INTO records(kind,id,data) VALUES ($kind,$id,$json)";
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$id", id);
        if (value != null) command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(value));
        command.ExecuteNonQuery();
    }

    public void Dispose() => _connection.Dispose();
}
