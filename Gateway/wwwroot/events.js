// Separate admin and client streams, not one per tab. Only refresh
// signals are shared: every tab still requests its own authorized view.
const admin = new URL(self.location.href).searchParams.get("admin") === "1";
const updates = new BroadcastChannel(admin ? "locatedesk-admin-events" : "locatedesk-client-events");
let events;
self.onconnect = ({ ports: [port] }) => {
  // A new sign-in can rejoin a worker whose old stream received a 401.
  if (!events || events.readyState === EventSource.CLOSED) {
    events = new EventSource(admin ? "/api/events?admin=1" : "/api/events");
    events.onmessage = () => updates.postMessage("refresh");
    events.onerror = () => updates.postMessage("offline");
  }
  // Cover changes between a new tab's initial read and joining this worker.
  if (events.readyState === EventSource.OPEN) port.postMessage("refresh");
};
