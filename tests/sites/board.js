const el = id => document.getElementById(id);
fetch("/identity").then(r => r.json()).then(d => { el("team").textContent = "Team " + d.team; });
const feed = new EventSource("/feed");
feed.onmessage = e => {
  el("status").textContent = "● SSE connected";
  el("send").disabled = false;
  const notes = JSON.parse(e.data);
  el("notes").replaceChildren(...notes.map(note => {
    const item = document.createElement("article");
    const time = document.createElement("small");
    time.textContent = new Date(note.Time).toLocaleTimeString();
    item.append(time, document.createTextNode(note.Text));
    return item;
  }));
  if (!notes.length) el("notes").textContent = "No notes yet";
};
feed.onerror = () => {
  el("status").textContent = "Disconnected. Reopen this site from the portal.";
  el("send").disabled = true;
  el("notes").replaceChildren();
};
document.querySelector("form").onsubmit = async e => {
  e.preventDefault();
  const text = el("draft").value.trim();
  if (!text) return;
  el("send").disabled = true;
  try {
    const response = await fetch("/notes", { method: "POST", headers: {"Content-Type":"application/json"}, body: JSON.stringify({ text }) });
    if (!response.ok) throw new Error();
    el("draft").value = "";
  } catch { el("status").textContent = "Could not post. Check your access and connection."; }
  finally { el("send").disabled = feed.readyState !== EventSource.OPEN; }
};
