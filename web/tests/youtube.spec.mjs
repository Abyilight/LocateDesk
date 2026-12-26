import { test, expect } from "@playwright/test";
import { readFileSync } from "node:fs";

// Isolate the empty-home adapter from changes in YouTube's live guest feed.
const script = readFileSync(new URL("../../Gateway/YouTubeHome.js", import.meta.url), "utf8");
const base = "http://192.0.2.1:21000";
const nudge = "<ytd-feed-nudge-renderer>Try searching to get started</ytd-feed-nudge-renderer>";
const native = '<ytd-rich-item-renderer><a href="/watch?v=jNQXAC9IVRw">Native video</a></ytd-rich-item-renderer>';

async function fixture(page, content, beforeResponse = () => {}, early = false, lang = "en") {
  const calls = [];
  await page.route("**/*", async route => {
    const url = new URL(route.request().url());
    if (url.origin !== base) return route.abort();
    if (url.pathname === "/") return route.fulfill({ contentType: "text/html; charset=utf-8", body: `
      <!DOCTYPE html><html dark lang="${lang}"><head><script src="/home.js" ${early ? "data-ld-empty" : ""}></script></head>
      <body>${early ? '<div id="home-container-skeleton"></div>' : ""}
      <ytd-page-manager><ytd-browse page-subtype="home">
        <ytd-rich-grid-renderer>${content}</ytd-rich-grid-renderer>
      </ytd-browse></ytd-page-manager></body></html>` });
    if (url.pathname === "/home.js") return route.fulfill({ contentType: "text/javascript", body: script });
    if (url.pathname === "/feeds/videos.xml") {
      const id = url.searchParams.get("channel_id");
      calls.push(id);
      await beforeResponse(id);
      if (id.startsWith("UCBR")) return route.fulfill({ status: 503 });
      const key = id.startsWith("UCLA") ? "jNQXAC9IVRw" : "aqz-KE-bpKQ";
      const entry = `<entry><yt:videoId>${key}</yt:videoId>
        <title>&lt;b&gt;Title&lt;/b&gt;</title>
        <link rel="alternate" href="https://www.youtube.com/watch?v=${key}"/></entry>`;
      return route.fulfill({ contentType: "text/xml", body: `
        <feed xmlns="http://www.w3.org/2005/Atom" xmlns:yt="http://www.youtube.com/xml/schemas/2015">
          ${entry}${entry}${entry.replaceAll(key, "A2345678901").replace("www.youtube.com", "other.test")}
          ${entry.replaceAll(key, "../not-safe")}
        </feed>` });
    }
    return route.fulfill({ status: 204 });
  });
  await page.goto(base);
  return calls;
}

test("Chinese pages use Simplified Chinese for the video shelf and channel filter", async ({ page }) => {
  await fixture(page, nudge, undefined, false, "zh-CN");
  const shelf = page.locator("[data-ld-videos]");
  await expect(shelf.getByRole("heading", { name: "公开视频" })).toBeVisible();
  await expect(shelf.getByRole("navigation", { name: "按频道筛选" })).toBeVisible();
});

test("early guest home keeps the same links and selection when the app starts", async ({ page }) => {
  const calls = await fixture(page, "", undefined, true);
  const shelf = page.locator("[data-ld-videos]");
  await expect(page.locator("#home-container-skeleton [data-ld-videos] a")).toHaveCount(2);
  await shelf.getByRole("button", { name: "TED" }).click();
  const card = shelf.getByRole("link");
  await expect(card).toHaveCount(1);
  await expect(card.locator("img")).toHaveAttribute("fetchpriority", "high");
  await card.evaluate(a => { a.dataset.keep = "true"; });
  await page.evaluate(() => {
    document.getElementById("home-container-skeleton").remove();
    document.querySelector("ytd-rich-grid-renderer").append(document.createElement("ytd-feed-nudge-renderer"));
    document.dispatchEvent(new Event("yt-navigate-finish"));
  });
  await expect(page.locator("ytd-browse [data-ld-videos] a[data-keep]")).toHaveCount(1);
  await expect(shelf).toHaveCount(1);
  await expect(shelf.getByRole("button", { name: "TED" })).toHaveAttribute("aria-pressed", "true");
  expect(await card.evaluate(a => [a.data.watchEndpoint.videoId, a.data.commandMetadata.webCommandMetadata.url]))
    .toEqual(["aqz-KE-bpKQ", "/watch?v=aqz-KE-bpKQ"]);
  await expect(card).toHaveAttribute("href", "/watch?v=aqz-KE-bpKQ");
  expect(calls).toHaveLength(3);
});

test("empty YouTube home: only validated public videos, channel filters and same-port links", async ({ page }) => {
  const calls = await fixture(page, nudge);
  const section = page.getByRole("region", { name: "LocateDesk · Public videos" });
  await expect(section.getByRole("link")).toHaveCount(2);
  await expect(section).toHaveCSS("color", "rgb(241, 241, 241)");
  await expect(page.getByText("Try searching to get started")).toBeVisible();
  await expect(section.locator("b")).toHaveCount(0);
  await expect(section.getByRole("link").first()).toContainText("<b>Title</b>");
  const nasa = section.getByRole("link", { name: /NASA/ });
  await expect(nasa).toHaveAttribute("href", "/watch?v=jNQXAC9IVRw");
  await expect(nasa.locator("img")).toHaveAttribute("src", "/.locatedesk/media/i.ytimg.com/vi/jNQXAC9IVRw/hqdefault.jpg");
  await section.getByRole("button", { name: "TED" }).click();
  await expect(section.getByRole("link")).toHaveCount(1);
  await expect(section.getByRole("link")).toHaveAttribute("href", "/watch?v=aqz-KE-bpKQ");
  await section.getByRole("button", { name: "All" }).click();
  await expect(section.getByRole("link")).toHaveCount(2);
  expect(calls).toHaveLength(3);
  await page.evaluate(() => {
    history.pushState(null, "", "/results?search_query=NASA");
    document.dispatchEvent(new Event("yt-navigate-finish"));
  });
  await expect(section).toHaveCount(0);
});

test("a slow channel does not block the first video or replace its link", async ({ page }) => {
  let release;
  const delayed = new Promise(resolve => { release = resolve; });
  await fixture(page, nudge, id => id.startsWith("UCLA") ? delayed : undefined);
  const cards = page.locator("[data-ld-videos] a");
  await expect(cards).toHaveCount(1);
  await expect(cards.first()).toContainText("TED");
  await cards.first().focus();
  release();
  await expect(cards).toHaveCount(2);
  await expect(cards.first()).toBeFocused();
  await expect(cards.last()).toContainText("NASA");
});

test("native recommendations take precedence, even when arriving after the prompt", async ({ page }) => {
  const calls = await fixture(page, nudge + native);
  const shelf = page.locator("[data-ld-videos]");
  await page.evaluate(() => new Promise(done => requestAnimationFrame(() => requestAnimationFrame(done))));
  expect(calls).toHaveLength(0);
  await expect(shelf).toHaveCount(0);
  await page.locator("ytd-rich-item-renderer").evaluate(el => el.remove());
  await expect(shelf).toBeVisible();
  await page.locator("ytd-rich-grid-renderer").evaluate(grid => grid.append(document.createElement("ytd-rich-item-renderer")));
  await expect(shelf).toHaveCount(0);
});
