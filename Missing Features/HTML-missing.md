# Missing / Partially Supported HTML Features

This document summarizes HTML features that are missing or only partially supported by the custom WEBVIEW engine on Windows Phone 8.1. It is based on code inspection of the C# engine (`Engine` folder) and behavior seen in `Html/welcome.html` and the test pages.

## 1. DOM & Document Structure

- **No full HTML5 parsing**

  - The engine uses `HtmlLiteParser` with a simplified tokenizer and tree builder.
  - Many HTML5 parsing edge cases (mis-nested tags, foster parenting, parser-inserted elements) are not implemented.
  - Quirks mode vs standards mode is not modelled.

- **Limited elements recognized**

  - Only a subset of block/inline tags are mapped in `DomBasicRenderer` and related code (e.g., `div`, `p`, headings, `a`, basic form controls, tables, lists, `img`).
  - ~~Newer semantic elements (`picture`, `main`, `dialog`, `details`, `summary`, etc.) do not have explicit handling and will render as generic blocks at best.~~ (Mapped to generic blocks)

- **No `<iframe>` / embedded browsing context**

  - There is no implementation of `iframe` or nested browsing contexts.
  - Features like sandboxed iframes, cross-origin frames, and embedded third‑party widgets are unsupported.

- **No full HTML5 media element support**

  - While the engine provides a `VideoHost` helper for some scenarios, there is no exposed `HTMLVideoElement` or `HTMLAudioElement` API compatible with typical web code.
  - ~~Constructors like `new Audio("...")` are not wired to WinRT media types.~~ (JS-0 stub for `new Audio(url).play()` added as no-op)
  - Quota enforcement, storage events (`storage` event across tabs), and per‑storage area semantics are simplified.

- **No IndexedDB / WebSQL**
  - There is no database‑style storage API.

## 8. Workers & Threads

- **No Web Workers / Service Workers**
  - APIs for `Worker`, `SharedWorker`, or `navigator.serviceWorker` do not exist.
  - Background JS execution and offline caching logic relying on workers cannot function.

## 9. WebSockets & Real-Time

- **No WebSocket API**

  - `WebSocket` constructor and related events are not present.

- **No EventSource / Server‑Sent Events**
  - `EventSource` is not available.

## 10. Miscellaneous HTML5 APIs

- **No Geolocation API** (`navigator.geolocation`)
- **No Notifications API** (`Notification`)
- **No Clipboard API** (`navigator.clipboard`)
- **No Battery, Network Information, DeviceMotion/DeviceOrientation**
- **No Pointer Lock / Fullscreen API** (`requestFullscreen`, etc.)
- **No CORS preflight / advanced networking controls** beyond basic XHR/fetch shims.

## 11. Accessibility & ARIA

- ARIA attributes (`role`, `aria-*`) are preserved in the DOM map but are **not** integrated with the native accessibility tree.
- Landmark roles, live regions, and ARIA state changes are not mapped to platform accessibility APIs.

## 12. Security / Sandbox

- **No CSP (Content Security Policy) engine**

  - `<meta http-equiv="Content-Security-Policy">` and HTTP CSP headers are not interpreted.

- **No secure context distinction (http vs https)**
  - Mixed content, secure cookies, and related policies are not modelled.

---

This list focuses on _runtime behavior_ in the custom engine. Many HTML elements will still parse and display as simple blocks, but their richer semantics or associated APIs are missing.
