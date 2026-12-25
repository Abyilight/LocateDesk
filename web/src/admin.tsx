import { useEffect, useRef, useState, type FormEvent } from "react";
import { Activity, ArrowUpRight, Check, ChevronRight, CircleAlert, Globe, History, KeyRound, Link2, LogOut, Monitor,
  Pencil, Plus, Server, ShieldCheck, Trash2, Users, X } from "lucide-react";
import { api, Brand, Connection, CopyButton, errorText, testSiteUrl, OpenPortal, SearchField, shortcutUrl, siteAddress, SiteIcon, ThemeButton, time,
  type Dashboard, type Reload, type Site } from "./shared";
import { NetworkList, type ListedDevice } from "./network";
import { BrowserView } from "./browser-view";
import { SiteAudience, SiteDevices } from "./site-devices";

type Panel = "devices" | "sites" | "history";
type Editor = { kind: "device"; device: ListedDevice } | { kind: "site"; site?: Site } | { kind: "password" } |
  { kind: "audience"; site: Site } |
  { kind: "bulk"; allow: boolean; targets: string[] } |
  { kind: "confirm"; title: string; detail: string; path: string; action: string };
type Change = (path: string, body: object) => Promise<void>;
const sections = [
  { id: "devices", title: "Devices", icon: Monitor },
  { id: "sites", title: "Websites", icon: Globe },
  { id: "history", title: "Activity log", icon: History }
] as const;
type Props = { data: Dashboard; local: boolean; online: boolean; reload: Reload };

function deviceCount(count: number) {
  return count === 1 ? "1 device" : count + " devices";
}

function SiteModes({ settings }: Pick<Site, "settings">) {
  const extra = settings?.domains?.length ?? 0;
  const modes = [settings?.tabMode && "Tab mode", settings?.startUrl && "Custom start",
    extra > 0 && (extra === 1 ? "1 extra domain" : extra + " extra domains")].filter(Boolean);
  return modes.length ? <small className="site-modes" title={settings?.domains?.join(", ")}>{modes.join(" · ")}</small> : null;
}

