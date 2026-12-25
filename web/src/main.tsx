import { useCallback, useEffect, useRef, useState } from "react";
import { createRoot } from "react-dom/client";
import { AdminConsole } from "./admin";
import { ClientView, LoginView } from "./portal";
import { api, errorText, Waiting, watchPortal, type Admin, type Client } from "./shared";
import "./style.css";

const root = document.getElementById("root")!;
const management = location.pathname.replace(/\/$/, "") === "/admin";
document.title = management ? "Admin console · LocateDesk" : "New tab · LocateDesk";

function App() {
  const [view, setView] = useState<Admin | Client>();
  const [error, setError] = useState("");
  const [online, setOnline] = useState(true);
  const [removed, setRemoved] = useState(false);
  const enrolled = useRef(false);
  const sequence = useRef(0);
  const load = useCallback(async () => {
    const seq = ++sequence.current;
    try {
      let data: Admin | Client;
      if (management) data = await api<Admin>("admin");
      else {
        const current = await api<Client | { device: null }>("client");
        if (!current.device && enrolled.current) {
          // Don't silently re-enroll after an administrator removes this device.
          if (seq === sequence.current) setRemoved(true);
          return;
        }
        // The server joins concurrent first visits atomically by device.
        data = current.device ? current : await api<Client>("join", {});
        enrolled.current = true;
      }
      if (seq === sequence.current) { setView(data); setError(""); setOnline(true); }
    } catch (e) {
      if (seq === sequence.current) { setError(errorText(e)); setOnline(false); }
    }
  }, []);
  const live = !!view && ("device" in view || !!view.dashboard);
  useEffect(() => {
    if (removed) return;
    if (!live) { void load(); return; }
    const stop = watchPortal(management, load, () => setOnline(false));
    const visible = () => { if (document.visibilityState === "visible") void load(); };
    document.addEventListener("visibilitychange", visible);
    return () => {
      stop();
      document.removeEventListener("visibilitychange", visible);
    };
  }, [load, live, removed]);
  if (removed) return <div className="loading">This device was removed or its access expired.<button className="btn" onClick={() => location.reload()}>Reconnect</button></div>;
  if (!view) return error ?
    <div className="loading">{error}<button className="btn" onClick={load}>Reconnect</button></div> : <Waiting/>;
  if ("device" in view) return <ClientView data={view} online={online}/>;
  if (!view.dashboard) return <LoginView data={view} reload={load}/>;
  return <AdminConsole data={view.dashboard} local={view.local} online={online} reload={load}/>;
}

createRoot(root).render(<App/>);
