import { ArrowUpRight, Check, CircleAlert, Copy, Globe, LoaderCircle, Moon, Search, Sun } from "lucide-react";
import { useEffect, useState } from "react";

export type Status = "active" | "pending" | "blocked";
export type BrowserSettings = { tabMode: boolean; domains: string[] | null; startUrl?: string | null };
export type Site = { id: string; name: string; url: string; demo: boolean; shared: boolean; enabled: boolean;
  testLoginCode: string | null; browserStatus: "active" | "waiting" | null; deviceIds?: string[]; accessVersion?: number;
  sharingVersion?: number; settings?: BrowserSettings };
export type Device = { id: string; name: string; status: Status; sites: string[] | null; address: string;
  created: string | null; seenAt: string | null; online: boolean; renamed: boolean; hostName: string | null; accessVersion: number };
export type Client = { device: Pick<Device, "name" | "status"> & { sites: Site[] }; local: boolean; setup: boolean };
export type Dashboard = { devices: Device[]; currentAddress: string; sites: Site[]; history: { at: string; action: string; subject: string; address: string }[]; lan: string | null };
export type Admin = { setup: boolean; local: boolean; dashboard: Dashboard | null };
export type Reload = () => Promise<void>;
const pageVersion = new URL(import.meta.url).searchParams.get("v");
export const showAdmin = location.hostname === "localhost" || location.protocol === "https:";
export const testSiteUrl = "https://login.locatedesk.test/";

// HTTP/1.1 (including localhost) has a small per-origin connection pool.
// Share one stream per role; a tab without worker support uses short requests.
export function watchPortal(admin: boolean, refresh: () => void, offline: () => void) {
  let worker: SharedWorker | undefined;
  let signals: BroadcastChannel | undefined;
  let lastSignal = 0;
  const receive = (event: MessageEvent) => {
    if (event.data === "refresh") {
      lastSignal = Date.now();
      refresh();
    } else if (event.data === "offline") {
      lastSignal = 0;
      offline();
    }
  };
  try {
    signals = new BroadcastChannel(admin ? "locatedesk-admin-events" : "locatedesk-client-events");
    signals.onmessage = receive;
    worker = new SharedWorker("/events.js?v=" + pageVersion + (admin ? "&admin=1" : ""));
    worker.port.onmessage = receive;
    worker.onerror = () => { lastSignal = 0; };
  } catch { /* Poll below if either API is unavailable. */ }
  // The server sends a heartbeat every 20s. Recover if the worker stops.
  const poll = setInterval(() => { if (Date.now() - lastSignal > 30_000) refresh(); }, 4000);
  return () => { clearInterval(poll); signals?.close(); worker?.port.close(); };
}

export const time = (value: string) => new Date(value).toLocaleString("en-US", {
  month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit", second: "2-digit", hour12: false
});

export async function api<T>(path: string, body?: object): Promise<T> {
  const response = await fetch("/api/" + path, body === undefined ? { cache: "no-store" } : {
    method: "POST", headers: { "Content-Type": "application/json", "X-Desk": "1" }, body: JSON.stringify(body)
  });
  const serverVersion = response.headers.get("X-Desk-UI");
  if (pageVersion && serverVersion && pageVersion !== serverVersion && !document.querySelector("dialog[open]")) {
    // The server was upgraded while this page was open. Fetch a new document, not just new data.
    const fresh = new URL(location.href);
    fresh.searchParams.set("ui", serverVersion);
    if (fresh.href !== location.href) location.replace(fresh);
  }
  if (!response.ok) {
    const info = await response.json().catch(() => null);
    throw new Error(info?.error ?? (response.status === 429 ? "Too many requests. Please try again later." : "Something went wrong. Please try again."));
  }
  return response.status === 204 ? undefined as T : response.json();
}
export function errorText(e: unknown) {
  return e instanceof TypeError ? "Cannot connect to the server." : e instanceof Error ? e.message : "Could not complete the request.";
}

export function Brand() {
  return <div className="brand"><img width="36" height="36" src="/symbol.svg" alt=""/>LocateDesk</div>;
}
const themeKey = "locatedesk-theme";
const root = document.documentElement;
function readTheme() {
  try { return localStorage.getItem(themeKey) === "light" ? "light" : "dark"; }
  catch { return root.dataset.theme ?? "dark"; }
}
root.dataset.theme = readTheme();

export function ThemeButton() {
  const [dark, setDark] = useState(root.dataset.theme === "dark");
  const label = dark ? "Switch to light mode" : "Switch to dark mode";
  useEffect(() => {
    const sync = () => {
      root.dataset.theme = readTheme();
      setDark(root.dataset.theme === "dark");
    };
    sync();
    window.addEventListener("storage", sync);
    window.addEventListener("pageshow", sync);
    return () => {
      window.removeEventListener("storage", sync);
      window.removeEventListener("pageshow", sync);
    };
  }, []);
  function toggle() {
    const theme = dark ? "light" : "dark";
    root.dataset.theme = theme;
    setDark(!dark);
    try { localStorage.setItem(themeKey, theme); } catch { /* Private browsing may disable storage. */ }
  }
  return <button type="button" className="icon theme" aria-label={label} title={label} onClick={toggle}>
    {dark ? <Sun/> : <Moon/>}
  </button>;
}
export function Connection({ online }: { online: boolean }) {
  return <span className={online ? "sync" : "sync lost"}><i/>{online ? "Connected" : "Reconnecting…"}</span>;
}
export function CopyButton({ value, label }: { value: string; label: string }) {
  const [state, setState] = useState("");
  return <button className="icon" title={state || label} aria-label={state || label} onClick={async () => {
    try { await navigator.clipboard.writeText(value); setState("Copied"); }
    catch { setState("Copy the link manually"); }
    setTimeout(() => setState(""), 1800);
  }}>{state === "Copied" ? <Check/> : state ? <CircleAlert/> : <Copy/>}</button>;
}
export function SearchField({ value, change, placeholder }: { value: string; change: (v: string) => void; placeholder: string }) {
  return <label className="search"><Search/><input aria-label={placeholder} type="search" placeholder={placeholder}
    value={value} onChange={e => change(e.target.value)}/></label>;
}
// Local initials keep the portal from contacting other sites before a user opens one.
export function SiteIcon({ name }: { name: string }) {
  const initial = name.match(/[\p{L}\p{N}]/u)?.[0].toUpperCase();
  return <span className="site-icon" data-tone={initial && initial.charCodeAt(0) % 4} aria-hidden="true">
    {initial ?? <Globe/>}
  </span>;
}
// Some older, server-accepted host names cannot be parsed by a browser.
// Keep the faulty card manageable without taking down the entire portal.
export function shortcutUrl(site: Site) {
  try {
    const url = new URL(site.url);
    if ((url.protocol === "https:" || (site.demo && url.protocol === "http:")) &&
        !url.username && !url.password) return url;
  } catch { /* Invalid legacy URL */ }
}
export function siteAddress(url: URL | undefined) {
  return url ? url.host + (url.pathname === "/" ? "" : url.pathname) : "Invalid website URL";
}
export function Waiting() {
  return <div className="loading" role="status"><LoaderCircle className="spin"/>Loading…</div>;
}
export function OpenPortal() {
  return <a className="btn light" href="/" target="_blank" rel="noopener">User portal<ArrowUpRight/></a>;
}
export function Presence({ online }: { online: boolean }) {
  return <span className={online ? "badge online" : "badge offline"}><i/>{online ? "Online" : "Offline"}</span>;
}
