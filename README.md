# LocateDesk · Windows 局域网浏览器网关 / Windows LAN browser gateway

[简体中文使用说明](./README.zh-CN.md) · [English guide](#quick-start) · [下载免安装版和图解手册 / Download ZIP and illustrated guide](https://github.com/Abyilight/LocateDesk/releases/latest)

[图片和视频 / Media library](https://github.com/Abyilight/LocateDesk/tree/main/docs/media) · [产品介绍 / Overview · 0:56](https://github.com/Abyilight/LocateDesk/releases/download/v2026.12.26/LocateDesk-Overview-zh-CN.mp4) · [完整教程 / Tutorial · 2:00](https://github.com/Abyilight/LocateDesk/releases/download/v2026.12.26/LocateDesk-Tutorial-Full-zh-CN.mp4) · [性能实测 / Benchmarks](https://github.com/Abyilight/LocateDesk/blob/main/docs/performance.md)

LocateDesk 让管理员在 Windows 服务器上管理设备访问权限和网站快捷方式。用户既可以用自己的浏览器访问网站，也可以在获得授权后使用服务器上已登录的共享账号。客户端无需安装软件，也不会看到服务器桌面。

**快速开始：** 下载 `LocateDesk-win-x64.zip`，完整解压到新文件夹。在可信的局域网内运行 `Start-Server.cmd`。首次使用时，在服务器本机打开控制台显示的 **Admin** 地址并设置密码。其他设备打开 **LAN** 地址后，由管理员核对并批准访问。

GitHub 自动生成的 **Source code** 压缩包仅供开发使用，不能直接运行。

LocateDesk manages device access and website connections on a Windows server. Standard websites run in each user's own browser. For **Shared access**, an administrator signs in once in an isolated server browser. Approved devices open their own tabs in that signed-in session. There is no desktop sharing or client installation.

**Windows x64:** Download `LocateDesk-win-x64.zip` to run the app. GitHub’s **Source code** archives are for development only. See [Build and verification](#build-and-verification) to build from source.

[![共享网站操作手册 / Shared access guide](./docs/media/quickstart-en.png)](https://github.com/Abyilight/LocateDesk/tree/main/docs/media)

## Quick start

1. On Windows 10/11 x64 or a Windows Server edition with WinSQLite, extract the entire ZIP to a new folder. The portable release includes the .NET runtime. You do not need Python, Node.js or an SDK.
2. **Double-click `Start-Server.cmd` in the extracted folder** for a trusted private LAN. Keep the console window open. LocateDesk selects a private IPv4 interface with a gateway and prints the **Admin** and **LAN** addresses. The default portal port is 5180. Do not start another copy.
3. On the server, open the [admin console](http://localhost:5180/admin). Set a password of 6–128 characters for `admin`. A six-digit password is accepted. There is no default password. Initial setup is local only. Upgrades keep your password. To change it, choose **Devices → Change password**, enter your current password and the new one twice, then save. This signs out all other admin sessions.
4. On another computer, open the exact **LAN** address shown in the console or under **Devices**, e.g. `http://192.168.1.100:5180/`. Do not enter `localhost` on a different computer. Under **Devices**, verify the device name and IP, then turn on **Allow access**. Access is off by default. You can approve listed devices in advance. An unlisted device appears when it opens the portal. The portal updates automatically after approval.
5. Add websites as described below, or enter an address such as `github.com` and press Enter. **New tab** opens another independent tab. Other browsers and private windows on the same device use the same device permission, but keep separate histories.
6. Turning off **Allow access** blocks new gateway requests and cancels the device's active gateway streams. After restoring access, reopen websites from the portal. To stop the server, press Ctrl+C or close the server window.

If clients cannot connect, check that the computers are on the same LAN. If needed, allow inbound TCP **5180** for the portal and **21000–22023** for websites, restricted to LocateDesk and the trusted subnet. The launcher does not change firewall settings. This HTTP mode is for trusted LANs only; do not expose it to the internet.

**Other ways to start:** Run `.\Start-Server.cmd 8000` to change only the LAN portal port for this run. Use [Start.cmd](./Start.cmd) instead for local-only use or an explicitly configured LAN or HTTPS origin. A command-line port applies only to the current run and only to addresses in both the selected network and the configured allowed networks. It does not change saved settings, permissions or firewall rules. Quick start uses an existing HTTP interface setting and will not downgrade an HTTPS configuration. See [LAN configuration](#lan-configuration) for inbound ports.

## Websites and shortcuts

- Open **Websites → Add website**. Enter a **Website name** and a public HTTPS **Website URL**, for example `https://www.example.com/workspace`. Do not include a query string or fragment in the saved URL. Select **Add website**.
- Enabled websites appear under **Shortcuts** directly below the address bar on authorized devices. Select a card to open its saved start page, or enter its name in the address bar. Changes appear on open portal tabs automatically. If no websites are available, the shortcut section is hidden. The only built-in shortcut is the offline [Test site](#built-in-test-site).
- In **Devices**, open the device's **Settings** to rename it or change its shortcuts. By default all shortcuts, including future additions, are available. Clear **Allow all shortcuts and shared access, including future websites** to select individual sites. This setting applies to the entire device.
- In **Websites**, click the **device count** on a website card to restrict just that shortcut. By default, all devices already approved and assigned to the shortcut qualify. Clear **All eligible devices, including future approvals** and select specific devices to narrow access. Saving an empty selection keeps the shortcut private. Adding a device here never overrides a block or missing assignment in **Devices**. The selection also applies after a restart, to a replacement sign-in and to Standard mode. Removing access disconnects only that device's sessions for this shortcut.
- Renaming a device leaves its current assignments in place. If another admin tab changed the same access list while a dialog was open, a conflicting save is rejected. Close and reopen the dialog to review the latest selection before editing it again.
- If a shortcut name also looks like an address (for example, `Desk.Team`), pressing Enter shows both destinations. Select the saved shortcut or the web address. Typing the full URL also works.
- Name each account separately, even for identical URLs. A card opens its own account. For typed URLs, a unique matching origin or exact shortcut takes precedence. If several shortcuts still match, choose one instead of guessing an account. Search by name or domain in **Websites** when you have four or more entries.
- Disabling or removing a shortcut disconnects its sessions. **Shortcuts are not an allowlist**: users can still enter other addresses, including the original site URL. Unassigned visits never use a shortcut's server login.

The portal, waiting screen, sign-in page and admin console start in dark mode. The sun or moon button switches themes. Tabs in the same browser profile on the same portal origin share the saved theme. External sites retain their own appearance and language.

After an upgrade, refresh older tabs once with Ctrl+F5 if needed. Version-aware tabs reload when they detect new assets, waiting for any open settings dialog to close first.

### Shared access: sign in on the server

1. On the **server**, open [Admin console → Websites](http://localhost:5180/admin). Add the HTTPS shortcut if necessary, e.g. `https://artemis.ralota.com/pay-for-short`. Select the device count on the card to review who may use this account.
2. Click **Shared access**. Sign in to a permitted shared account in the private setup window. For Artemis, select **Continue with password**. If the website redirects or opens a sign-in popup, verify the actual hostname shown above the page. Complete sign-in and return to the main app window before selecting **Enable shared access**. No token is needed.
3. On each approved device, open the **LAN portal → Shortcuts** and click the card marked **Shared access**. Reopen old tabs from the portal. Visiting the original website directly will still use that computer's own login.

Only the local admin can publish the sign-in. Setup never reads an existing Chrome or Edge profile. One browser context belongs to one shortcut, including when several shortcuts have the same URL. Each connection has separate navigation and input. The website's account, permissions, cookies and site storage are shared **inside the server browser**. Changes to the account and signing out of the website can affect everyone. Treat access as full use of the account, not read-only access to the start page. Use a dedicated account, give access only to trusted devices and follow the website's account-sharing rules.

- **Check sign-in** is optional. After signing in, it closes the private setup tab and opens the device start page in a fresh tab with the same navigation restrictions as a client. Nothing is published. Check that the expected account and page actually appear. If the new tab is signed out, select **Try tab mode** before starting over.
- **Shared display (all websites):** Leave **Stream quality** on **Auto**. Each viewer adjusts independently to the time it takes to receive and draw a picture. **Sharp** favors legibility; **Data saver** reduces resolution and bandwidth without changing the website's layout. The server skips identical pictures, pauses capture for hidden tabs and restarts a stalled capture after page load or resize. At most two pictures can await display. Saver normally sends one at a time, reserving the second slot for the first content after a small loading screen or feedback after a click, key or scroll. Actions stay in order. **Reconnect** opens a new tab, not a replay. Verify any pending action on the website before trying it again.
- **Server rendering:** The headless browser defaults to software compositing to avoid waiting for the graphics driver to copy each picture back to the CPU. This affects Shared access only. For GPU-intensive apps or a server where CPU load is a bottleneck, set `Desk:BrowserGpuCompositing` to `true` to use the browser's own compositor choice after restart. This does not change the client browser.
- **Sign in again** opens a fresh private setup. **Replace sign-in** disconnects the old tabs and switches accounts. **Cancel** leaves the previous session alone. The gateway cannot reliably detect whether a third-party login has succeeded or expired. If devices see the site's sign-in page, renew on the server.
- When a shared tab changes size, switches hosts or opens a popup, input pauses until the first matching picture is drawn. Partial gestures and unfinished text composition are not replayed. If a private sign-in preview disconnects, close it and reopen the website card to load the latest settings. Stale preview settings cannot overwrite a newer sign-in.
- **Turn off** disconnects shared tabs, clears the browser context and Site options, and restores separate Standard sessions. Disabling or removing a site also clears the context. Blocking a device only ends its own access. These actions do not revoke the account at the provider.
- **Lifetime:** The server keeps these browser sessions in memory, not in the database. Closing the setup window after enabling, signing out of the admin console or closing all client tabs does not clear them. After a server/browser restart or re-enabling a disabled shortcut, choose **Sign in again**. Clients see **Waiting for server sign-in** until the admin is ready.
- **Requirements:** Install Edge or Chrome on the server. Extract the entire release, including the `.playwright` folder. The driver is bundled. To upgrade, stop the old gateway, extract to a new folder, carry over the server's configuration and use the same Windows account and data directory. Do not copy just the executable.
- **Compatibility:** The server streams the rendered tab over a WebSocket; use the toolbar for back, forward, reload and the mobile keyboard. The server limits viewers to six tabs per device and 32 simultaneous viewer connections. Passkeys, device-bound logins, repeated verification, JavaScript-only in-memory sessions, file transfers, audio and apps requiring several simultaneous popups may not work. Use Standard mode when independent sign-ins or native browser features are needed.
- The private setup window is local to the server. **HTTP LAN traffic, including client input and the displayed page, is unencrypted.** Use the HTTPS portal for sensitive accounts. The original website remains on HTTPS.

#### Artemis · Pay for Short

On the same **Shared access** shortcut, each tab can request quotes and choose Accept or Reject independently. Only the final confirmation after **Submit decisions** queues, in the order the gateway receives it. Keep the tab open. The next request is released only after Artemis returns matching offer IDs and decisions. No settings are required. Native sessions and other shortcuts are separate.

- **Queued** is not a submission. The gateway withdraws unsent work when it detects a disconnect, navigation, a canceled or replaced quote, expiry or the 30-second queue limit. An offer can still expire at Artemis. Closing the tab cannot undo a request already sent.
- **Submission unconfirmed** means the request may have reached Artemis. If the response is missing after 20 seconds or cannot be verified, the gateway stops the waiting requests. Check **History** before taking further action. Nothing is retried automatically. The same offer ID is blocked while pending and for five minutes after dispatch finishes within this shared session.
- The queue prevents overlapping submissions on one shortcut. It cannot keep another quote valid if Artemis invalidates it at account level.

#### Native or shared display?

For local scrolling, typing and menus choose **Native · Use my own sign-in** below an active shared shortcut. The website renders on this device using the same independent web route as entering its URL. A previous personal session on that web origin can be reused. This never receives the shared account, changes the administrator's shortcut or automatically replaces a failed shared session. Use the main **Shared access** button when you need the server login.

| Stream quality | When to use it |
| --- | --- |
| Auto | Default for general use. Adjusts quality based on actual display acknowledgements and connection conditions. |
| Ultra | Try first for live tables on a fast LAN. Prioritizes frequent changes even when the pointer is still. It can use more bandwidth and CPU. |
| Video | Optional WebRTC for continuous motion. Initial pictures, still refreshes and control remain on the authorized WebSocket. Not intended to minimize single-click latency. |
| Sharp | Keep the original high-quality text profile. |
| Data saver | Smaller pictures for slower links without reflowing the website. |
| Classic | Whole JPEGs over WebSocket, without delta encoding, for troubleshooting. |

- In shared tabs, the pulse icon beside the site name opens **Display statistics**. Socket and first picture times start at viewer connection, not the original shortcut click. Server setup, navigation and capture are components, not times to add to the first picture. A first picture can be a loading screen. Update frequency and JPEG traffic are measured locally; video does not report its bitrate here. No input or session material is recorded.
- If one computer is slow, open the panel while the problem is happening. Compare main-thread lag and decode/draw time with socket round trips, jitter and gateway dispatch. Recent timings cover up to 30 seconds. **Input ACK** measures dispatch, not a website response or confirmation. **Extra wait** is an estimate, not a separate measurement of network latency.
- **Auto** tolerates short stalls and steps quality back up when display acknowledgements improve. A visible, unfocused viewer can yield to a focused viewer on the same device. Only unsent hover positions are combined; clicks and key events are not replayed. Supported browsers can restore changed pictures in a worker.
- This browser remembers manual quality choices for this viewer origin when storage is available. Video is temporary. After sustained local display pressure, Auto can remember a lighter starting level for up to 24 hours; it keeps adapting. **Reset display settings** in the panel clears both preferences and returns to Auto.
- The WebSocket sends changes against the preceding **transmitted** JPEG when the patch saves at least 12.5%. The receiver reconstructs the exact encoded image even if it skips a draw. New views, quality changes, resumed streams and periodic full frames reset the reference. The viewer scales the display separately from the site's layout. Passive updates share a soft budget across visible tabs; input remains ordered and prioritized.
- **Video** creates a separate isolated browser publisher for rendered pictures, never the website, its storage or the desktop. It uses a one-way WebRTC video track, no external ICE servers or media relays, and needs LAN peer connectivity. The encoder and decoder prefer smooth, power-efficient codecs where the browser reports support; otherwise Chromium can use software. The optional video path still starts with captured JPEGs, not a zero-copy GPU pipeline. Hardware acceleration is not guaranteed. If connectivity or encoding fails, the viewer falls back to Ultra; changing view, resizing or hiding the page closes the track. Select Video again if needed. Private setup does not use video.
- Set `Desk:MaxVideoViewers` to 0 to disable Video or 1–8 to limit concurrent publishers (default 3, at most one per device). The publisher verifies the selected UDP endpoint against the authorized socket's device IP and the receiver's port. A proxy, a different network interface or blocked UDP can prevent Video from working. Other modes only require WebSocket. Use HTTPS for sensitive sessions, including video signaling and control.
- With an enabled Shared access shortcut, startup can prepare a sandboxed browser without opening any site. An authorized viewer document can prepare a blank tab while loading its interface. Up to four unused blanks are allowed across the server, at most one per shared context, expiring after five seconds. These are not previously used pages.

#### Compatibility by shortcut

Start with the defaults. **Site options** in the private setup toolbar applies only to this shortcut. **Apply** updates the preview; **Enable shared access** or **Replace sign-in** saves the options. Canceling leaves the previous sign-in and options unchanged. The website card shows non-default modes and can be found by its additional app domains.

| What happens | What to do |
| --- | --- |
| A provider opens a new window | The popup appears in the same viewer. Complete it normally. If the website does not close it, use **Close popup**. Sharing is disabled inside the popup. Only one popup at a time is supported. |
| A fresh tab loses the login | Use **Try tab mode**, or select **Keep tab sign-in** in Site options. The browser opens independent tabs from an empty in-memory parent so tab-scoped state can carry over. It does not replay the setup screen, opener or browsing history. Later changes to a tab's own state do not update the starting state. Check the result before enabling. |
| The app moves between different domains | Add only trusted **App domains**, e.g. `app.example.com`. Each additional domain (up to eight) is an exact HTTPS host, not a wildcard. Clients can use the account there. Never add an identity or payment provider just to sign in. Visiting a provider during private setup does not automatically approve it. |
| The saved URL always shows a login form | Enter a **Device start page** on a listed domain, e.g. `https://app.example.com/#/orders`. Use a stable URL without credentials, temporary links or query parameters. The original shortcut still starts private sign-in. The override applies to checks and shortcut launches, not to other typed paths. |

The initial setup can follow public HTTPS redirects. Once checking or sharing, navigation is restricted to the shortcut and its explicit app domains. Clicking an out-of-scope link can show a notice and leave the current document intact; a server-side redirect outside that boundary can still end the view. No setting transfers browser storage to a client or bypasses a website’s own verification.

### Built-in test site

**Local response → Tap to test** measures a click to the next local animation callback and reports the median of up to nine taps. It does not measure monitor refresh, a network round trip, a shared display or an external website. The test page uses versioned, compressed static resources. Session state and test traffic are never reused.

The first start of this version adds **Test site** under **Websites** on new installations and upgrades if no test shortcut exists and a website slot is available. An existing **Login test** becomes **Test site** in place. Custom names, disabled shortcuts, device assignments and the demo login are preserved. Devices with selected shortcuts still need the test site assigned. Removing the card is permanent across restarts; choose **Add test site** to restore it.

1. On an approved client, open **Shortcuts → Test site** and choose **Run test**. This works even when the demo account is signed out. To measure the LAN, use a different computer from the server. **Open test** on the admin card previews the page on the administrator's device if it also has access.
2. To check login synchronization, select **Sign in as demo** on the admin card. The test page shows **Signed in**, the account `demo` and the same login code as the card.
3. On the card, select **Sign out demo**. The shortcut stays available. New visits show **Signed out**. Visible test pages receive changes immediately over a same-origin WebSocket, reconnect on return and fall back to HTTP checks every 1.5 seconds if the socket is unavailable. Clients cannot change the login.

The network test uses only the granted LocateDesk site. There is no external speed service, public destination or upload test. Keep the tab in front: switching away or selecting **Stop test** cancels the measurement. Each run starts fresh. On fast connections it can transfer up to **1 GiB**.

- **HTTP latency** is the median of 35 sequential HTTP probes in seven short groups after four warm-ups. The browser times request start to first response byte, excluding JavaScript scheduling. This still includes server processing; it is not one-way delay or ICMP ping. If the browser does not expose these timestamps the page labels its less precise fallback **Browser timing**. **Jitter** is the mean absolute change between consecutive HTTP round trips.
- **WebSocket** is the median of 15 small, sequential message round trips after two warm-ups on the open test connection. This includes browser event handling, but not screen capture, image transfer, display, or any external website. No results from old runs are reused. If the socket is unavailable, the HTTP and download tests still work.
- **Download** shows the median of seven samples in Mbps (also shown in MB/s). Two concurrent streams carry uncached binary data from the server. The browser discards a warm-up sample and counts the bytes actually received across both streams over the same elapsed time. Each sample ends after about 800 ms or 120 MiB, whichever comes first. The total shown includes warm-up data. No file is saved.
- The page shows the middle 80% of latency readings (P10–P90) and the lowest and highest download samples. A wide spread triggers a warning. Try again without other transfers; if both addresses are on the server itself, the numbers mainly reflect browser and CPU performance rather than the LAN.

The server saves this test account's state per shortcut, independently of the admin session. It survives a restart. Signing out, disabling or removing the test clears the login. A new sign-in creates a new display code, not a credential. The built-in site (`https://login.locatedesk.test/`) works offline and does not copy browser cookies, expose admin credentials or change how other websites sign in.

## Device list

- When an admin opens **Devices**, the server selects a directly connected private IPv4 gateway, preferring the interface specified by `Desk:LanAddress`. If the adapter uses that gateway for DNS, the server asks it for local names (PTR records). It combines the results with the [Windows neighbor table](https://learn.microsoft.com/en-us/windows/win32/api/netioapi/nf-netioapi-getipnettable2) and browser connections. No client installation is required.
- Name queries go only to the gateway. Candidates include the local /24 or smaller subnet and known LAN neighbors on that interface, up to 512 addresses. LocateDesk does not sign in to the router or read DHCP leases. Devices without registered names, on other subnets or absent from the neighbor table may not appear. The console identifies the fallback source when gateway DNS is unavailable.
- **Online** includes the server, the current admin device, devices with active connections or recent activity and [recently reachable Windows neighbors](https://learn.microsoft.com/en-us/windows/win32/api/netioapi/ns-netioapi-mib_ipnet_row2). For other known local devices, the server tries a [fresh ARP request](https://learn.microsoft.com/en-us/windows/win32/api/netioapi/nf-netioapi-resolveipnetentry2), then a ping if necessary. It does not ping the entire subnet.
- **Offline** means there is no recent evidence of activity or reachability. A saved name or old neighbor entry alone does not count. A device may be off, asleep or isolated. Hover over its status to see the reason.
- While **Devices** is visible, status refreshes every 15 seconds. Names are cached for about two minutes. Manual refresh rechecks devices without recent activity, at most once every three seconds for status and every ten seconds for names. Admin tabs share the results. To show only the server and saved devices, set `Desk:EnableDiscovery` to `false` and restart. Only signed-in admins can view the list.
- Filter by name, IP, status or permission. Pending devices have opened the portal but have not yet been reviewed. Offline status does not change permissions. Removing a device's settings revokes access and disconnects its sessions. If it is still discoverable, it remains listed with access off.
- **Allow all** and **Block all** apply to the entire list, including the server and devices hidden by filters. Check the count before confirming. **Allow all** includes unconnected and offline devices, not future devices. **Block all** closes gateway website connections immediately without signing out admins. Both actions preserve names and shortcut selections.
- Saved devices and **Block all** are available while the first LAN check is running. **Allow all** waits for the full list. A connection alone does not trigger a system DNS lookup.

## LAN configuration

The server launcher selects a private LAN automatically. For a fixed address or HTTPS, use **Start.cmd** instead. It listens locally only until you configure it. Choose one of the following configurations in `appsettings.json` in the release folder, save and restart. On other computers, use the **LAN portal** address under **Devices**, not `localhost`.

### Option 1: Private IP on a trusted LAN

This example uses a fixed IP and allows only `192.168.1.0/24`. No DNS, certificate or client setup is required. Merge these fields into the existing `Desk` section and replace the IP and network with your own.

```json
{
  "Desk": {
    "LocalPort": 5180,
    "LanOrigin": "http://192.168.1.100:5180/",
    "LanAddress": "192.168.1.100",
    "LanNetworks": "192.168.1.0/24",
    "LanSitePortStart": 21000
  }
}
```

1. Open the [example LAN portal](http://192.168.1.100:5180/) from another computer. Approved devices go directly to a new tab. New devices see **Waiting for approval**.
2. On the server, open the [admin console](http://localhost:5180/admin), verify the device IP and enable **Allow access**. Admin sign-in and admin APIs are unavailable on the HTTP LAN address.
3. Select an enabled shortcut or type a public HTTPS address. Each site opens on its own port at the same IP. If inbound traffic is restricted, allow the selected portal TCP port (5180 in this example) and site ports (21000–22023 by default) only for the intended subnet, server address and LocateDesk executable. Do not forward them to the public internet.

HTTP mode binds to the specified private IPv4 address. If set, `LanAddress` must match the URL. Reserve the IP on the router where possible. Clear `LanOrigin` and restart without a command-line port to return to local-only mode.

**Limitations:** HTTP between the browser and gateway is unencrypted. Use it only on trusted networks, not for sensitive data. Avoid sharing the IP with other websites. Use HTTPS for a secure browser context, remote administration or a larger number of sites.

IP mode opens site ports on demand for up to 1,024 distinct origins, including shortcuts. Occupied ports reduce capacity. The server saves site-to-port mappings, not complete typed URLs. This prevents another site inheriting browser storage after a restart or shortcut removal. Avoid changing the port range. Browser cookies are not isolated by port, so the gateway does not forward this IP's browser cookies. Ordinary host cookies from upstream sites are held in memory per grant. Sites that require JavaScript access to cookies may not work.

### Option 2: HTTPS domain

This mode uses separate subdomains for the portal and upstream sites. Use a dedicated domain you control.

1. Point `desk.example.com` and `*.desk.example.com` at the server's fixed LAN IP using centralized DNS or your own domain. Client hosts files do not need editing.
2. Prepare a PFX with a private key and full chain covering both names. Clients must already trust the issuer. Keep it outside `wwwroot`. If needed, set `LOCATEDESK_PFX_PASSWORD` in the server account's environment, not in code or URLs.
3. Update the `Desk` section. Replace all sample values with your domain, path, IP and network.

```json
{
  "Desk": {
    "LocalPort": 5180,
    "LanOrigin": "https://desk.example.com",
    "LanAddress": "192.168.1.100",
    "LanNetworks": "192.168.1.0/24",
    "CertificatePath": "D:/Certificates/desk.pfx"
  }
}
```

- `LanAddress` selects the listening IP. An empty value means all interfaces; prefer the LAN IP. `LanNetworks` accepts comma-separated IPv4 and IPv6 CIDRs. Loopback is also allowed. Include any nonstandard port in the URL, e.g. `https://desk.example.com:8443`. It must differ from the local admin port.
- Allow the HTTPS TCP port (443 by default) only from the intended LAN in Windows Firewall. No external access to 5180, UDP, STUN, TURN or router port forwarding is needed. LocateDesk does not change firewall, DNS or certificate trust settings.
- Restart and check the LAN address printed in the console. Users open that URL; admins append `/admin`. Connections from the server via localhost or its own listening address share the local device permission. The two origins keep separate site sessions and histories.
- Run `LocateDesk.exe` in a console or as a Windows service named `LocateDesk`. For a service, use a dedicated low-privilege account with a profile, access to the data directory and read access to the PFX. Choose the account before first-time setup, then initialize the service through its local portal.

## Address bar and history

Authorized users can enter HTTP or HTTPS URLs. Paths, query strings and fragments are independent per tab. Do not put usernames or passwords in URLs.

If a gateway address has a reserved path, starts its path with two slashes or exceeds 4,096 characters, pressing Enter will not silently switch connections. Choose **Open directly** explicitly to use this device instead. A shortcut with an invalid legacy URL remains visible but cannot be launched. An admin can remove it and add it again with a valid address.

Select the clock to see the last 100 distinct address and shortcut combinations, newest first. Two accounts at the same address keep separate history entries. Filter by URL or website name, select an entry or use ↑/↓ and Enter. Esc closes the list. Use × to remove one entry, or **Clear all** and confirm to clear this browser's LocateDesk history without signing out.

History starts empty. It records only launches from this portal, not the browser's other history or clicks within external sites. It stays in the browser, synchronizes across tabs in the same profile and portal origin, and does not appear in the admin activity log. Ordinary URLs retain paths, queries and fragments. Recognized password and token URLs are skipped. Reopening an entry uses its original connection method and checks current permissions.

History uses IndexedDB transactions so simultaneous tabs do not overwrite each other's changes on HTTP or HTTPS. The first approved visit imports previous local history and removes entries with recognized sensitive parameter names, including encoded names. If browser storage is disabled, navigation remains available without history.

- **Through the server:** Public domain names default to HTTPS. An unlisted site gets a separate gateway subdomain or LAN port. Tabs on the same origin can reuse that browser's site state. These connections do not add admin entries, borrow tokens from other shortcuts or log the URL in the admin console. Only approve devices you trust to use the server's outbound connection.
- **Direct connection:** The user's browser opens HTTP URLs, local hosts, IP addresses and custom ports directly. For sign-in, redirect or compatibility issues, enter a URL and select **Open directly** when available. Direct access uses the client's network and original website login, not shared access. The admin console cannot disconnect a direct page.
- **Redirects:** On the IP portal, when an unlisted HTTPS site adds or removes `www.`, the gateway assigns the new host its own port and grant. Other cross-domain redirects may go directly to the destination. If the server cannot open a page, review the error, return to the portal or open the site directly.

### Performance and outbound proxy

- IP portal tabs in the same browser share a status connection to avoid exhausting HTTP connections. Browsers without SharedWorker support poll instead. Typed URLs and assigned shortcuts both redeem the per-site grant on the authorized IP portal POST, saving a second form submission. Other origins and non-HTML clients retain the single-use form handoff. Portal permissions are never cached.
- DNS is checked before opening a new proxy tunnel. Scripts and images on an existing connection do not require another lookup. Idle connections can be reused for up to five minutes unless the upstream or proxy closes them sooner.
- All external sites use the same 16 MiB initial HTTP/2 receive window, including connections through the optional local proxy. This is credit for bytes in flight, not a transfer speed or a minimum buffer before delivery. Streaming responses, downloads and interactive traffic have no gateway Mbps limit. Actual speed depends on both links, the upstream site and the client. Absolute URLs loaded directly by the browser do not pass through this connection.
- In IP mode, eligible unlisted sites can reuse public permanent homepage redirects to `www.` and public immutable images, fonts, scripts, styles and WebAssembly. The gateway subtracts upstream age before setting a browser cache lifetime. Ordinary assets have a five-minute ceiling. Public files with a content fingerprint in the filename and no query string can be reused for up to an hour; simultaneous requests for the same variant can share a successful fetch.
- The general shared cache is bounded to 32 MiB, normally 1 MiB per item and 4 MiB for fingerprinted files and versioned YouTube JS/CSS bundles. Every lookup follows authorization and distinguishes site, path, version and request header variants. Private pages, authenticated responses, byte ranges and media segments are excluded. Versioned public YouTube bundles and icons can be reused for up to one hour; anonymous public channel XML feeds and standard unsigned video thumbnails for up to five minutes. These limits never extend upstream freshness.
- A first visit still depends on the external server. Images and other third-party assets may use the client's own network.

If the server needs a local HTTP proxy, set `Desk:LocalWebProxyPort` to a trusted local port (e.g. `7897`), save and restart. LocateDesk connects only to `127.0.0.1` on the server. Clients need no proxy settings. Ordinary websites use HTTPS CONNECT. Shared service credentials bypass the proxy. The gateway checks local DNS results and website certificates; the proxy resolves destinations itself and must also limit them to public addresses. If the proxy stops, the gateway does not silently connect directly. Set the port back to `0` (default) and restart to disable it.

## Website access and compatibility

| Mode | How it works | Limitations |
| --- | --- | --- |
| Standard | Original pages run in the user's browser. Ordinary host-only site cookies can be retained. | Browser sign-ins remain independent. LocateDesk does not copy the server browser's login. |
| Shared access | Sign in once in the dedicated server browser; authorized devices open their own tabs. | See [Shared access](#shared-access-sign-in-on-the-server) for compatibility and session lifetime. |
| Advanced: service token | An optional provider-issued Bearer token, configured under the pencil icon. The gateway attaches it to upstream requests without sending the stored token to devices. | Only for providers that support it. Not required for browser sharing. Remove an existing service token before switching to browser sharing. |

- Use trusted sites and the minimum permissions required. Service tokens are encrypted with keys protected by Windows DPAPI. Never use a personal password or another browser's session as a service token. Verify that the provider does not echo authorization headers. Provider limits on concurrency, users, traffic and licensing still apply.
- In Standard mode, sites using relative paths, proxy-compatible domains and same-origin APIs or WebSockets work best. By default the gateway preserves page content, security policies and Origin, and maps same-origin redirects back to the site's gateway origin. Unlisted top-level GET requests may navigate directly to another domain. Managed shortcuts do not forward cross-origin redirects. The gateway blocks service worker registration and untrusted cross-site actions. Outbound website connections are limited to HTTPS port 443 on publicly resolved addresses.
- Except for the site-specific handling below, absolute URLs in third-party HTML and JavaScript are not rewritten. Hard-coded domains, cross-site authentication, login redirects, local storage, device binding, third-party cookies and special origin checks can affect compatibility or take a link outside the gateway. Direct traffic is outside gateway control. LocateDesk is not a universal shared-login or web-filtering tool.
- **Artemis:** Enter `artemis.ralota.com` or use a Standard shortcut. The gateway maps Artemis build assets and preload hints to the site's own gateway origin without relaxing its content security policy. Verified same-origin Inertia forms use the upstream origin; IP mode reads the site's XSRF cookie from the individual grant. On a plain HTTP LAN, encrypted browser history is unavailable and Artemis may report a history error, so full page visits replace in-app page changes. Use HTTPS for credentials and the original site for passkeys tied to its domain.
  - Standard pages warm critical script/style preload hints over a pooled connection. An initial document with no upstream activity times out after 35 seconds. Same-site Inertia redirects stay within the device grant. The gateway does not automatically retry submissions.
  - Standard and Shared access use a separate 16 MiB in-memory cache keyed by shortcut and path. Only independent anonymous HTTPS requests to the exact Artemis host for recognized versioned JS, CSS, fonts, favicon and watermark can fill it. Each encoded and decoded representation is limited to 2 MiB. Simultaneous requests can share a fill. No pages, API responses, sessions, query strings, range requests or private responses are stored. If the optimization is unavailable, requests use normal forwarding.
  - While opening a fresh private setup, the server can request the public login page's headers (anonymous HEAD, no redirects) and begin fetching up to 16 eligible static preloads. This does not run per viewer. A separate slot keeps the page's theme script from queuing behind a full batch of modules.
  - The cache honors shorter upstream freshness, subtracts age and caps reuse at one hour for versioned files or five minutes for the two graphics. Without Cache-Control it requires a strong ETag, Date and Last-Modified, using Expires or 10% of the modification age. Only the versioned LocateDesk viewer interface itself can be cached long-term; streamed pictures aren't saved.
- **YouTube and TikTok:** On the IP portal, enter `youtube.com`, `tiktok.com` or a full public video URL. The gateway can skip a homepage redirect. For unlisted public pages on the supported www origins, resource URL adjustments and a loader keep the player, thumbnails and selected CDN requests on the authorized site port. YouTube content API requests use the upstream origin. TikTok script policy changes are limited to the corresponding local resource paths and loader hash. The IP portal still uses HTTP to the client.
- **YouTube home:** A signed-out YouTube homepage can show only “Try searching to get started”. When this empty state appears on an unlisted YouTube site opened through the IP portal, a separate **Public videos · via LocateDesk** section shows up to 12 watch links from the public YouTube, NASA and TED channel feeds. If the document already confirms that the home feed is empty, the first cards can appear while the desktop app is starting. The app reuses those cards and the selected filter when ready. They disappear when YouTube supplies its own videos. Filtering is local; the section does not perform searches, autoplay videos or use anyone's viewing history. The original search box still works if feeds are unavailable. Direct visits to `https://www.youtube.com/` outside the portal are unchanged.
- **YouTube playback:** Search or paste a public watch URL or `youtu.be/<video-id>` link. On supported desktop pages, search results and public video cards use YouTube's in-page watch navigation instead of reloading the whole site. Before the app is ready, the cards still work as normal links. The gateway starts connections for thumbnails, icons and the player dependency while waiting for the page, defers external font styles, and gives navigation and playback requests priority over icons. The player-selected CDN can warm up via an empty GET to the validated host without cookies or a signed video URL. LocateDesk does not set an Mbps or playback-quality cap. The browser schedules requests without a separate icon queue. The upstream HTTP/2 window controls bytes in flight, not bytes per second, and the 25-second video timeout measures inactivity, not playback duration. Actual throughput depends on the LAN, server uplink, configured proxy, CDN and player demand. The gateway keeps selected YouTube guest cookies within the browser grant; it does not forward them to player CDNs, static bundles or public channel feeds. If playback stops despite a working first frame, compare the same video on YouTube using the server's connection. A successful HTTP response can carry player control data rather than playable video.
- TikTok's `ttwid` and `tt_chain_token` visitor playback cookies are held only within the corresponding grant and sent only to the intended site and eligible playback hosts, not other CDNs or devices. Eligible public, versioned scripts and styles can use the bounded asset cache. Sign-in, verification, regional restrictions and visitor recommendations remain under the provider's control. If Explore has no recommendations, try a full public video URL.
- For a new site, test the homepage, assets, links, forms, reloads and live updates on a restricted device. Use a second device to check shared identity and independent input, then test revocation. Use a provider's test environment for important writes.
- The `ISiteAdapter` interface allows a future custom UI backed by an official site API while reusing access and disconnection controls. The current gateway does not replace third-party websites with custom screens.

## Data and session lifetime

- Device permissions use the source IP seen by the server, not forwarded headers, browser names or client-reported addresses. A different browser, private window or cleared cookies do not change device permissions. On a directly connected IPv4 LAN, the server also binds a device to its MAC address when available in the Windows neighbor table. An unverifiable existing binding denies access. A changed adapter at the same IP triggers a new approval request.
- Use a trusted LAN with distinct device IPs. Without a MAC address, e.g. for DNS-only entries, routed subnets or IPv6, the IP is the only identifier, not hardware authentication. Devices behind a proxy or NAT may share permissions. Reserve DHCP addresses where possible. Disable the old IP and verify the new one after an address change.
- During migration, legacy permissions from the same source IP are merged, including local IPv4 and IPv6 loopback. An explicit denial takes priority. Otherwise existing approvals are preserved, with the intersection of any different shortcut restrictions. Original records are retained for rollback and not imported twice.
- Admin sessions last eight hours. Each launch uses a single-use, site-bound handoff valid for 30 seconds. Site grants last 24 hours. Restarting preserves device approvals and website settings, but admins must sign in again and users must reopen sites from the portal. Already loaded pages are not remotely erased.
- Data defaults to `%LOCALAPPDATA%\LocateDesk` under the server account. Use `Desk__DataDirectory` for a dedicated absolute path. Stop the server before backing up the SQLite database and `keys` directory together. Keys are tied to the original Windows account and environment. Plan to reconfigure protected credentials when changing machines or accounts. Keep data and certificates out of the web root. The activity log retains 2,000 entries; the console shows the latest 100.

## Build and verification

Development requires the .NET 10 SDK, Node.js and npm. Browser tests use Chrome by default; set `LD_TEST_BROWSER=msedge` to use Edge. End users do not need development tools.

- **Without starting a server:** With dependencies installed, run `npm.cmd --prefix web run test:offline` and `dotnet run --project tests -c Release --no-restore -- --offline`. The UI tests use in-memory pages, mock messages and browser storage. The .NET checks use temporary data, simulated transports and an offline browser; they do not start the gateway or bind a listener. These checks also run as part of the full verification below.
- `Build.cmd` type-checks and bundles the frontend, builds .NET and produces a self-contained Windows x64 folder and ZIP in `release`. Stop any instance using the same release executable first. Rebuilding preserves the existing release folder's settings. The ZIP always uses the clean distribution settings. The build checks the installed runtime and portal against the ZIP.
- The source-tree `Start.cmd` prefers `release/LocateDesk`. If that folder is outdated, it can launch a side-by-side `release/LocateDesk-YYYYMMDD` or `release/LocateDesk-YYYYMMDD-HHmm` installation whose runtime, browser driver and portal match the ZIP and whose settings match the original folder. If the ZIP is present but no installation can be verified, it stops instead of starting an older version. It never extracts over a running server or switches a live process. An extracted release's own launcher always uses its adjacent executable.
- Set `LD_TEST_PORTAL=1` for the isolated first-use, many-tab, simultaneous permission edit and shortcut/address selection checks. These run automatically in `Verify.cmd`.
- `Verify.cmd` builds and then runs isolated tests against the release. Coverage includes device isolation and migration across 20 simulated addresses, a temporary HTTPS certificate, HTTP/2, 20 clients with ten WSS streams each, revocation, restart, two user browsers and an admin browser. It also checks shortcut visibility, permissions, live updates and mobile layouts. Local test sites are supplied by the test harness only and are not packaged. Default tests use loopback without installing certificates or signing in to external sites. Performance figures exclude physical LAN latency, browser rendering and public site response time.
- The IP portal test defaults to `127.0.0.1:5195`. For an actual private IP, set `$env:LD_TEST_IP="192.168.1.100"` in PowerShell and run `npm.cmd --prefix web test`. This uses isolated data, port 5194 and a /32 limited to the server. Set `$env:LD_TEST_QUICK_PORT="8000"` as well to test interface selection and a custom portal port.
- Combine `LD_TEST_IP` and `LD_TEST_PUBLIC=1` to test Google, Baidu and GitHub through the IP address bar and check their gateway ports. Set `Desk__LocalWebProxyPort` if the test environment needs a proxy.
- Set `LD_TEST_ARTEMIS=1` for just the public Artemis browser check on localhost and, if set, `LD_TEST_IP`. It checks assets, password form visibility, the reset page link and reloads without submitting an Artemis form. Use a private LAN IP to exercise full-page navigation outside a secure browser context.
- Set `LD_TEST_SHARED=1` to exercise private setup, redirect sign-in, tab-only storage, same-URL account selection, separate website/device permissions and live revocation against offline fixtures. Add `LD_TEST_ARTEMIS=1` to inspect only the public Artemis sign-in in the server browser as well. No external credentials are used.
  - The offline Artemis fixture simulates ordered WebSocket delivery at 100/8/2/0.75 Mbps and 10/80/180/320 ms round-trip delay. It measures click-to-visible feedback on a changing table, not website or transaction latency. Set `LD_TEST_ARTEMIS_LATENCY=1` for seven clicks per profile and two 21-click unshaped pointer-to-canvas measurements. It also checks live bandwidth changes, background/resume, scaling, typing, touch and disconnect/reconnect. These tests do not shape traffic to the public website.
  - The extended run repeats both sizes with the background feed stopped after the table renders. It reports medians, P90 and P95, checks delta and Classic frames and verifies wheel input. Add `LD_TEST_VIDEO=1` to exercise actual WebRTC playback, per-device limits, fallback, resize and revocation. This optional test requires local peer connectivity between the test browsers and never uses a remote signaling service.
- Combine `LD_TEST_IP` and `LD_TEST_MEDIA=1` to test YouTube search and thumbnails, TikTok Explore and resource revocation. Add `LD_TEST_PLAYBACK=1` to check actual public video playback. These optional tests use the internet and depend on provider content and visitor access.
- Set `LD_TEST_YOUTUBE=1` instead of `LD_TEST_MEDIA` for YouTube alone with Google Fonts stalled on the client. This checks home video links and thumbnails before searching. With `LD_TEST_PLAYBACK=1`, it checks in-page playback from search results without a document reload, a short link, a video response on the authorized gateway port and several seconds of decoded frames. This is a startup check, not a long-play or seeking guarantee.
- Default discovery tests use simulated gateway data. Set `LD_TEST_DISCOVERY=1` for isolated server tests against the local gateway; output includes the source and counts, not device names. With `LD_TEST_IP` unset, use `$env:LD_TEST_LAN_UI="1"` and `npm.cmd --prefix web test` to check the live device list in a browser on port 5194 with isolated data and no production password changes. The optional `LD_TEST_PUBLIC=1` checks include an unlisted GitHub homepage and a configured HTTPBin shortcut.
