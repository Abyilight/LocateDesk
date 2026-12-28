import { execFileSync, spawn } from "node:child_process";
import { createHash } from "node:crypto";
import { once } from "node:events";
import { createReadStream, existsSync, readdirSync, readFileSync } from "node:fs";

// Compare the installed runtime and portal with the distribution, not the
// operator's appsettings.json. Read ZIP members without extracting over a server.
async function hash(stream) {
  const digest = createHash("sha256");
  for await (const chunk of stream) digest.update(chunk);
  return digest.digest("hex");
}

const zip = "release/LocateDesk-win-x64.zip";
const expected = new Map();
async function packagedHash(...files) {
  const key = files.join(" ");
  if (expected.has(key)) return expected.get(key);
  const tar = spawn("tar.exe", ["-xOf", zip, ...files], { windowsHide: true });
  const [[code], digest] = await Promise.all([once(tar, "close"), hash(tar.stdout)]);
  if (code !== 0) throw new Error("Cannot read ZIP members: " + key);
  expected.set(key, digest);
  return digest;
}

// tar -xO streams matching members in archive order. Use the same order
// locally, so all viewer encodings and driver modules take one extraction,
// not a separate process per file. Never resolve arbitrary paths from a ZIP.
const resources = execFileSync("tar.exe", ["-tf", zip], { encoding: "utf8", windowsHide: true })
  .split(/\r?\n/).filter(file => !file.endsWith("/") &&
    (file.startsWith("wwwroot/") || file.startsWith(".playwright/package/")));
if (resources.some(file => !/^[\w./-]+$/.test(file) || file.split("/").includes("..")))
  throw new Error("Invalid resource path in release ZIP.");
for (const path of ["index.html", "desk.svg", "symbol.svg", "events.js", "assets/app.js",
  "assets/app.css", "assets/viewer.js", "assets/display-worker.js"])
  for (const ext of ["", ".br", ".gz"])
    if (!resources.includes("wwwroot/" + path + ext)) throw new Error("Missing ZIP asset: " + path + ext);
for (const path of ["package.json", "cli.js"])
  if (!resources.includes(".playwright/package/" + path)) throw new Error("Missing ZIP driver file: " + path);

async function matches(folder) {
  const root = "release/" + folder + "/";
  for (const file of ["LocateDesk.exe", "LocateDesk.staticwebassets.endpoints.json", ".playwright/node/win32_x64/node.exe"]) {
    const installed = root + file;
    if (!existsSync(installed) || await hash(createReadStream(installed)) !== await packagedHash(file)) return false;
  }
  const digest = createHash("sha256");
  for (const file of resources) {
    if (!existsSync(root + file)) return false;
    digest.update(readFileSync(root + file));
  }
  return digest.digest("hex") === await packagedHash("wwwroot", ".playwright/package");
}

// The build must verify the canonical folder. Only the source launcher can
// select a side-by-side install, and only with the same local configuration.
const select = process.argv.includes("--select");
let folder = await matches("LocateDesk") ? "LocateDesk" : null;
if (!folder && select) {
  const settings = readFileSync("release/LocateDesk/appsettings.json");
  const candidates = readdirSync("release", { withFileTypes: true })
    .filter(d => d.isDirectory() && /^LocateDesk-\d{8}(?:-\d{4})?$/.test(d.name)).map(d => d.name).sort().reverse();
  for (const name of candidates) {
    const path = "release/" + name + "/appsettings.json";
    if (existsSync(path) && settings.equals(readFileSync(path)) && await matches(name)) {
      folder = name;
      break;
    }
  }
}
if (!folder) {
  console.error("Release folder and ZIP do not match.");
  process.exitCode = 1;
} else if (select) {
  console.log(folder);
}
