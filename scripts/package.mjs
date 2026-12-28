import { copyFileSync, existsSync, mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { execFileSync } from "node:child_process";
import { basename, join } from "node:path";

// Package only the known publish outputs. Never zip a live server directory,
// the operator's certificate, custom settings, application data or tests.
const source = ".local/staging";
const output = "release/LocateDesk";
const read = file => readFileSync(file, "utf8");
const assets = JSON.parse(read("Gateway/obj/project.assets.json"));
const licenses = [
  "React, React DOM, Scheduler", read("web/node_modules/react/LICENSE"),
  "Lucide", read("web/node_modules/lucide-react/LICENSE"),
  "SQLitePCLRaw (Copyright 2014-2024 SourceGear, LLC), DnsClient.NET (Copyright 2024 Michael Conrad)",
  read("web/node_modules/playwright/LICENSE"),
  "YARP, Microsoft.Data.Sqlite and other Microsoft .NET components (MIT, Copyright Microsoft Corporation)"
];
for (const dep of assets.project.frameworks["net10.0"].downloadDependencies) {
  if (!dep.name.match(/^Microsoft\.(AspNetCore|NETCore)\.App\.Runtime\.win-x64$/i)) continue;
  const version = dep.version.slice(1).split(",")[0];
  for (const folder of Object.keys(assets.packageFolders)) {
    const path = join(folder, dep.name.toLowerCase(), version);
    if (!existsSync(path)) continue;
    licenses.push(dep.name, read(join(path, "LICENSE.txt")), read(join(path, "THIRD-PARTY-NOTICES.txt")));
    break;
  }
}
writeFileSync(join(source, "NOTICES.txt"), licenses.join("\n\n"));
const files = ["LocateDesk.exe", "appsettings.json", "LocateDesk.staticwebassets.endpoints.json",
  "NOTICES.txt"];
// Only include the Win64 driver and its package manifest files from the
// locked NuGet dependency, not other contents of the build directory.
const playwright = Object.entries(assets.libraries).find(([name]) => name.startsWith("Microsoft.Playwright/"))[1];
files.push(...playwright.files.filter(name =>
  name.startsWith(".playwright/package/") || name === ".playwright/node/LICENSE" ||
  name === ".playwright/node/win32_x64/node.exe"));
for (const path of ["Start.cmd", "scripts/Start-Server.cmd", "README.md", "README.zh-CN.md"]) {
  const name = basename(path);
  copyFileSync(path, join(source, name));
  files.push(name);
}
// Keep both README previews available offline without bundling the full gallery.
mkdirSync(join(source, "docs/media"), { recursive: true });
for (const path of ["docs/media/quickstart-en.png", "docs/media/quickstart-zh-CN.png"]) {
  copyFileSync(path, join(source, path));
  files.push(path);
}
for (const path of ["desk.svg", "index.html", "symbol.svg", "events.js", "assets/app.js", "assets/app.css",
  "assets/app.js.LEGAL.txt", "assets/viewer.js", "assets/viewer.js.LEGAL.txt", "assets/display-worker.js"])
  for (const ext of ["", ".br", ".gz"]) files.push("wwwroot/" + path + ext);

for (const name of files) {
  const target = join(output, name);
  if (name === "appsettings.json" && existsSync(target)) continue;
  mkdirSync(join(target, ".."), { recursive: true });
  copyFileSync(join(source, name), target);
}
execFileSync("tar.exe", ["-a", "-cf", "release/LocateDesk-win-x64.zip", "-C", source, ...files]);
