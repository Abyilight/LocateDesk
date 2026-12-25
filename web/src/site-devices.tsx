import { useEffect, useRef, useState } from "react";
import { Check, ChevronRight, Monitor, X } from "lucide-react";
import { SearchField, shortcutUrl, siteAddress, type Device, type Site } from "./shared";

function restriction(device: Device, site: Site) {
  if (device.status !== "active") return device.status === "pending" ? "Pending approval" : "Blocked";
  return device.sites && !device.sites.includes(site.id) ? "Not assigned in Devices" : "";
}

export function SiteAudience({ site, devices, edit, busy }: {
  site: Site; devices: Device[]; edit: () => void; busy: boolean;
}) {
  const active = devices.filter(d => !restriction(d, site) && (!site.deviceIds || site.deviceIds.includes(d.id))).length;
  const count = active === 1 ? "1 device" : active + " devices";
  return <button className="audience" type="button" aria-label={"Manage devices for " + site.name}
    title={site.deviceIds ? "Only selected devices" : "All eligible devices"} disabled={busy} onClick={edit}>
    <Monitor/>{site.deviceIds ? "Selected · " : ""}{count}<ChevronRight/>
  </button>;
}

export function SiteDevices({ site, devices, error, busy, change, close }: {
  site: Site; devices: Device[]; error: string; busy: boolean;
  change: (path: string, body: object) => Promise<void>; close: () => void;
}) {
  const dialog = useRef<HTMLDialogElement>(null);
  useEffect(() => { dialog.current?.showModal(); }, []);
  const [all, setAll] = useState(!site.deviceIds);
  const [selected, setSelected] = useState(() => new Set(site.deviceIds));
  const [filter, setFilter] = useState("");
  const eligible = devices.filter(d => !restriction(d, site));
  const count = eligible.filter(d => all || selected.has(d.id)).length;
  const query = filter.trim().toLowerCase();
  const rows = devices.filter(d => (d.name + " " + d.address).toLowerCase().includes(query))
    .sort((a,b) => Number(!!restriction(a, site)) - Number(!!restriction(b, site)));
  function setDevice(id: string, checked: boolean) {
    const next = new Set(all ? eligible.map(d => d.id) : selected);
    if (checked) next.add(id); else next.delete(id);
    setSelected(next); setAll(false);
  }
  return <dialog ref={dialog} onCancel={close} aria-labelledby="access-title" className="site-devices">
    <form onSubmit={e => {
      e.preventDefault();
      void change("sites/" + site.id, { action: all ? "inherit-devices" : "limit-devices",
        deviceIds: all ? undefined : [...selected], accessVersion: site.accessVersion });
    }}>
      <div className="row"><h2 id="access-title">Website access</h2>
        <button className="icon" type="button" onClick={close} aria-label="Close"><X/></button>
      </div>
      <div className="access-site"><strong>{site.name}</strong><small>{siteAddress(shortcutUrl(site))}</small></div>
      <label className="tick"><input type="checkbox" checked={all} onChange={e => setAll(e.target.checked)}/>
        All eligible devices, including future approvals</label>
      <div className="row"><strong>{count} of {eligible.length} eligible</strong>
        {!all && <button type="button" className="link" onClick={() => setSelected(new Set())}>Clear selection</button>}
      </div>
      {(devices.length > 6 || filter) && <SearchField value={filter} change={setFilter} placeholder="Find a device"/>}
      <div className="checks">
        {rows.map(d => {
          const reason = restriction(d, site);
          const checked = all ? !reason : selected.has(d.id);
          return <label key={d.id} className="tick">
            <input type="checkbox" checked={checked} disabled={!!reason && !checked}
              onChange={e => setDevice(d.id, e.target.checked)}/>
            <span>{d.name}<small>{d.address === "127.0.0.1" ? "Local server" : d.address}</small></span>
            {reason && <small>{reason}</small>}
          </label>;
        })}
        {!rows.length && <p>{filter ? "No matching devices" : "Approve devices in Devices first."}</p>}
      </div>
      <p>{!all && !selected.size ? "No devices selected. This shortcut will be private." :
        "Only devices approved and assigned in Devices can use this shortcut."} Removing access closes only this website’s tabs through LocateDesk.</p>
      {error && <div role="alert" className="error">{error}</div>}
      <div className="actions">
        <button type="button" onClick={close} className="btn">Cancel</button>
        <button disabled={busy} type="submit" className="btn primary"><Check/>Save</button>
      </div>
    </form>
  </dialog>;
}
