// Resolve resources created *after* parsing, including lazy chunks and media
// segments. Leave forms, the base URL and offsite links alone.
(() => {
  const youtube = document.currentScript.dataset.site === "youtube";
  const prefix = location.origin + "/.locatedesk/media/";
  if (youtube) document.addEventListener("load", ({ target }) => {
    if (target instanceof HTMLLinkElement && target.hasAttribute("data-ld-font")) {
      target.removeAttribute("data-ld-font");
      target.media = "all";
    }
  }, true);
  // A parser-blocking CDN script can otherwise leave an empty window for
  // several seconds. Keep the status outside the app's hydration root.
  setTimeout(() => {
    const ready = () => document.body?.innerText.trim() ||
      [...document.querySelectorAll("video")].some(v => v.videoWidth && v.clientWidth > 100);
    if (ready()) return;
    const status = document.createElement("div");
    status.setAttribute("role", "status");
    status.style.cssText = "position:fixed;inset:20px auto auto 50%;transform:translateX(-50%);padding:10px 18px;" +
      "background:#172236;color:white;font:14px system-ui;border-radius:24px;z-index:10000;pointer-events:none";
    status.textContent = "LocateDesk · Loading " + (youtube ? "YouTube" : "TikTok") + "…";
    document.documentElement.append(status);
    const timer = setInterval(() => {
      if (ready() || !status.isConnected || performance.now() > 45000) {
        clearInterval(timer);
        status.remove();
      } else if (performance.now() > 20000) status.textContent = "The site is taking longer than usual. Wait or refresh the page.";
    }, 500);
  }, 1500);
  function resource(value) {
    if (typeof value !== "string" || !/^(?:https?:)?\/\//.test(value)) return value;
    let url;
    try { url = new URL(value, location.href); } catch { return value; }
    if (url.username || url.password) return value;
    const { hostname: host, pathname: path, search } = url;
    if (!youtube && ((host === "www.tiktok.com" && !url.port) || url.host === location.host) &&
        /^\/api\/(?:explore|(?:recommend|post|related)\/item_list|prefetch\/explore|item_list)\//.test(path))
      return location.origin + path + search;
    if (url.port) return value;
    if (youtube) {
      const icon = !search && /^(?:fonts\.gstatic\.com\/s\/i|www\.gstatic\.com\/youtube\/img\/icons\/web)\/youtube_(?:outline|fill)(?:_experimental)?\/[a-z0-9_-]+\/v\d+\/\d+px\.svg$/.test(host + path);
      const cdn = /^rr?\d+---sn-[a-z0-9-]+\.googlevideo\.com$/.test(host);
      // The player can signal a different CDN from the one in the page.
      // Open the connection in the gateway's pool, not on the LAN client.
      if (cdn && path === "/generate_204") return prefix + host + path;
      if (!icon && !/^(?:i[1-4]?\.ytimg\.com|yt3\.(?:ggpht|googleusercontent)\.com)$/.test(host) &&
          !(cdn && /^\/(?:video|init)playback$/.test(path))) return value;
    } else {
      const bundle = /^lf\d+-(?:tiktok-web|cdn-tos|tiktok-common)\.tiktokcdn(?:-us|-eu)?\.com$/.test(host) &&
        /^\/obj\/(?:tiktok-web|static)-/.test(path);
      const cover = /^p\d+-(?:common|sign|webcast)(?:-sign)?\.tiktokcdn(?:-us|-eu)?\.com$/.test(host) && path.startsWith("/tos-");
      const video = /^v\d+-webapp-prime(?:\.(?:us|eu))?\.tiktok\.com$/.test(host) && path.startsWith("/video/tos/");
      if (!bundle && !cover && !video) return value;
    }
    return prefix + host + path + search;
  }

  function mapProperty(type, key) {
    const desc = Object.getOwnPropertyDescriptor(type.prototype, key);
    if (!desc?.set || !desc.configurable) return;
    Object.defineProperty(type.prototype, key, { ...desc,
      set(value) { desc.set.call(this, resource(value)); }
    });
  }
  mapProperty(HTMLImageElement, "src");
  mapProperty(HTMLMediaElement, "src");
  mapProperty(HTMLSourceElement, "src");
  mapProperty(HTMLVideoElement, "poster");
  if (youtube) {
    // YouTube creates this dependency as a protocol-relative TrustedScriptURL.
    // On the IP listener that would request HTTP and fail the site's CSP.
    // Relay the original HTTPS file, never convert a plain string to trusted
    // script on Trusted Types browsers or change the site's policy.
    const dependency = /^(?:https:)?\/\/www\.google\.com(\/js\/th\/[a-zA-Z0-9_-]{10,128}\.js)$/;
    const desc = Object.getOwnPropertyDescriptor(HTMLScriptElement.prototype, "src");
    const tt = window.trustedTypes;
    let policy;
    function localScript(value) {
      const match = dependency.exec(value);
      if (!match) throw new TypeError("Unexpected player dependency");
      return prefix + "www.google.com" + match[1];
    }
    if (desc?.set && desc.configurable)
      Object.defineProperty(HTMLScriptElement.prototype, "src", { ...desc,
        set(value) {
          if ((!tt || tt.isScriptURL(value)) && dependency.test(value)) {
            try {
              if (tt) policy ??= tt.createPolicy("locatedesk-youtube", { createScriptURL: localScript });
              value = tt ? policy.createScriptURL(value) : localScript(value);
            } catch { /* If the provider disallows this mapping, keep its original URL. */ }
          }
          desc.set.call(this, value);
        }
      });
  }
  if (!youtube) {
    mapProperty(HTMLScriptElement, "src");
    mapProperty(HTMLLinkElement, "href");
  }
  const setAttribute = Element.prototype.setAttribute;
  Element.prototype.setAttribute = function (name, value) {
    if (name === "src" || name === "poster" || name === "href" && this instanceof HTMLLinkElement)
      value = resource(value);
    return setAttribute.call(this, name, value);
  };
  const fetch = window.fetch;
  const interactive = /^\/youtubei\/v1\/(?:search|get_watch|player|next|browse)(?:\?|$)/;
  window.fetch = function (input, init) {
    const original = input instanceof Request ? input.url : input instanceof URL ? input.href : input;
    if (youtube && typeof original === "string" &&
        interactive.test(original.startsWith(location.origin + "/") ? original.slice(location.origin.length) : original)) {
      return fetch.call(this, input, { ...init, priority: "high" });
    }
    const url = resource(original);
    if (url === original) return fetch.call(this, input, init);
    // Let the browser use all available sockets. Prioritize active playback
    // and leave decorative files to the browser's low-priority queue.
    const options = { credentials: "same-origin" };
    if (youtube) {
      if (url.includes(".googlevideo.com/videoplayback?")) {
        const method = init?.method || input.method || "GET";
        options.priority = method === "POST" ? "high" : "auto";
      } else if (url.startsWith(prefix + "fonts.gstatic.com/") || url.startsWith(prefix + "www.gstatic.com/")) {
        options.priority = "low";
      }
    }
    if (!(input instanceof Request)) return fetch.call(this, url, { ...init, ...options });
    const request = new Request(input, init);
    // Passing Request.body as a stream would require HTTP/2 on the LAN side.
    // Only the player's small binary segment request needs buffering, not the video.
    if (request.method === "POST")
      return request.arrayBuffer().then(body => fetch.call(this, url, {
        method: "POST", body, headers: request.headers, signal: request.signal, ...options
      }));
    return fetch.call(this, new Request(url, request), options);
  };
  const open = XMLHttpRequest.prototype.open;
  XMLHttpRequest.prototype.open = function (method, url, ...rest) {
    return open.call(this, method, resource(url), ...rest);
  };
})();