export function AdminConsole({ data, local, online, reload }: Props) {
  const [panel, setPanel] = useState<Panel>("devices");
  const [editor, edit] = useState<Editor>();
  const [preview, setPreview] = useState<Site>();
  const [siteQuery, setSiteQuery] = useState("");
  const [failure, setFailure] = useState<{ message: string; owner: Editor | undefined }>();
  const error = !editor || failure?.owner === editor ? failure?.message ?? "" : "";
  const setError = (message: string) => setFailure(message ? { message, owner: editor } : undefined);
  const [notice, setNotice] = useState("");
  const [busy, setBusy] = useState(false);
  const { devices, history } = data;
  const sites = data.sites.filter(site => !site.demo);
  const visibleSites = sites.filter(site => [site.name, site.url, ...(site.settings?.domains ?? [])]
    .join(" ").toLowerCase().includes(siteQuery.trim().toLowerCase()))
    .map(site => ({ site, url: shortcutUrl(site) }));
  const addTest = !sites.some(s => s.url === testSiteUrl) &&
    <button className="btn light" disabled={busy} onClick={() => change("sites/new", {
      action: "create", name: "Test site", url: testSiteUrl
    })}><Activity/>Add test site</button>;
  const pending = devices.filter(d => d.status === "pending" && d.created).length;
  const change: Change = async (path, body) => {
    if (busy) return;
    // The user may dismiss this editor and start another while the request is in flight.
    const closeOwner = () => edit(current => current === editor ? undefined : current);
    setBusy(true); setError(""); setNotice("");
    try {
      await api("admin/" + path, body); closeOwner();
      if (path === "sites/new") setSiteQuery("");
      if (editor?.kind === "audience") setNotice("Device access updated for “" + editor.site.name + "”.");
      if (path === "password") setNotice("Admin password updated. All other admin sessions have been signed out.");
      if (editor?.kind === "bulk") setNotice(`Access ${editor.allow ? "enabled" : "disabled"} for ${deviceCount(editor.targets.length)}.`);
    }
    catch (e) {
      if (editor?.kind === "bulk") closeOwner();
      setError(errorText(e));
    }
    finally { await reload(); setBusy(false); }
  };
  function confirmStop(path: string, action: string, title: string, detail: string) {
    setError(""); edit({ kind: "confirm", title, detail, path, action });
  }
  const switchDevice = (d: ListedDevice) => change("devices/" + d.id, {
    action: d.status === "active" ? "deny" : "allow", address: d.address
  });
  return <div className="console">
    <aside>
      <Brand/>
      <nav>{sections.map(({ id, title, icon: Icon }) => <button key={id} className={id === panel ? "selected" : ""}
        onClick={() => { setPanel(id); setError(""); setNotice(""); }}><Icon/>{title}
        {id === "devices" && pending > 0 && <b>{pending}</b>}</button>)}</nav>
      <div className="profile"><div className="avatar"><ShieldCheck/></div>
        <div>Administrator<small>admin</small></div>
        <button className="icon" title="Sign out" aria-label="Sign out" disabled={busy} onClick={() => change("logout", {})}><LogOut/></button>
      </div>
    </aside>
    <div className="body">
      <div className="bar"><span>Admin console<ChevronRight/>{sections.find(s => s.id === panel)?.title}</span><nav><Connection online={online}/><ThemeButton/><OpenPortal/></nav></div>
      <main>
        <div className="page-head"><div><h1>{sections.find(s => s.id === panel)?.title}</h1>
          {panel === "devices" ? <div className="server"><Server/>{data.lan ? <>
            <span>LAN portal</span><a href={data.lan} target="_blank" rel="noopener noreferrer">{data.lan}</a>
            <CopyButton value={data.lan} label="Copy LAN URL"/>
          </> : "Local only"}</div> :
            <p>{panel === "sites" ? "Enabled websites appear below the address bar on authorized devices." : "The 100 most recent admin and access events."}</p>}</div>
          {panel === "sites" && <button className="btn primary" onClick={() => { setError(""); edit({ kind: "site" }); }}><Plus/>Add website</button>}
          {panel === "devices" && <button className="btn password-link" type="button"
            onClick={() => { setError(""); setNotice(""); edit({ kind: "password" }); }}><KeyRound/>Change password</button>}
        </div>
        {error && !editor && <div className="error" role="alert">{error}</div>}
        {notice && <div className="notice" role="status"><Check/>{notice}</div>}
        {panel === "devices" && <NetworkList devices={devices} currentAddress={data.currentAddress} busy={busy} toggle={switchDevice}
          toggleAll={(allow, targets) => { setError(""); setNotice(""); edit({ kind: "bulk", allow, targets }); }}
          configure={device => { setError(""); edit({ kind: "device", device }); }}/>}
        {panel === "sites" && <>
          {(sites.length > 3 || siteQuery) && <div className="site-filter">
            <SearchField value={siteQuery} change={setSiteQuery} placeholder="Find a website or domain"/>
            <small>{visibleSites.length} of {sites.length} websites</small>
          </div>}
          {!!sites.length && !visibleSites.length && <p className="empty sheet">No matching websites</p>}
          <div className="site-grid">{visibleSites.map(({ site: s, url }) => <article className="tile" key={s.id}>
            <div className="row"><SiteIcon name={s.name}/>
              <SiteAudience site={s} devices={devices} busy={busy} edit={() => { setError(""); setNotice(""); edit({ kind: "audience", site: s }); }}/>
              <button className="toggle" role="switch" aria-label={"Enable " + s.name} aria-checked={s.enabled} disabled={busy || (!url && !s.enabled)} onClick={() => s.enabled ?
                confirmStop("sites/" + s.id, "disable", "Disable “" + s.name + "”?", s.url === testSiteUrl
                  ? "This signs out the test account and disconnects the shortcut on all devices."
                  : "This disconnects sessions using the shortcut. Users can still enter the original URL.") :
                change("sites/" + s.id, { action: "enable" })}/></div>
            <h2>{s.name}</h2>
            {s.url === testSiteUrl && !s.shared ? <>
              <p>Shared login, latency and download speed.</p>
              <div className="test-state" role="status">
                <strong className={s.testLoginCode ? "sync" : "sync lost"}><i/>{s.testLoginCode ? "Signed in" : "Signed out"}</strong>
                {s.testLoginCode && <span>demo · <code>{s.testLoginCode}</code></span>}
              </div>
            </> : <>
              <p>{siteAddress(url)}</p>
              {s.enabled && s.browserStatus && <strong className={s.browserStatus === "active" ? "sync sharing" : "sync sharing lost"}>
                <i/>{s.browserStatus === "active" ? "Shared access on" : "Server sign-in needed"}</strong>}
              {s.browserStatus && s.settings && <SiteModes settings={s.settings}/>}
              {url && s.enabled && !s.shared && <small className="independent">Native · Separate sign-ins in each browser</small>}
            </>}
            <div className="tile-bottom">
              {!url ? <span>Remove and add again</span> : s.url === testSiteUrl && !s.shared ? s.enabled ? <>
                <button className={s.testLoginCode ? "btn light" : "btn light primary"} disabled={busy}
                  onClick={() => change("sites/" + s.id, { action: s.testLoginCode ? "test-logout" : "test-login" })}>
                  {s.testLoginCode ? "Sign out demo" : "Sign in as demo"}
                </button>
                <a className="btn light" href={"/launch/" + s.id} target="_blank" rel="noopener">Open test<ArrowUpRight/></a>
              </> : <span>Shortcut disabled</span> : !s.enabled ? <span>Shortcut disabled</span> :
                s.shared && !s.browserStatus ? <span>Service token</span> : local ? <>
                  <button className="btn light" disabled={busy} onClick={() => { setNotice(""); setError(""); setPreview(s); }}>
                    {s.browserStatus ? "Sign in again" : <><Users/>Shared access</>}
                  </button>
                  {s.browserStatus && <button className="btn light" disabled={busy}
                    onClick={() => confirmStop("sites/" + s.id, "stop-sharing", "Turn off shared access?",
                      "This clears the server browser and closes shared tabs. Each device will use its own login instead.")}>Turn off</button>}
                </> : <span>{s.browserStatus ? "Shared access" : "Standard"} · Manage on server</span>}
              <button className="icon" aria-label={"Edit " + s.name} onClick={() => { setError(""); edit({ kind: "site", site: s }); }}><Pencil/></button>
            </div>
          </article>)}</div>
          {!sites.length ? <div className="empty sheet"><Globe/>No websites yet{addTest}</div> :
            <div className="site-options"><p className="hint"><Link2/>Select the device count on a card to limit access to that website only.</p>{addTest}</div>}
        </>}
        {panel === "history" && <section className="sheet scroll"><table>
          <thead><tr><th>Time</th><th>Action</th><th>Target</th><th>Source IP</th></tr></thead>
          <tbody>{history.map((item,i) => <tr key={i}><td>{time(item.at)}</td><td>{item.action}</td><td>{item.subject}</td><td>{item.address}</td></tr>)}</tbody>
        </table></section>}
      </main>
    </div>
    {editor?.kind === "audience" ?
      <SiteDevices site={editor.site} {...{ devices, error, busy, change }} close={() => { setError(""); edit(undefined); }}/> :
      editor && <EditorDialog {...{ editor, sites, change, local, error, busy, confirmStop }} close={() => { setError(""); edit(undefined); }}/>}
    {preview && <BrowserView preview={{ site: preview, close: shared => {
      setPreview(undefined);
      if (shared) setNotice("Shared access is on for “" + preview.name + "”. Approved devices can open the shortcut now.");
      void reload();
    } }}/>}
  </div>;
}

