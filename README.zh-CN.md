# LocateDesk · Windows 局域网浏览器网关

**简体中文** · [English](./README.md) · [下载免安装版和图解手册](https://github.com/Abyilight/LocateDesk/releases/latest)

[全部图片和视频](https://github.com/Abyilight/LocateDesk/tree/main/docs/media) · [产品介绍 · 56 秒](https://github.com/Abyilight/LocateDesk/releases/download/v2026.12.26/LocateDesk-Overview-zh-CN.mp4) · [完整教程 · 2 分钟](https://github.com/Abyilight/LocateDesk/releases/download/v2026.12.26/LocateDesk-Tutorial-Full-zh-CN.mp4) · [性能实测](https://github.com/Abyilight/LocateDesk/blob/main/docs/performance.md)

LocateDesk 让管理员在一台 Windows 服务器上管理局域网内的设备和网站访问权限。客户端只需要浏览器。普通网站使用各自的登录状态；共享网站使用服务器上已登录的账号，每台设备可以独立打开标签页。客户端看不到服务器桌面。

[![共享网站操作手册](./docs/media/quickstart-zh-CN.png)](https://github.com/Abyilight/LocateDesk/tree/main/docs/media)

## 首次启动

1. 下载 **LocateDesk-win-x64.zip**，完整解压到 Windows 10/11 x64 或带有 WinSQLite 的 Windows Server 的新文件夹。请保留隐藏的 `.playwright` 文件夹。免安装版自带 .NET 运行环境，无需另装开发工具。GitHub 自动生成的 **Source code** 压缩包不是免安装版。
2. 在可信的局域网内双击 **Start-Server.cmd**，保持窗口打开。控制台会显示 **Admin**（管理地址）和 **LAN**（局域网入口）。只想在本机使用时，在未配置局域网地址的情况下运行 **Start.cmd**。
3. 在服务器本机打开 **Admin** 地址，默认为 [http://localhost:5180/admin](http://localhost:5180/admin)。首次使用时为 `admin` 设置 6 至 128 个字符的密码。没有默认密码。更改密码请进入 **Devices → Change password**，其他管理会话将退出。
4. 在另一台电脑或手机上打开控制台显示的 **LAN** 地址，例如 `http://192.168.1.100:5180/`。不要在客户端输入 `localhost`，它指向客户端自己。
5. 在管理页面的 **Devices** 中核对设备名称和 IP 地址，打开 **Allow access**。新设备默认无权访问，通过后等待页面会自动更新。关闭该开关可中断该设备的连接；重新授权后需要从入口重新打开网站。

**默认 HTTP 连接不加密。** 仅在可信的局域网内使用，不要将端口转发到公网。涉及敏感信息时请配置 HTTPS。关闭控制台或按 Ctrl+C 可停止服务。

## 添加网站并分配权限

进入 **Websites → Add website**，填写名称和公开的 HTTPS 地址，不要在保存的地址里加入查询参数、片段、账号或密码。保存后，在网站卡片上点击设备数量，选择允许使用该快捷方式的设备。没有分配设备时，快捷方式保持私有。

设备访问权限和网站分配需要同时生效。网站快捷方式不是网址白名单；已获授权的用户仍然可以在地址栏输入其他网址。手动输入原网站地址不会自动获得服务器上的共享登录状态。

| 需要做什么 | 操作 |
| --- | --- |
| 每个人使用自己的账号 | 使用普通模式 **Standard**，各自在浏览器里登录。 |
| 多台设备使用同一个账号 | 由本机管理员配置 **Shared access**，客户端从 **Shortcuts** 打开相应卡片。 |
| 同一网站使用不同账号 | 为每个账号创建单独的快捷方式，使用不同名称，分别分配设备。 |
| 暂时停止某台设备访问 | 在 **Devices** 中关闭该设备的 **Allow access**，不影响其他设备。 |

## 共享登录

服务器需要安装 Edge 或 Chrome。请使用允许共享的专用账号，只将权限授予可信设备。**能使用共享账号的设备可以执行该账号允许的操作，并非只读。** 修改账号信息或从网站退出可能会影响其他使用者。

1. 在服务器本机进入 **Websites**，选择网站卡片上的 **Shared access**。在独立的设置窗口中登录。登录页面跳转或弹出窗口时，先核对实际域名，再输入凭据。
2. 返回应用主窗口。可用 **Check sign-in** 在新标签页验证登录状态；验证不会立即向设备开放账号。确认账号和页面正确后，选择 **Enable shared access**。
3. 客户端从入口的 **Shortcuts** 选择带 **Shared access** 标记的卡片。已打开的旧标签页需要重新从入口打开。
4. 登录失效或服务器重启后，使用 **Sign in again** 重新登录。**Replace sign-in** 会中断旧连接并切换账号，**Cancel** 则保留原会话。**Turn off** 会结束共享并恢复普通模式，不会在网站服务商处撤销账号。

**测试方法：** 在获准设备上进入 **Shortcuts → Test site → Run test**，不必使用真实账号。若要验证登录同步，在管理员的网站卡片上选择 **Sign in as demo**，检查客户端是否显示同一登录码。测量真实局域网延迟时，请使用另一台电脑作为客户端。

### Artemis · Pay for Short

同一 **Shared access** 快捷方式下，各台电脑仍可独立询价、选择 Accept 或 Reject。只有点击 **Submit decisions** 后的最终确认会按服务器收到请求的顺序排队。请保持页面打开。服务器核对上一笔返回的报价编号和决定后，才会放行下一笔。无需额外配置。个人登录和其他快捷方式不共用此队列。

- **Queued** 表示还没发出。服务器检测到离开页面、断线、取消或重新询价、报价过期或等待超过 30 秒时，会撤回未发出的请求。报价也可能在到达 Artemis 时过期。关闭页面不能撤销已发出的请求。
- **Submission unconfirmed** 表示请求可能已经送达。20 秒未收到完整回复或回复无法核对时，服务器会停止后续排队请求。请先查 **History**，系统不会自动重发。同一共享会话中，排队或发送中的报价编号不能重复提交，发送结束后还会保护 5 分钟。
- 排队能避免同一快捷方式同时提交，但如果 Artemis 在账号层面让其他报价失效，队列不能恢复这些报价。

### 画质和连接

通常选择 **Auto**。快速局域网中的实时表格可以试用 **Ultra**；需要清晰文字时使用 **Sharp**；带宽不足时选择 **Data saver**。**Video** 适合连续动态画面，**Classic** 适合排查显示问题。**Reconnect** 会打开新的标签页，不会重放操作。重新提交之前，请先核对网站是否已处理上一次操作。

- 如果只有个别电脑卡顿，在卡顿时点击网站名称旁的脉搏图标，打开 **Display statistics**。对比最近 30 秒内的主线程停顿、解码绘制耗时、连接往返时间、抖动及网关处理耗时。**Input ACK** 仅表示操作已分发，不代表网站已确认。**Extra wait** 为估计值，不能单独当作网络延迟。
- **Auto** 能容忍短暂停顿，显示回报变快后逐级恢复画质。同一设备上其他可见但未聚焦的共享窗口可为当前窗口让出刷新资源。只合并尚未发出的悬停位置，不重放点击或按键。支持的浏览器可在后台线程还原差分画面。
- 在允许本地存储时，当前浏览器会按共享页面来源记住手动画质，**Video** 仅本次有效。持续出现本机显示压力时，Auto 可记住较轻的起始档位，最长 24 小时，随后仍会动态调整。面板中的 **Reset display settings** 会清除两项偏好并回到 Auto。

## 局域网配置与排查

更改设置前先停止服务。固定 IP 或 HTTPS 模式请修改解压目录中 `appsettings.json` 的 `Desk` 部分，然后用 **Start.cmd** 启动。以下示例值需要按实际网络替换。

- **固定 IP：** 将 `LanOrigin` 设为 `http://192.168.1.100:5180/`，`LanAddress` 设为 `192.168.1.100`，`LanNetworks` 设为 `192.168.1.0/24`。建议在路由器上保留服务器地址。
- **HTTPS：** 使用专用域名，将入口域名和通配符子域名指向服务器。配置覆盖两者、客户端信任的 PFX 证书，将证书放在网站根目录之外。通过 `CertificatePath` 指定路径，密码使用服务器账号的环境变量 `LOCATEDESK_PFX_PASSWORD`。详见[英文配置示例](./README.md#option-2-https-domain)。
- **入口无法打开：** 核对客户端与服务器是否在同一局域网、控制台显示的地址是否正确、服务是否仍在运行。HTTP 模式下，按需仅对可信子网和 LocateDesk 放行 TCP 5180 及网站端口 21000–22023。HTTPS 模式通常只需放行 TCP 443。程序不会自动修改防火墙。
- **一直等待批准：** 确认设备当前 IP 和权限；更换网卡或 IP 后可能需要重新批准。能打开入口但看不到某个网站时，请检查网站是否启用以及设备是否已分配。
- **等待服务器登录：** 检查服务器浏览器是否可用，并在服务器本机重新登录共享账号。

## 数据、备份与升级

访问权限取决于服务器看到的设备 IP，在可用时还会核对网卡地址。无痕窗口不能绕过设备限制。通过同一代理或 NAT 连接的设备可能共享权限。入口访问历史保存在用户自己的浏览器中，最多显示 100 条，可通过时钟图标查看或清除。

服务器数据默认保存在运行账号的 `%LOCALAPPDATA%\LocateDesk`，也可通过 `Desk__DataDirectory` 指定绝对路径。备份前请停止服务，将 SQLite 数据库与 `keys` 目录一起备份。密钥与原 Windows 账号和环境相关，迁移后可能需要重新配置凭据。

升级时先停止旧服务，将新版完整解压到新文件夹，保留所需配置并使用原 Windows 账号和数据目录。不要只替换可执行文件。设备授权和网站设置会保留，但管理员及共享账号需要重新登录。客户端如仍显示旧界面，按 Ctrl+F5 刷新。

换到另一台服务器时，请核对新主机的局域网地址和允许访问的网段。不要照搬旧主机的本地代理端口；仅当新主机上运行了相应代理时才配置。请从新入口重新打开快捷方式，网站端口不一定和旧主机相同。

## 从源代码构建与验证

开发环境需要 .NET 10 SDK、Node.js 和 npm。在项目根目录运行以下命令：

| 命令 | 用途 |
| --- | --- |
| `Build.cmd` | 检查前端类型，构建并打包 Windows x64 版本，输出到 `release`。 |
| `Start.cmd` | 从源码目录启动本机版本；缺少可执行文件时先构建。如果存在发布 ZIP 但无法核对到匹配版本，会停止并提示，而不是启动旧版。 |
| `Verify.cmd` | 构建并执行离线检查、服务端测试和浏览器测试。默认使用 Chrome；使用 Edge 时将 `LD_TEST_BROWSER` 设为 `msedge`。 |

更多技术细节请参阅[网站兼容性](./README.md#website-access-and-compatibility)、[网络与代理](./README.md#performance-and-outbound-proxy)和[测试选项](./README.md#build-and-verification)。
