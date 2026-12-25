import { spawn } from "node:child_process";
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

const expected = new Map();
async function packagedHash(file) {
  if (expected.has(file)) return expected.get(file);
  const tar = spawn("tar.exe", ["-xOf", "release/LocateDesk-win-x64.zip", file], { windowsHide: true });
  const [[code], digest] = await Promise.all([once(tar, "close"), hash(tar.stdout)]);
  if (code !== 0) throw new Error("Cannot read ZIP member: " + file);
  expected.set(file, digest);
  return digest;
}

async function matches(folder) {
  for (const file of ["LocateDesk.exe", "LocateDesk.staticwebassets.endpoints.json", "wwwroot/events.js",
    "wwwroot/assets/app.js", "wwwroot/assets/app.css", "wwwroot/assets/viewer.js", ".playwright/package/package.json"]) {
    const installed = "release/" + folder + "/" + file;
    if (!existsSync(installed) || await hash(createReadStream(installed)) !== await packagedHash(file)) return false;
  }
  return true;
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
