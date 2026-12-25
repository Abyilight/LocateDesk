import { useState, type FormEvent, type ReactNode } from "react";
import { ArrowRight, ArrowUpRight, Clock3, Eye, EyeOff, KeyRound, LockKeyhole, Monitor, ShieldCheck, ShieldOff, UserRound } from "lucide-react";
import { api, Brand, Connection, errorText, showAdmin, ThemeButton, type Admin, type Client, type Reload } from "./shared";
import { NewTab } from "./new-tab";

function Shell({ children, online = true, admin = false }: { children: ReactNode; online?: boolean; admin?: boolean }) {
  return <div className="shell">
    <header><div className="wide"><Brand/><nav><Connection online={online}/><ThemeButton/>{showAdmin &&
      <a href={admin ? "/" : "/admin"} target="_blank" rel="noopener">
        {admin ? <Monitor/> : <ShieldCheck/>}{admin ? "User portal" : "Admin console"}<ArrowUpRight/></a>}</nav></div></header>
    {children}
    <footer className="wide"><span>LocateDesk</span><span>LAN browser</span></footer>
  </div>;
}

function Welcome({ children }: { children: ReactNode }) {
  return <main className="welcome"><section className="access">
    <div className="illustration"><img src="/desk.svg" alt=""/></div>
    <div className="intro">{children}</div>
  </section></main>;
}

export function LoginView({ data, reload }: { data: Admin; reload: Reload }) {
  const [busy, setBusy] = useState(false);
  const [message, setMessage] = useState("");
  const [show, setShow] = useState(false);
  const setup = data.setup;
  async function login(e: FormEvent<HTMLFormElement>) {
    e.preventDefault();
    const values = new FormData(e.currentTarget);
    if (setup && values.get("password") !== values.get("confirm")) { setMessage("Passwords do not match."); return; }
    setBusy(true);
    try { await api("login", { user: values.get("user"), password: values.get("password"), setup }); await reload(); }
    catch (err) { setMessage(errorText(err)); await reload(); }
    finally { setBusy(false); }
  }
  return <Shell admin><Welcome>
    <div className="eyebrow"><ShieldCheck/>Admin console</div>
    <h1>{setup ? "Create admin password" : "Admin sign-in"}</h1>
    {setup && !data.local ? <p>Open the admin console on the server to finish setup.</p> :
    <form onSubmit={login} className="stack">
      <label>Username<span className="input"><UserRound/><input autoComplete="username" defaultValue="admin" readOnly={setup} name="user" required/></span></label>
      <label>Password<span className="input"><LockKeyhole/><input autoComplete={setup ? "new-password" : "current-password"} type={show ? "text" : "password"} minLength={6} maxLength={128} name="password" placeholder={setup ? "At least 6 characters" : "Enter your password"} required/>
        <button className="icon" type="button" onClick={() => setShow(!show)} aria-label={show ? "Hide password" : "Show password"}>{show ? <EyeOff/> : <Eye/>}</button>
      </span></label>
      {setup && <label>Confirm password<span className="input"><KeyRound/><input autoComplete="new-password" type={show ? "text" : "password"} name="confirm" minLength={6} maxLength={128} placeholder="Enter your password again" required/></span></label>}
      {message && <div role="alert" className="error">{message}</div>}
      <button className="btn primary" disabled={busy}>{busy ? "Please wait…" : setup ? "Create password and sign in" : "Sign in"}<ArrowRight/></button>
    </form>}
  </Welcome></Shell>;
}

export function ClientView({ data, online }: { data: Client; online: boolean }) {
  const { device: d, local, setup } = data;
  const waiting = d.status === "pending";
  if (d.status !== "active") return <Shell online={online}><Welcome>
    <div className="eyebrow"><Monitor/>{d.name}</div>
    <h1>{waiting ? "Waiting for approval" : "Access disabled"}</h1>
    {setup && local ? <>
      <p>Create an admin password, then go to Devices and turn on Allow access for this device.</p>
      <a className="btn primary" href="/admin" target="_blank" rel="noopener">Set up admin account<ArrowUpRight/></a>
    </> : <>
      <p>{waiting ? "Your device is on the list. This page will open automatically when an administrator allows access." : "An administrator has disabled access for this device. This page will reopen automatically when access is restored."}</p>
      <div className="hint">{waiting ? <Clock3/> : <ShieldOff/>}{waiting ? "Keep this tab open. No need to refresh." : "The server has stopped forwarding traffic."}</div>
    </>}
  </Welcome></Shell>;

  return <NewTab sites={d.sites} online={online}/>;
}