function EditorDialog({ editor, sites, local, error, busy, change, close, confirmStop }: {
  editor: Editor; sites: Site[]; local: boolean; error: string; busy: boolean;
  change: Change; close: () => void; confirmStop: (path: string, action: string, title: string, detail: string) => void;
}) {
  const dialog = useRef<HTMLDialogElement>(null);
  useEffect(() => { dialog.current?.showModal(); }, []);
  const d = editor.kind === "device" ? editor.device : undefined;
  const s = editor.kind === "site" ? editor.site : undefined;
  const [all, setAll] = useState(d?.sites == null);
  const [token, setToken] = useState(false);
  const [share, setShare] = useState(s?.shared ?? false);
  const [passwordError, setPasswordError] = useState("");
  function save(e: FormEvent<HTMLFormElement>) {
    e.preventDefault();
    const fields = new FormData(e.currentTarget);
    const name = fields.get("name");
    if (editor.kind === "password") {
      const newPassword = fields.get("newPassword");
      if (newPassword !== fields.get("confirm")) { setPasswordError("New passwords do not match."); return; }
      setPasswordError("");
      return change("password", { currentPassword: fields.get("currentPassword"), newPassword });
    }
    if (editor.kind === "confirm") return change(editor.path, { action: editor.action });
    if (editor.kind === "bulk") return change("devices/all", {
      action: editor.allow ? "allow" : "deny", targets: editor.targets
    });
    if (d) {
      const path = "devices/" + d.id;
      const selected = fields.getAll("site");
      const unchanged = all ? d.sites === null : d.sites !== null &&
        sites.every(site => selected.includes(site.id) === d.sites?.includes(site.id));
      if (d.id !== "new" && unchanged)
        return name === d.name ? close() : change(path, { action: "rename", name });
      return change(path, { action: "edit", address: d.address, accessVersion: d.accessVersion,
        name: d.id === "new" || name !== d.name ? name : undefined, sites: all ? null : selected });
    }
    const bearer = share ? fields.get("bearer") : null;
    if (!s) return change("sites/new", { action: "create", name, url: fields.get("url"), bearer });
    return change("sites/" + s.id, token ? { action: "token", bearer } : { action: "edit", name });
  }
  const warning = editor.kind === "confirm";
  const bulk = editor.kind === "bulk" ? editor : null;
  const verb = bulk?.allow ? "Allow" : "Block";
  return <dialog ref={dialog} onCancel={close} aria-labelledby="dialog-title">
    <form onSubmit={save} className="stack">
      <div className="row"><h2 id="dialog-title">{bulk ? `${verb} access for all devices?` : warning ? editor.title : editor.kind === "password" ? "Change admin password" : d ? "Device settings" : token ? "Service token" : s ? "Website settings" : "Add website"}</h2>
        <button className="icon" type="button" onClick={close} aria-label="Close"><X/></button>
      </div>
      {bulk ? <>
        <p>This will {verb.toLowerCase()} access for <strong>{deviceCount(bulk.targets.length)}</strong>, including devices hidden by filters or search.</p>
        <p>{bulk.allow ? "This includes offline devices and those that have not connected yet. New devices will still need approval." :
          "All website connections through the server will close immediately. The admin console will stay available."}</p>
      </> : warning ? <p>{editor.detail}</p> : editor.kind === "password" ? <>
        <input type="hidden" autoComplete="username" value="admin"/>
        <label>Current password<input type="password" name="currentPassword" autoComplete="current-password" minLength={6} maxLength={128} required/></label>
        <label>New password<input type="password" name="newPassword" autoComplete="new-password" minLength={6} maxLength={128} placeholder="At least 6 characters" required/></label>
        <label>Confirm new password<input type="password" name="confirm" autoComplete="new-password" minLength={6} maxLength={128} required/></label>
        <p>Saving will sign out all other admin sessions.</p>
      </> : <>
        {!token && <label>{d ? "Device name" : "Website name"}<input name="name" maxLength={48} defaultValue={d?.name ?? s?.name} required placeholder={d ? "" : "Enter a display name"}/></label>}
        {d ? <>
          <div className="meta"><p>IP address: {d.displayAddress}</p>
            {d.created ? <p>First connected: {time(d.created)}</p> : <p>This device has not connected yet. You can set permissions in advance.</p>}
            {d.seenAt && <p>Last active: {time(d.seenAt)}</p>}</div>
          <label className="tick"><input type="checkbox" checked={all} onChange={e => setAll(e.target.checked)}/>Allow all shortcuts and shared access, including future websites</label>
          {!all && <div className="checks">{!sites.length && <p>No websites yet</p>}{sites.map(site => <label key={site.id} className="tick">
            <input type="checkbox" name="site" value={site.id} defaultChecked={d.sites?.includes(site.id)}/>
            <span>{site.name}{site.deviceIds && !site.deviceIds.includes(d.id) && <small>Restricted on the website card</small>}</span>
          </label>)}</div>}
          <p>Website cards can further limit these assignments. They do not restrict manually entered URLs.</p>
          {d.status !== "active" && <p>After saving, turn on Allow access in the device list.</p>}
        </> : s?.url === testSiteUrl && !s.shared ?
          <p>Network tests run between this server and each approved device, even when signed out. Control the shared demo login on the website card. Disabling the shortcut also signs it out.</p> : <>
          {!token && <label>Website URL<input type="url" name="url" defaultValue={s?.url} required readOnly={!!s} placeholder="https://example.com/"/></label>}
          {!s && <p>Use a public HTTPS URL without a query string or fragment. To share a login, choose Shared access on the website card after adding it.</p>}
          {local && token && <>
            <label className="tick"><input type="checkbox" checked={share} onChange={e => setShare(e.target.checked)}/>Use a shared service token</label>
            {share && <label>Service token from the provider<input name="bearer" type="password" autoComplete="off" required placeholder="Omit the Bearer prefix"/></label>}
            {share && <p>Use only tokens approved for sharing, never personal credentials. Authorized devices get all permissions granted by this token.</p>}
            {token && <div className="hint"><CircleAlert/>Saving will disconnect existing sessions for this site.</div>}
          </>}
          {s && shortcutUrl(s) && !token && !s.browserStatus && (local ? <button type="button" className="btn" onClick={() => setToken(true)}>Advanced: service token</button> :
            <p>Manage shared access on the server itself.</p>)}
        </>}
      </>}
      {(passwordError || error) && <div role="alert" className="error">{passwordError || error}</div>}
      <div className="actions">
        {!warning && !token && ((d && d.id !== "new") || s) && <button type="button" className="icon danger" title="Remove" aria-label="Remove"
          onClick={() => confirmStop(d ? "devices/" + d.id : "sites/" + s?.id, "remove", "Remove “" + (d?.name ?? s?.name) + "”?",
            d ? "This clears the device settings and disconnects its sessions. If the device is still visible on the LAN, it will stay on the list with access turned off." : "This removes the shortcut and its shared access from all devices.")}><Trash2/></button>}
        <button type="button" onClick={close} className="btn">Cancel</button>
        <button disabled={busy} type="submit" className={warning || (bulk && !bulk.allow) ? "btn red" : "btn primary"}>
          {!warning && !bulk && <Check/>}{bulk ? verb + " all" : warning ? "Confirm" : s || d || editor.kind === "password" ? "Save" : "Add website"}
        </button>
      </div>
    </form>
  </dialog>;
}
