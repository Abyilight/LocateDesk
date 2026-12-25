import { useCallback, useEffect, useRef, useState } from "react";
import { LockKeyhole, LockKeyholeOpen, Monitor, MonitorCheck, MonitorOff, PanelTop, RefreshCw,
  Router, Server, Settings2 } from "lucide-react";
import { api, errorText, Presence, SearchField, time, type Device } from "./shared";

type Peer = { address: string; name: string | null; reachable: boolean; neighbor: boolean;
  verifiedBy: "connection" | "neighbor" | "arp" | "icmp" | null };
type Network = {
  gateway: string | null; serverName: string; serverAddress: string | null;
  source: "dns" | "neighbors" | "disabled" | "unavailable"; updatedAt: string; devices: Peer[]; notice: string | null;
};
type State = "online" | "offline";
export type ListedDevice = Device & { displayAddress: string };
type Row = ListedDevice & { state: State; local: boolean; current: boolean; label: string; reason: string };
type Props = {
  devices: Device[]; currentAddress: string; busy: boolean;
  configure: (device: ListedDevice) => void; toggle: (device: ListedDevice) => void;
  toggleAll: (allow: boolean, targets: string[]) => void;
};
const filters = [
  { id: "all", title: "All devices", icon: PanelTop },
  { id: "online", title: "Online devices", icon: MonitorCheck },
  { id: "offline", title: "Offline devices", icon: MonitorOff }
] as const;

const server = "127.0.0.1";

// The server owns one rule per device. Merge discovery labels without creating rules on page load.
function listDevices(devices: Device[], currentAddress: string, network?: Network) {
  const saved = new Map(devices.map(d => [d.address, d]));
  const discovered = new Map(network?.devices.map(p => [p.address, p]));
  const addresses = new Set([server, currentAddress, ...discovered.keys(), ...saved.keys()]);
  const rows: Row[] = [...addresses].map(address => {
    const local = address === server;
    const current = currentAddress === address;
    const d = saved.get(address);
    const peer = discovered.get(address);
    const host = (local ? network?.serverName : peer?.name) ?? d?.hostName ?? "";
    const name = d?.renamed ? d.name : host || d?.name || (local ? "Server" : "Unnamed device");
    const state = local || current || d?.online || peer?.reachable ? "online" : "offline";
    const reason = local ? "Local server" : current ? "Current admin connection" :
      d?.online || peer?.verifiedBy === "connection" ? "Connected to LocateDesk or recently active" :
      peer?.verifiedBy === "arp" ? "Responded to an ARP request" : peer?.verifiedBy === "icmp" ? "Responded to a ping" :
      peer?.reachable ? "Recently reachable according to Windows" : peer ? "No response on the LAN or recent activity" : "No recent connections";
    const label = d?.renamed && host && name !== host ? host : local ? "Local server" :
      peer?.name ? "Gateway DNS" : peer?.neighbor ? "Network neighbor" : "";
    return {
      ...(d ?? { id: "new", address, created: null, seenAt: null, status: "blocked", sites: null,
        online: false, renamed: false, hostName: null, accessVersion: 0 }),
      name, label, local, current, state, reason, displayAddress: local ? network?.serverAddress ?? address : address
    };
  });
  const rank = (r: Row) => r.current ? 0 : r.local ? 1 : r.state === "online" ? 2 : 3;
  return rows.sort((a, b) => rank(a) - rank(b));
}

function DeviceRow({ row: d, actions }: { row: Row; actions: Props }) {
  const allowed = d.status === "active";
  const title = d.name + " " + d.displayAddress;
  return <tr>
    <td><div className="device">{d.local ? <Server/> : <Monitor/>}<div>
      <strong>{d.name}{d.current ? <span>This device</span> : d.status === "pending" && d.created && <span>Pending approval</span>}</strong>
      {d.label && <small>{d.label}</small>}
    </div></div></td>
    <td className="address">{d.displayAddress}</td>
    <td className="presence" title={d.reason}>
      <Presence online={d.state === "online"}/>
      {d.state === "offline" && d.seenAt && <small>{time(d.seenAt)}</small>}</td>
    <td className="permission"><button className="toggle" type="button" role="switch" aria-checked={allowed}
      aria-label={"Allow access " + title} disabled={actions.busy} onClick={() => actions.toggle(d)}/>
      <span>{allowed ? "On" : "Off"}</span></td>
    <td className="configure"><button type="button" className="icon" aria-label={"Settings for " + title}
      disabled={actions.busy} onClick={() => actions.configure(d)}><Settings2/></button></td>
  </tr>;
}

