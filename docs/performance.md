# 共享画面性能实测 / Shared display benchmarks

**2026-12-25 · Windows x64 · Chrome · Auto**

以下是当日的离线测试记录，不是最新版的重新测试。浏览器和网关在同一台电脑上运行，使用[模拟表格](../tests/sites/artemis.html)。这些数字反映画面响应，不代表真实网站、报价或订单的处理速度。

These historical measurements used a local gateway and Chrome on the same PC with a [synthetic table](../tests/sites/artemis.html). They are not a retest of the latest release or a measure of live websites, quotes or order processing.

## 点击到画面变化 / Click to visible change

每组 21 次，从按下按钮到客户端画布出现正确颜色。动态表格每 35 毫秒重绘一次；静态表格只改变指示灯。计时包含读取像素的开销，不含显示器扫描时间。

Each row covers 21 clicks, measured from button press to the expected pixel color on the client canvas. The active table repainted every 35 ms; the idle table changed only the indicator. Pixel reads are included, physical display scanout is not.

| 场景 / Scenario | 基线 / Baseline | 修订版 / Interim | 12 月 25 日 / Dec 25 |
| --- | ---: | ---: | ---: |
| 动态 / Active · 1000 px | 44 / 60 | 48 / 56 | 46 / 54 |
| 动态 / Active · 1440 px | 52 / 58 | 51 / 62 | 52 / 72 |
| 静态 / Idle · 1000 px | 34 / 39 | 22 / 39 | 17 / 31 |
| 静态 / Idle · 1440 px | 38 / 44 | 30 / 45 | 26 / 51 |

单位：毫秒，中位数 / P95。静态场景的中位数下降，但频繁重绘时没有一致改善。1440 px 动态场景的 P95 从 58 毫秒升至 72 毫秒。

Values are median / P95 in milliseconds. Median response improved on idle tables, but not consistently during frequent redraws. At 1440 px, active-table P95 rose from 58 to 72 ms.

## 模拟网络 / Simulated network

[网络模拟脚本](../web/tests/artemis-network.mjs)仅限制共享画面的 WebSocket。下表为 12 月 25 日版本，每组点击 7 次，每 32 毫秒检查像素。平均下行流量不含首次打开。打开时间仅采样一次。

The [network harness](../web/tests/artemis-network.mjs) limited only the display WebSocket. The Dec 25 build used seven clicks per profile and 32 ms pixel polling. Mean downstream traffic excludes initial load. Each opening time is a single sample.

| 下行 / Downlink | 往返 / RTT | 点击中位数 / Median click | 平均下行 / Mean downstream | 打开 / Open |
| ---: | ---: | ---: | ---: | ---: |
| 100 Mbps | 10 ms | 108 ms | 15,306 kbit/s | 426 ms |
| 8 Mbps | 80 ms | 268 ms | 2,162 kbit/s | 583 ms |
| 2 Mbps | 180 ms | 438 ms | 559 kbit/s | 697 ms |
| 0.75 Mbps | 320 ms | 715 ms | 258 kbit/s | 779 ms |

两组测试的计时起点和采样间隔不同，不能相减来推断网络延迟。内置测试页的 **Tap to test** 只反映本机响应。

Do not subtract the two tables to estimate network latency. The timers and sampling intervals differ. **Tap to test** on the built-in test site measures local response only.
