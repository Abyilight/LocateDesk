import { useEffect, useMemo, useRef, useState, type FormEvent, type KeyboardEvent } from "react";
import { ArrowRight, ArrowUpRight, ChevronRight, Clock3, Globe, History, Monitor, Plus, ShieldCheck, Trash2, X } from "lucide-react";
import { api, Brand, Connection, errorText, testSiteUrl, showAdmin, shortcutUrl, siteAddress, SiteIcon, ThemeButton, type Client, type Site } from "./shared";
import { useVisitHistory, visitKey, type Visit } from "./visit-history";

const visitTime = new Intl.DateTimeFormat("en-US", {
  month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit", hourCycle: "h23"
});

function localOrLiteral(host: string) {
  return !host.includes(".") || host.endsWith(".") || /\.(localhost|lan|local|internal|home\.arpa)$/.test(host) ||
    host.startsWith("[") || /^[\d.]+$/.test(host);
}

function parseAddress(value: string) {
  const text = value.trim();
  if (!text || /[\\\r\n\t]/.test(text) || /^(?:javascript|data|file|blob|about|mailto):/i.test(text)) return;
  const explicit = /^[a-z][\w+.-]*:\/\//i.test(text);
  try {
    const url = new URL(explicit ? text : text.startsWith("//") ? "https:" + text : "https://" + text);
    if (!["https:", "http:"].includes(url.protocol) || url.username || url.password) return;
    if (!explicit && !text.startsWith("//") && localOrLiteral(url.hostname) &&
        !/^[^/?#]*:443(?:[/?#]|$)/.test(text)) url.protocol = "http:";
    return url;
  } catch { return; }
}

// A shortcut can supply an existing grant. Otherwise the server can create
// an uncredentialed HTTPS origin, or the browser can navigate to the URL itself.
type Shortcut = { site: Site; url: URL };
type Destination = { site?: Site; url: URL; via: string; warning?: string };
function gatewayWarning(url: URL) {
  if (url.href.length > 4096) return "The server cannot open addresses longer than 4,096 characters.";
  if (url.pathname.startsWith("//")) return "The server cannot open paths starting with //.";
  if (url.pathname.toLowerCase().startsWith("/.locatedesk/")) return "This path is reserved by the server.";
}
function route(address: URL, shortcuts: Shortcut[]) {
  const origins = shortcuts.filter(s => s.url.origin === address.origin);
  if (origins.length) {
    const exact = origins.filter(s => s.url.href === address.href);
    return exact.length ? exact : origins;
  }
  if (address.protocol === "https:" && !address.port && !localOrLiteral(address.hostname) &&
      address.hostname !== location.hostname && !address.hostname.endsWith("." + location.hostname)) return "web";
}

export function NewTab({ sites, online }: { sites: Site[]; online: boolean }) {
  const input = useRef<HTMLInputElement>(null);
  const confirmClear = useRef<HTMLDialogElement>(null);
  const choose = useRef<HTMLDialogElement>(null);
  const { visits, remember, remove, clear } = useVisitHistory();
  const [value, setValue] = useState("");
  const [error, setError] = useState("");
  const [panel, setPanel] = useState<"closed" | "all" | "filter">("closed");
  const [highlight, setHighlight] = useState("");
  const query = value.trim().toLowerCase();
  const cards = useMemo(() => sites.filter(site => site.enabled).map(site => ({ site, url: shortcutUrl(site) })), [sites]);
  const shortcuts = useMemo(() => cards.filter((s): s is Shortcut => !!s.url), [cards]);
  const websites = cards.filter(({ site }) => !site.demo);
  const entries = useMemo(() => (visits ?? []).map(visit => {
    const url = new URL(visit.href);
    const named = shortcuts.find(s => s.site.id === visit.via && s.url.origin === url.origin);
    return { ...visit, label: named?.site.name ?? url.host };
  }), [visits, shortcuts]);
  const matches = panel === "all" || !query ? entries : entries.filter(v =>
    v.label.toLowerCase().includes(query) || v.href.toLowerCase().includes(query));
  const show = panel === "all" || (panel === "filter" && matches.length > 0);
  const index = !show || !matches.length ? -1 : highlight === "ArrowDown" ? 0 :
    highlight === "ArrowUp" ? matches.length - 1 : matches.findIndex(v => visitKey(v) === highlight);
  const selected = matches[index];
  // A name like Desk.Team can also be a host. Resolve both interpretations
  // before submitting anything, keeping each account paired with its own URL.
  const named = shortcuts.filter(s => s.site.name.toLowerCase() === query);
  const choices: Destination[] = named.map(({ site, url }) => ({ site, url, via: site.id }));
  const invalidName = cards.some(s => !s.url && s.site.name.toLowerCase() === query);
  const address = (named.length ? /[.:/]/.test(query) : !invalidName) ? parseAddress(value) : undefined;
  if (address) {
    const target = route(address, shortcuts);
    const warning = target && gatewayWarning(address);
    if (warning) choices.push({ url: address, via: "direct", warning });
    else if (Array.isArray(target)) {
      for (const { site } of target) {
        if (!named.some(s => s.site.id === site.id && s.url.href === address.href))
          choices.push({ site, url: address, via: site.id });
      }
    } else choices.push({ url: address, via: target ?? "direct" });
  }
  const single = choices.length === 1 ? choices[0] : undefined;
  const ambiguous = named.length > 0 && choices.length > named.length;

  useEffect(() => {
    if (visits !== undefined && (highlight === "ArrowDown" || highlight === "ArrowUp"))
      setHighlight(selected ? visitKey(selected) : "");
  }, [visits, highlight, selected]);
  useEffect(() => {
    if (index >= 0) document.getElementById("visit-" + index)?.scrollIntoView({ block: "nearest" });
  }, [index]);
  function collapse() {
    setPanel("closed");
    setHighlight("");
  }
  function keyDown(e: KeyboardEvent<HTMLInputElement>) {
    if (e.nativeEvent.isComposing) return;
    if (e.key === "ArrowDown" || e.key === "ArrowUp") {
      e.preventDefault();
      if (!query) setPanel("all");
      else if (panel === "closed") setPanel("filter");
      if (!matches.length) {
        // Preserve the first arrow press if storage is still opening.
        if (visits === undefined) setHighlight(e.key);
        return;
      }
      const next = e.key === "ArrowDown" ? (index + 1) % matches.length :
        index <= 0 ? matches.length - 1 : index - 1;
      setHighlight(visitKey(matches[next]!));
    }
  }

  async function openAddress(url: URL, via = "direct") {
    collapse();
    const warning = via !== "direct" && gatewayWarning(url);
    if (warning) { setError(warning); return; }
    if (shortcuts.some(s => s.site.id === via && s.site.browserStatus === "waiting")) {
      setError("Waiting for the administrator to sign in on the server.");
      return;
    }
    try {
      if (via === "direct") {
        const current = await api<Client>("client");
        if (current.device?.status !== "active") { location.reload(); return; }
      } else if (via !== "web" && !shortcuts.some(s => s.site.id === via && s.url.origin === url.origin)) {
        // Reopen through the original route, never silently switch accounts.
        setValue(url.href);
        setError("This shortcut is no longer available. Check the address before opening it again.");
        return;
      }
      await remember(url, via);
      const form = input.current?.form;
      if (!form) return;
      if (via === "direct") { location.assign(url.href); return; }
      form.action = "/launch/" + via;
      form.querySelector<HTMLInputElement>("input[name=address]")!.value = url.href;
      form.submit();
    } catch (err) { setError(errorText(err)); }
  }
  function reopen(visit: Visit) {
    void openAddress(new URL(visit.href), visit.via);
  }
  function navigate(e: FormEvent<HTMLFormElement>) {
    e.preventDefault();
    if (selected) return reopen(selected);
    if (!query) { setPanel("all"); input.current?.focus(); return; }
    if (choices.length > 1) { collapse(); choose.current?.showModal(); return; }
    if (!single) {
      collapse();
      setError(invalidName ? "This shortcut has an invalid website URL." : "Enter a valid HTTP or HTTPS address without a username or password.");
      return;
    }
    if (single.warning) { collapse(); return; }
    void openAddress(single.url, single.via);
  }
  return <div className="new-tab">
    <div className="tab-bar">
      <Connection online={online}/>
      <nav>
        <a className="btn light" href="/" target="_blank" rel="noopener"><Plus/>New tab</a>
        <ThemeButton/>
        {showAdmin && <a className="icon" aria-label="Admin console" title="Admin console" href="/admin" target="_blank" rel="noopener"><ShieldCheck/></a>}
      </nav>
    </div>
    <main aria-label="New tab" onBlur={e => {
      if (!e.currentTarget.contains(e.relatedTarget)) collapse();
    }} onKeyDown={e => {
      if (e.key === "Escape" && !e.nativeEvent.isComposing && !confirmClear.current?.open && !choose.current?.open) {
        collapse(); setError(""); input.current?.focus();
      }
    }}>
      <Brand/>
      <div className="omnibox">
        <form method="post" onSubmit={navigate}>
          <Globe/>
          <input type="hidden" name="address"/>
          <input ref={input} type="text" role="combobox" aria-label="Enter a URL or site name" autoComplete="off" autoFocus
            placeholder={show ? "Search history or enter a URL" : "Enter a URL or site name"} spellCheck={false} autoCapitalize="none"
            aria-expanded={show} aria-controls="visit-list" aria-haspopup="grid" aria-autocomplete="list"
            aria-activedescendant={selected ? "visit-" + index : undefined} value={value} onKeyDown={keyDown}
            onClick={() => { if (entries.length) setPanel("filter"); }}
            onChange={e => { setValue(e.target.value); setPanel("filter"); setHighlight(""); setError(""); }}/>
          <button type="button" className="icon history-button" aria-label="History" title="History"
            aria-expanded={show} aria-controls="visit-panel" onClick={() => {
              setPanel(show ? "closed" : "all"); setHighlight(""); setError(""); input.current?.focus();
            }}>
            <History/>
          </button>
          <button type="submit" className="icon primary" aria-label="Go" title="Go"><ArrowRight/></button>
        </form>
        {error && <p role="alert" className="error">{error}</p>}
        <section className="visit-panel" id="visit-panel" aria-label="History" hidden={!show}>
          <div className="visit-head">
            <h2>History <small>{matches.length}</small></h2>
            {entries.length > 0 && <button type="button" onClick={() => confirmClear.current?.showModal()}>
              <Trash2/>Clear all
            </button>}
          </div>
          <div id="visit-list" role="grid" aria-label="History">
            {show && matches.map((v,i) => <div role="row" aria-selected={index === i} key={visitKey(v)} id={"visit-" + i}>
              <div role="gridcell">
                <button type="button" className="visit-open" onClick={() => reopen(v)} title={v.href}>
                  {v.via === "direct" ? <ArrowUpRight aria-label="Direct connection"/> : <Clock3/>}
                  <span><strong>{v.label}</strong><small>{v.href}</small></span>
                  <time dateTime={new Date(v.at).toISOString()}>{visitTime.format(v.at)}</time>
                </button>
              </div>
              <div role="gridcell">
                <button className="icon" type="button" title="Remove from history" aria-label={"Remove from history: " + v.href}
                  onClick={() => { input.current?.focus(); setHighlight(""); void remove(v); }}><X/></button>
              </div>
            </div>)}
          </div>
          {!entries.length && <p role="status">{visits === undefined ? "Loading history…" :
            visits === null ? "History is unavailable in this browser." : "No history yet"}</p>}
        </section>
        <dialog ref={confirmClear} aria-labelledby="clear-title">
          <div className="stack">
            <h2 id="clear-title">Clear browsing history?</h2>
            <p>This clears LocateDesk history in this browser only. You will stay signed in, and other devices will keep their history.</p>
            <div className="actions">
              <button className="btn" type="button" onClick={() => confirmClear.current?.close()}>Cancel</button>
              <button className="btn red" type="button" onClick={() => {
                confirmClear.current?.close(); input.current?.focus(); setHighlight(""); setPanel("all"); void clear();
              }}>Clear history</button>
            </div>
          </div>
        </dialog>
        {choices.length > 1 && <dialog ref={choose} aria-labelledby="pick-title">
          <div className="stack">
            <h2 id="pick-title">{ambiguous ? "Choose a destination" : "Choose a shortcut"}</h2>
            <p>{ambiguous ? "This matches a shortcut name and a web address. Check the destination before opening." :
              "More than one shortcut matches. Choose which account to use."}</p>
            <div className="shortcut-choices">
              {choices.map(({ site, url, via, warning }) => <button key={via + ":" + url.href} className="shortcut" type="button"
                disabled={site?.browserStatus === "waiting"} onClick={() => {
                  choose.current?.close(); void openAddress(url, via);
                }}>
                {site ? <SiteIcon name={site.name}/> : <Globe/>}
                <span className="shortcut-text"><strong>{site?.name ?? "Web address"}</strong><small>
                  {warning && warning + " "}{via === "direct" ? "Open directly" : site?.browserStatus === "waiting" ? "Waiting for server sign-in" :
                    site?.browserStatus === "active" ? "Shared access" : site?.shared ? "Service token" : "Standard · Native"} · {ambiguous || !site ? url.href : siteAddress(shortcutUrl(site))}
                </small></span><ChevronRight aria-hidden="true"/>
              </button>)}
            </div>
            <div className="actions">
              {!named.length && address && <button type="button" className="btn" onClick={() => {
                choose.current?.close(); void openAddress(address);
              }}>Open directly<ArrowUpRight/></button>}
              <button type="button" className="btn" onClick={() => choose.current?.close()}>Cancel</button>
            </div>
          </div>
        </dialog>}
        {choices.length > 1 && !selected && !error && <div className="route-hint">
          {ambiguous ? "Press Enter to choose a destination" : "Press Enter to choose a shortcut"}</div>}
        {single && single.via !== "direct" && !error && !selected && !single.site?.demo && single.site?.url !== testSiteUrl &&
          <div className="route-hint">Press Enter to open via the server
            <button type="button" onClick={() => openAddress(single.url)} title="Use this device’s connection without shared access">Open directly<ArrowUpRight/></button>
          </div>}
        {single?.warning && !selected && <div className="route-hint" role="alert">{single.warning} Use this device without shared access?
          <button type="button" onClick={() => openAddress(single.url)}>Open directly<ArrowUpRight/></button>
        </div>}
        {single?.via === "direct" && !single.warning && !error && !selected && /[.:/]/.test(query) &&
          <div className="route-hint">This address will open directly in your browser.</div>}
      </div>
      {websites.length > 0 && <section className="shortcuts" aria-labelledby="shortcuts-title">
        <h2 id="shortcuts-title">Shortcuts</h2>
        <div className="shortcut-grid">
          {websites.map(({ site, url }) => {
            const shared = site.browserStatus === "active";
            const label = shared ? "Shared access" : site.shared ? "Service token" : "Native";
            const card = <button key={site.id} type="button" className="shortcut"
              title={url?.href} disabled={!url || site.browserStatus === "waiting"} onClick={() => url && openAddress(url, site.id)}>
              <SiteIcon name={site.name}/>
              <span className="shortcut-text"><strong>{site.name}</strong><small>{!url ? "Invalid website URL" : site.url === testSiteUrl
                ? (site.testLoginCode ? "Signed in as demo · Network test" : "Signed out · Network test") :
                  site.browserStatus === "waiting" ? "Waiting for server sign-in" :
                  label + " · " + siteAddress(url)}</small></span>
              <ChevronRight aria-hidden="true"/>
            </button>;
            if (!shared || !url) return card;
            // Explicit opt-in only. The independent web grant has a different
            // origin and history key. Never retry shared navigation as native.
            return <div key={site.id} className="launch-modes" role="group" aria-label={site.name}>
              {card}
              <button type="button" className="native-launch" onClick={() => openAddress(url, "web")}
                title="Run in this browser through LocateDesk without the server login">
                <Monitor/>Native · Use my own sign-in
              </button>
            </div>;
          })}
        </div>
      </section>}
    </main>
  </div>;
}