export function NetworkList(props: Props) {
  const [network, setNetwork] = useState<Network>();
  const [filter, setFilter] = useState<"all" | State>("all");
  const [access, setAccess] = useState("all");
  const [q, setQ] = useState("");
  const [refreshing, setRefreshing] = useState(false);
  const [error, setError] = useState("");
  const busy = useRef(false);
  const read = useCallback(async (force = false) => {
    if (busy.current) return;
    busy.current = true; setRefreshing(true);
    try {
      setNetwork(await api<Network>(force ? "admin/network?refresh=true" : "admin/network"));
      setError("");
    } catch (err) { setError(errorText(err)); }
    finally { setRefreshing(false); busy.current = false; }
  }, []);
  useEffect(() => {
    void read();
    const update = () => { if (document.visibilityState === "visible") void read(); };
    const timer = setInterval(update, 15000);
    document.addEventListener("visibilitychange", update);
    return () => { clearInterval(timer); document.removeEventListener("visibilitychange", update); };
  }, [read]);
  // Revocation only needs the saved rules. Discovery expands the scope of Allow all.
  const groups = listDevices(props.devices, props.currentAddress, network);
  const enabled = groups.filter(d => d.status === "active").length;
  function toggleAll(allow: boolean) {
    // Capture the full set before showing confirmation, independent of the current filters.
    const targets = groups.filter(d => (d.status === "active") !== allow)
      .map(d => d.id === "new" ? d.address : d.id);
    props.toggleAll(allow, targets);
  }
  const rows = groups.filter(row => {
    if (filter !== "all" && row.state !== filter) return false;
    if (access === "pending" && (row.status !== "pending" || !row.created)) return false;
    if (access === "allowed" && row.status !== "active") return false;
    if (access === "locked" && row.status === "active") return false;
    return [row.name, row.label, row.displayAddress, row.hostName].join(" ").toLowerCase().includes(q.trim().toLowerCase());
  });
  return <>
    <div className="stats">{filters.map(({ id, title, icon: Icon }) => <button key={id} onClick={() => setFilter(id)}
      className={filter === id ? "focus" : ""} aria-pressed={filter === id}>
      <span className={"stat-icon " + id}><Icon/></span>
      <span>{title}<strong>{groups.filter(r => id === "all" || r.state === id).length}</strong></span>
    </button>)}</div>
    <section className="sheet">
      <div className="sheet-head"><h2>{filter === "all" ? "Device list" : filters.find(f => f.id === filter)?.title} <small>{rows.length}</small></h2>
        <div className="device-filters">
          <select aria-label="Filter by access" value={access} onChange={e => setAccess(e.target.value)}>
            <option value="all">All permissions</option><option value="allowed">Access allowed</option>
            <option value="locked">Access off</option><option value="pending">Pending approval</option>
          </select>
          <SearchField value={q} change={setQ} placeholder="Search by name or IP"/>
        </div>
      </div>
      <div className="gateway">
        <Router/><div>{network?.gateway ? <>Gateway <b>{network.gateway}</b> · LAN devices: <b>{network.devices.length}</b> (excluding server)</> :
          refreshing ? "Loading LAN devices…" : "LAN devices"}
          <small>{error ? "Could not load LAN devices: " + error : !network ? "Showing saved devices while checking the LAN." : network.notice || (network.source === "disabled"
            ? "Discovery is off. Only this server and saved devices are shown." : "Checked every 15 seconds. Devices with no recent activity or response appear offline.")}</small>
        </div>
        <div className="refresh">{network && <small>Updated {time(network.updatedAt).split(" ").pop()}</small>}
          <button type="button" aria-label="Refresh LAN devices" title="Refresh LAN devices" className="icon" disabled={refreshing}
            onClick={() => read(true)}><RefreshCw className={refreshing ? "spin" : ""}/></button></div>
      </div>
      <div className="bulk-access">
        <span>Access on: <strong>{enabled}</strong> / {groups.length}</span>
        <div role="group" aria-label="Access for all devices">
          <button type="button" className="btn light" disabled={props.busy || !network || refreshing || !!error || enabled === groups.length}
            onClick={() => toggleAll(true)}><LockKeyholeOpen/>Allow all</button>
          <button type="button" className="btn light" disabled={props.busy || enabled === 0}
            onClick={() => toggleAll(false)}><LockKeyhole/>Block all</button>
        </div>
      </div>
      <table className="devices"><thead><tr><th>Device name</th><th>IP address</th><th>Status</th><th>Allow access</th><th>Settings</th></tr></thead>
        <tbody>{rows.map(row => <DeviceRow key={row.address} row={row} actions={props}/>)}</tbody>
      </table>
      {!rows.length && <div className="empty"><Monitor/>{refreshing ? "Loading devices…" : "No matching devices"}</div>}
    </section>
  </>;
}
