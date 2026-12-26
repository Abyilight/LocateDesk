// A signed-out home can contain only YouTube's "Try searching" prompt.
// Supplement that state with public Atom feeds, not a synthetic search,
// personalized recommendations or automatic playback.
(() => {
  const channels = [
    ["NASA", "UCLA_DiR1FfKNvjuUpBHmylQ"],
    ["TED", "UCAuUUnT6oDeKwE6v1NGQxug"],
    ["YouTube", "UCBR8-60-B28hp2BmDPdntcQ"]
  ];

  function videos([channel, id], signal) {
    return new Promise(resolve => {
      const request = new XMLHttpRequest();
      request.open("GET", "/feeds/videos.xml?channel_id=" + id);
      request.setRequestHeader("Accept", "application/atom+xml, application/xml, text/xml");
      request.timeout = 6000;
      const abort = () => request.abort();
      signal.addEventListener("abort", abort, { once: true });
      request.onloadend = () => {
        signal.removeEventListener("abort", abort);
        const feed = request.status === 200 && request.responseXML?.documentElement;
        const result = [];
        if (feed?.localName === "feed") {
          for (const entry of feed.querySelectorAll("entry")) {
            const key = entry.getElementsByTagName("yt:videoId")[0]?.textContent;
            const title = entry.querySelector("title")?.textContent.trim();
            if (!key || !/^[a-zA-Z0-9_-]{11}$/.test(key) || !title ||
                entry.querySelector("link[rel=alternate]")?.getAttribute("href") !== "https://www.youtube.com/watch?v=" + key) continue;
            result.push({ key, title, channel, date: Date.parse(entry.querySelector("published")?.textContent) });
            if (result.length === 12) break;
          }
        }
        resolve(result);
      };
      request.send();
    });
  }

  function element(tag, text) {
    const el = document.createElement(tag);
    if (text) el.textContent = text;
    return el;
  }

  function createShelf(section) {
    const zh = (document.documentElement.lang || navigator.language).startsWith("zh");
    const date = new Intl.DateTimeFormat(undefined, { dateStyle: "medium" });
    const title = zh ? "公开视频" : "Public videos";
    section.setAttribute("aria-label", "LocateDesk · " + title);
    const bar = element("header");
    bar.append(element("h2", title), element("span", zh ? "由 LocateDesk 提供" : "via LocateDesk"));
    const grid = element("div");
    const style = element("style", `
      [data-ld-videos] { --ink:#0f0f0f; --paper:white; --secondary:#606060; display:block; max-width:1700px; margin:6px auto 48px; padding:0 24px; color:var(--ink); font:14px Roboto,Arial,sans-serif; }
      /* Reserve the native guest prompt's space during startup. */
      #home-container-skeleton > [data-ld-videos]:not(:empty) { margin-top:166px; }
      #home-container-skeleton > [data-ld-videos]:not(:empty) ~ * { display:none; }
      html[dark] [data-ld-videos] { --ink:#f1f1f1; --paper:#0f0f0f; --secondary:#aaa; }
      [data-ld-videos] header, [data-ld-videos] nav { display:flex; align-items:center; gap:8px; flex-wrap:wrap; }
      [data-ld-videos] header { margin-bottom:16px; }
      [data-ld-videos] h2 { font-size:20px; line-height:28px; font-weight:600; }
      [data-ld-videos] span { font-size:14px; color:var(--secondary); }
      [data-ld-videos] header span { margin-inline-end:auto; font-size:13px; }
      [data-ld-videos] button { border:0; border-radius:8px; padding:8px 14px; font:500 14px Roboto,Arial,sans-serif; color:inherit; background:#8882; cursor:pointer; }
      [data-ld-videos] button:hover { background:#8884; }
      [data-ld-videos] button[aria-pressed=true] { background:var(--ink); color:var(--paper); }
      [data-ld-videos] :focus-visible { outline:2px solid #3ea6ff; outline-offset:4px; }
      [data-ld-videos] div { display:grid; grid-template-columns:repeat(auto-fill,minmax(min(100%,250px),1fr)); gap:26px 16px; }
      [data-ld-videos] a { min-width:0; color:inherit; text-decoration:none; }
      [data-ld-videos] img { display:block; width:100%; aspect-ratio:16/9; object-fit:cover; background:#8882; border-radius:12px; }
      [data-ld-videos] a:hover img { border-radius:4px; }
      [data-ld-videos] strong { margin:10px 0 4px; font-size:16px; line-height:22px; font-weight:600; display:-webkit-box; -webkit-box-orient:vertical; -webkit-line-clamp:2; overflow:hidden; }
      @media (max-width:640px) {
        [data-ld-videos] { padding:0 14px; }
        [data-ld-videos] nav { width:100%; }
        [data-ld-videos] button { padding:8px 11px; }
      }
    `);
    const seen = new Set();
    function append(items) {
      for (const { key, channel, title, date: published } of items) {
        if (seen.size === 12) break;
        if (seen.has(key)) continue;
        seen.add(key);
        const card = element("a");
        card.href = "/watch?v=" + key;
        // The desktop router recognizes watch endpoints (rootVe 3832).
        // Before it loads the link is still a normal same-port navigation.
        card.className = "yt-simple-endpoint";
        card.data = {
          watchEndpoint: { videoId: key },
          commandMetadata: { webCommandMetadata: { url: card.getAttribute("href"), webPageType: "WEB_PAGE_TYPE_WATCH", rootVe: 3832 } }
        };
        const img = element("img");
        img.alt = "";
        if (seen.size <= 3) img.fetchPriority = "high";
        img.loading = seen.size > 4 ? "lazy" : "eager";
        img.src = "/.locatedesk/media/i.ytimg.com/vi/" + key + "/hqdefault.jpg";
        const caption = element("strong", title);
        caption.dir = "auto";
        card.append(img, caption, element("span", channel + (Number.isFinite(published) ? " · " + date.format(published) : "")));
        grid.append(card);
      }
    }
    const all = [], extra = [];
    let selected = all, remaining = channels.length;
    const filters = element("nav");
    filters.setAttribute("aria-label", zh ? "按频道筛选" : "Filter by channel");
    function filter(label, items) {
      const button = element("button", label);
      button.type = "button";
      button.setAttribute("aria-pressed", String(items === selected));
      button.onclick = () => {
        for (const b of filters.children) b.setAttribute("aria-pressed", String(b === button));
        selected = items;
        seen.clear();
        grid.replaceChildren();
        append(items);
      };
      filters.append(button);
    }
    filter(zh ? "全部" : "All", all);
    // Paint the first available channel immediately. Later responses only
    // append cards, never move a link under the pointer or reset a filter.
    return items => {
      if (items.length) {
        if (!all.length) section.append(style, bar, grid);
        all.push(...items.slice(0, 4));
        extra.push(...items.slice(4));
        filter(items[0].channel, items);
        if (filters.childElementCount === 3) bar.append(filters);
      }
      if (--remaining === 0) all.push(...extra);
      if (selected === all) append(all);
    };
  }

  let mounted, pending;
  const observe = new MutationObserver(schedule);
  function clear() {
    mounted?.controller.abort();
    mounted?.section.remove();
    mounted = null;
  }
  function start() {
    const section = element("section");
    section.dataset.ldVideos = "";
    const controller = new AbortController();
    mounted = { section, controller };
    const add = createShelf(section);
    for (const channel of channels) {
      videos(channel, controller.signal).catch(() => []).then(items => {
        if (!controller.signal.aborted && location.pathname === "/") add(items);
      });
    }
  }
  function update() {
    pending = false;
    if (location.pathname !== "/") return clear();
    const grid = document.querySelector('ytd-browse[page-subtype="home"]:not([hidden]) ytd-rich-grid-renderer');
    if (grid?.querySelector('ytd-rich-item-renderer, ytd-rich-shelf-renderer, yt-lockup-view-model, a[href^="/watch?"], a[href^="/shorts/"]'))
      return clear();
    if (grid?.querySelector("ytd-feed-nudge-renderer:not([hidden])")) {
      if (!mounted) start();
      if (mounted.grid !== grid || !mounted.section.isConnected) {
        mounted.grid = grid;
        grid.after(mounted.section);
      }
    } else if (mounted && !mounted.grid) {
      // The desktop application removes its placeholder as it starts up.
      // Move the same nodes into the final grid without another fetch.
      const shell = document.getElementById("home-container-skeleton");
      if (shell && !mounted.section.isConnected) shell.prepend(mounted.section);
    } else clear();
  }
  function schedule() {
    if (!pending) {
      pending = true;
      requestAnimationFrame(update);
    }
  }
  function navigate() {
    observe.disconnect();
    if (location.pathname !== "/") return clear();
    observe.observe(document.querySelector("ytd-page-manager") || document.documentElement, { childList: true, subtree: true });
    schedule();
  }
  document.addEventListener("yt-navigate-finish", navigate);
  document.addEventListener("DOMContentLoaded", navigate, { once: true });
  window.addEventListener("pageshow", navigate);
  if (location.pathname === "/" && document.currentScript?.hasAttribute("data-ld-empty")) {
    start();
    navigate();
  }
})();
