import { useEffect, useState } from "react";

// Only the original address and how to open it. Never store a launch ticket,
// a proxy session URL or the administrator's shared credentials.
export type Visit = { href: string; via: string; at: number };
// Two shortcuts can have the same address but belong to different accounts.
export const visitKey = ({ href, via }: Visit) => JSON.stringify([via, href]);
const legacyKey = "locatedesk-history-v1";
const signal = "locatedesk-history-changed";
const limit = 100;

function keep(url: URL) {
  if ((url.protocol !== "http:" && url.protocol !== "https:") || url.username || url.password ||
      url.href.length > 4096 || url.pathname.toLowerCase().startsWith("/.locatedesk/")) return false;
  // A fragment can be either #name=value or a client route such as #/login?name=value.
  // Split before decoding so escaped separators in ordinary values remain values.
  const fields = new URLSearchParams((url.search + url.hash).replace(/[?#]/g, "&"));
  for (const name of fields.keys()) {
    if (/^(?:access_token|refresh_token|id_token|token|ticket|password|api[_-]?key|client_secret)$/i.test(name)) return false;
  }
  return true;
}

// Local storage can be disabled or contain malformed data. Never use an
// unchecked stored URL as a navigation target.
function valid(item: Visit) {
  if (!item || typeof item.href !== "string" || typeof item.via !== "string" ||
      !Number.isSafeInteger(item.at) || item.at <= 0 || item.at > 8.64e15) return false;
  try {
    const url = new URL(item.href);
    return url.href === item.href && keep(url);
  } catch { return false; }
}

function clean(data: unknown): Visit[] {
  return Array.isArray(data) ? data.filter(valid).slice(0, limit) : [];
}

function readLegacy(): Visit[] {
  try { return clean(JSON.parse(localStorage.getItem(legacyKey) ?? "[]")); }
  catch { return []; }
}

type Change = (entries: Visit[]) => Visit[];

// Web Locks are unavailable on plain HTTP LAN origins. Keep the read and the
// write in one IndexedDB transaction, including the first import from storage.
async function transact(change?: Change) {
  const db = await new Promise<IDBDatabase>((resolve, reject) => {
    const open = indexedDB.open("locatedesk-history", 1);
    open.onupgradeneeded = () => open.result.createObjectStore("visits");
    open.onsuccess = () => resolve(open.result);
    open.onerror = () => reject(open.error);
  });
  try {
    return await new Promise<Visit[]>((resolve, reject) => {
      const tx = db.transaction("visits", "readwrite");
      const store = tx.objectStore("visits");
      const read = store.get("recent");
      let next: Visit[];
      read.onsuccess = () => {
        const data = read.result;
        const current = data === undefined ? readLegacy() : clean(data);
        next = change ? change(current) : current;
        // Persist even an empty import/clear, so a stale tab cannot reimport deleted visits.
        if (change || !Array.isArray(data) || data.length !== next.length) store.put(next, "recent");
      };
      tx.onabort = () => reject(tx.error);
      tx.oncomplete = () => resolve(next);
    });
  } finally { db.close(); }
}

export function useVisitHistory() {
  const [visits, setVisits] = useState<Visit[] | null>();
  async function update(change?: Change) {
    try {
      const next = await transact(change);
      setVisits(next);
      try {
        localStorage.removeItem(legacyKey);
        // No URLs in storage events. Other tabs read the latest committed snapshot.
        if (change) localStorage.setItem(signal, Math.random().toString());
      } catch { /* The database may still be usable without local storage. */ }
    } catch {
      // Do not let disabled storage prevent a launch or retain old sensitive URLs.
      setVisits(null);
      try {
        const safe = readLegacy();
        if (safe.length) localStorage.setItem(legacyKey, JSON.stringify(safe));
        else localStorage.removeItem(legacyKey);
      } catch { /* Storage disabled. */ }
    }
  }
  useEffect(() => {
    const sync = () => void update();
    const changed = (e: StorageEvent) => { if (e.key === signal || e.key === null) sync(); };
    window.addEventListener("storage", changed);
    window.addEventListener("pageshow", sync);
    sync();
    return () => {
      window.removeEventListener("storage", changed);
      window.removeEventListener("pageshow", sync);
    };
  }, []);

  return {
    visits,
    remember(url: URL, via: string) {
      if (!keep(url)) return;
      const next = { href: url.href, via, at: Date.now() };
      return update(items => [next, ...items.filter(v => visitKey(v) !== visitKey(next))].slice(0, limit));
    },
    remove: (visit: Visit) => update(items => items.filter(v => visitKey(v) !== visitKey(visit))),
    clear: () => update(() => [])
  };
}
