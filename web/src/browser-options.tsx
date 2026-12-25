import { useEffect, useRef, useState } from "react";
import { Check, LockKeyhole, Plus, X } from "lucide-react";
import type { BrowserSettings } from "./shared";

// A redirect alone must never silently extend the app's navigation boundary.
export function BrowserOptions({ configured, current, settings, apply, close }: {
  configured: string; current: string; settings: BrowserSettings;
  apply: (settings: BrowserSettings) => void; close: () => void;
}) {
  const dialog = useRef<HTMLDialogElement>(null);
  useEffect(() => { dialog.current?.showModal(); }, []);
  const [tabMode, setTabMode] = useState(settings.tabMode);
  const [domains, setDomains] = useState(settings.domains ?? []);
  const [input, setInput] = useState("");
  const [error, setError] = useState("");
  const [start, setStart] = useState(settings.startUrl ?? "");
  const [startError, setStartError] = useState("");

  function save() {
    const startUrl = start.trim() || null;
    if (startUrl) {
      try {
        const url = new URL(startUrl);
        if (url.hostname !== configured && !domains.includes(url.hostname)) {
          setStartError("Choose a start page on one of the listed app domains."); return;
        }
        if (url.protocol !== "https:" || url.port || url.username || url.password || /[?\\]/.test(startUrl) ||
            url.pathname.startsWith("//") || url.pathname.toLowerCase().startsWith("/.locatedesk/") ||
            (startUrl.includes("#") && !/^#\/(?!\/)[a-z0-9/._~-]*$/i.test(url.hash))) throw Error();
      } catch {
        setStartError("Use a public HTTPS address without parameters, e.g. https://app.example.com/#/home."); return;
      }
    }
    apply({ tabMode, domains, startUrl });
  }

  function add(value: string) {
    try {
      const name = value.trim();
      if (!name || /[\s\\/:?#@*%]/u.test(name)) throw Error();
      const domain = new URL("https://" + name).hostname;
      if (!domain.includes(".") || domain.length > 253 || /^\d[\d.]+$/.test(domain) ||
          domain === "localhost" || domain.endsWith(".localhost") ||
          domain.split(".").some(s => s.length > 63 || !/^[a-z0-9]([a-z0-9-]*[a-z0-9])?$/.test(s))) throw Error();
      if (domain !== configured && !domains.includes(domain)) setDomains([...domains, domain]);
      setInput(""); setError(""); setStartError("");
    } catch { setError("Enter a public domain like app.example.com, without a path, port or wildcard."); }
  }
  return <dialog className="browser-options" ref={dialog} aria-labelledby="options-title"
    onCancel={e => { e.preventDefault(); e.stopPropagation(); close(); }}>
    <form className="stack" onSubmit={e => {
      e.preventDefault();
      if (input.trim()) add(input);
      else save();
    }}>
      <div className="row"><h2 id="options-title">Site options</h2>
        <button type="button" className="icon" aria-label="Close site options" onClick={close}><X/></button>
      </div>
      <div className="stack option-group">
        <label className="tick"><input type="checkbox" checked={tabMode}
          onChange={e => setTabMode(e.target.checked)}/>Keep tab sign-in</label>
        <p>Try this if a new tab signs out. Each device still gets its own tab, not your setup screen.</p>
      </div>
      <div className="stack option-group">
        <strong>App domains</strong>
        <p>Devices can use the account on all listed domains. Only add parts of this app, not a sign-in or payment provider.</p>
        <ul>
          <li><LockKeyhole/>{configured}</li>
          {domains.map(domain => <li key={domain}>{domain}
            <button type="button" className="icon" aria-label={"Remove " + domain}
              onClick={() => setDomains(domains.filter(d => d !== domain))}><X/></button></li>)}
        </ul>
        {domains.length < 8 && <>
          {current && current !== configured && !domains.includes(current) &&
            <button type="button" className="link add-current" onClick={() => add(current)}><Plus/>Add {current}</button>}
          <div className="row">
            <input className="input" value={input} onChange={e => { setInput(e.target.value); setError(""); }}
              onKeyDown={e => { if (e.key === "Enter") { e.preventDefault(); add(input); } }}
              aria-label="Additional app domain" autoCapitalize="none" spellCheck={false} placeholder="app.example.com"/>
            <button type="button" className="btn" disabled={!input.trim()} onClick={() => add(input)}>Add</button>
          </div>
        </>}
        {error && <p role="alert" className="error">{error}</p>}
      </div>
      <div className="stack option-group">
        <label>Device start page (optional)
          <input type="url" placeholder="Use the original shortcut" autoComplete="off" maxLength={2048}
            value={start} onChange={e => { setStart(e.target.value); setStartError(""); }}/>
        </label>
        <p>If the shortcut always opens a login form, enter the app’s home URL instead. Never paste a sign-in link or code.</p>
        {startError && <p role="alert" className="error">{startError}</p>}
      </div>
      <p>Saved for this shortcut only when shared access is enabled or replaced.</p>
      <div className="actions">
        <button type="button" className="btn" onClick={close}>Cancel</button>
        <button type="submit" className="btn primary" disabled={!!input.trim()}><Check/>Apply</button>
      </div>
    </form>
  </dialog>;
}
