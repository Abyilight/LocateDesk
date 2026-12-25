import { defineConfig } from "@playwright/test";
import { randomUUID } from "node:crypto";
import { resolve } from "node:path";

const baseURL = "http://localhost:5194";
const liveInventory = process.env.LD_TEST_LAN_UI === "1";
const ip = process.env.LD_TEST_IP ?? (process.env.LD_TEST_SHARED === "1" ? "127.0.0.1" : undefined);
const quickPort = ip && process.env.LD_TEST_QUICK_PORT;
const ipPortal = ip && !quickPort ? "http://" + ip + (ip === "127.0.0.1" ? ":5195" : ":5194") : "";
export default defineConfig({
  testDir: "./tests",
  testMatch: process.env.LD_TEST_SHARED === "1" ? "**/shared.spec.mjs" :
    process.env.LD_TEST_ARTEMIS === "1" ? "**/artemis.spec.mjs" :
    process.env.LD_TEST_PORTAL === "1" ? "**/portal.spec.mjs" :
    ip ? "**/ip.spec.mjs" : liveInventory ? "**/lan.spec.mjs" : ["**/desk.spec.mjs", "**/youtube.spec.mjs"],
  workers: 1, retries: 0, timeout: 45_000,
  outputDir: ip ? "../.local/ip-results" : liveInventory ? "../.local/lan-results" : "../.local/results",
  use: {
    baseURL, channel: process.env.LD_TEST_BROWSER ?? "chrome", headless: true,
    viewport: { width: 1380, height: 850 }, locale: "en-US",
    launchOptions: { args: ["--no-proxy-server"] }
  },
  webServer: {
    command: (process.env.LD_TEST_RELEASE === "1" ? "..\\release\\LocateDesk\\LocateDesk.exe" : "dotnet ../Gateway/bin/Release/net10.0/LocateDesk.dll")
      + (quickPort ? " " + Number(quickPort) : ""),
    env: { Desk__LocalPort: "5194", Desk__LanOrigin: ipPortal, Desk__LanAddress: quickPort ? "" : ip ?? "",
      Desk__LanNetworks: (ip ?? "127.0.0.1") + "/32", Desk__LanSitePortStart: "24000",
      LD_TEST_SITES: resolve("../tests/sites"), Desk__EnableDiscovery: String(liveInventory && !ip),
      Desk__DataDirectory: resolve("../.local", "ui-" + randomUUID()) },
    url: baseURL + "/api/admin", reuseExistingServer: false,
    timeout: 20_000
  }
});
