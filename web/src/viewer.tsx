import { createRoot } from "react-dom/client";
import { BrowserView } from "./browser-view";

// The viewer never needs the portal, admin console, network scanner or history.
const root = document.getElementById("root")!;
const { portal, host, name } = root.dataset;
if (portal && host) createRoot(root).render(<BrowserView portal={portal} host={host} name={name ?? host}/>);
