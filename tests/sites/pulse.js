const el = id => document.getElementById(id);
const canvas = document.querySelector("canvas");
const ctx = canvas.getContext("2d");
const points = [];
let paused = false;
el("pause").onclick = () => {
  paused = !paused;
  el("pause").textContent = paused ? "Resume chart" : "Pause chart";
};
fetch("/identity").then(r => r.json()).then(d => { el("team").textContent = "Team " + d.team; });
const stream = new WebSocket((location.protocol === "https:" ? "wss:" : "ws:") + "//" + location.host + "/live");
stream.onopen = () => { el("status").textContent = "● WebSocket connected"; };
stream.onclose = () => {
  el("status").textContent = "Disconnected. Reopen this site from the portal.";
  el("value").textContent = "—";
  ctx.clearRect(0, 0, 1000, 310);
  el("pause").disabled = true;
};
stream.onmessage = event => {
  const tick = JSON.parse(event.data);
  el("count").textContent = "Received " + tick.seq + " samples";
  if (paused) return;
  el("value").textContent = tick.value.toFixed(2);
  points.push(tick.value);
  if (points.length > 200) points.shift();
  ctx.clearRect(0, 0, 1000, 310);
  ctx.beginPath();
  for(let y=5; y<310; y+=50){ ctx.moveTo(0,y); ctx.lineTo(1000,y); }
  ctx.strokeStyle = "#2a4056"; ctx.lineWidth = 1.5; ctx.stroke();
  ctx.beginPath();
  points.forEach((v,i) => ctx.lineTo(i*5, 155-(v-50)*4));
  ctx.lineWidth = 3; ctx.strokeStyle = "#4feaca"; ctx.stroke();
};
