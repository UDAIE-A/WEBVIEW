# BrowserCore (WP8.1) - Roadmap & Scoreboard

Score: 64.5/100 (current)

How this works
- We track features as checklists. Mark [x] when implemented and raise the area score.
- Keep area weights roughly even (20 areas x 5 points = 100). Adjust judiciously if scope changes.
- When you check something off, update the Current Score line and optionally annotate the commit/date.

Current Score Calculation (edit as features land)
- HTML/DOM: 5/5
- Forms: 3/5
- Links/Nav/History: 4/5
- Tables: 4.5/5
- Images: 3/5
- CSS Selectors & Cascade: 3.5/5
- CSS Box Model & Typography: 4/5
- CSS Backgrounds: 3.5/5
- Media Queries: 3/5
- Flexbox (subset): 3.5/5
- CSS Grid: 0/5
- Positioning & Transforms: 2.5/5
- Animations & Transitions: 1/5
- Text & Overflow: 3/5
- Lists: 4/5
- Storage & Cookies: 3.5/5
- Networking: 4/5
- JavaScript Runtime & DOM APIs: 2.5/5
- Security & CORS: 3/5
- Performance & Parallelism: 3/5

Total: 64.5/100

---

## Upcoming (Prioritized)

- [x] Sticky table header fallback
  - First header rows (thead or all-<th>) pinned; body rows scroll in a local ScrollViewer with synchronized column widths (fallback, spans clamped across split).
- [x] Box-shadow approximation improvements
  - Offsets, basic spread and corner radius approximated; color parsed; perf-guarded and blur simulated by alpha only.
- [x] Text-shadow approximation (headings only)
  - First layer parsed (offset/color/blur alpha); underline preserved; inlines handled by concatenation fallback.
- [x] Background shorthand (multi-layer)
  - Robust comma-layer tokenization; detects any 'fixed' layer or attachment list; surfaces non-scrolling brush.
- [ ] Parallel @import expansion (bounded)
  - Overlap inner @import fetch/parse under the same semaphore used for external CSS.
- [ ] Pre-parse CSS off-thread (selector tokenization cache)
  - Tokenize selectors and cache specificity; merge back for cascade.
- [x] Table column sizing
  - Respect <colgroup>/<col> width hints; proportional/specified px.
- [ ] Position: sticky (targeted)
  - Limited fallback for sticky nav bars using composition of ScrollViewer + transform.
- [ ] Hyphenation / soft hyphens
  - Basic support for &shy; and language-agnostic hyphenation toggles.
- [x] JavaScript sandbox policy
  - Enforced SandboxFeature.Network (XHR/Fetch blocked), SandboxFeature.DomMutation (innerHTML/appendChild blocked), and verified Timers/Storage/Navigation policies.
  - Introduce `SandboxPolicy` flags and gate timers, script tags, and inline handlers behind configurable allowlist.

---

## Missing vs. Chrome Mobile (High-level)

Rendering & Layout
- [ ] CSS Grid (auto-placement, tracks, gaps, spans)
- [ ] CSS Containment/Contain-based perf hints
- [ ] Shadow DOM / Web Components
- [ ] CSS Filters and blend modes
- [ ] True box-shadow/text-shadow (blurred) and complex backgrounds
- [ ] SVG advanced layout, filters, SMIL animation

Styling & Motion
- [ ] Full CSS Animations (keyframes) and Transitions (timing, delays)
- [ ] Font feature settings (ligatures, kerning) and variable fonts

Media & Graphics
- [ ] <video>/<audio> tags, MSE/EME, advanced codecs
- [ ] Canvas 2D complete; WebGL / WebGPU

Networking & Platform
- [ ] Service Workers, Cache Storage, Push
- [ ] WebRTC / MediaDevices
- [ ] Payment Request API
- [ ] Clipboard (async), File System Access

Security & Privacy
- [ ] Robust CORS enforcement
- [ ] Content Security Policy (CSP)
- [ ] SameSite cookies; Mixed-content blocking

JavaScript & DOM
- [ ] Full ES5/ES6+ execution parity; JIT
- [ ] MutationObserver parity; event capture nuances
- [ ] Workers (Dedicated/Shared), Module scripts, import maps

Accessibility
- [ ] ARIA roles/states/events; accessible name/description computation

---

## Recently Landed (strike off as you go)

```markdown
- [x] Parallel CSS fetch & parse (bounded)  (adds perf without blowing memory)
- [x] Media queries: min/max-device-width, prefers-color-scheme
- [x] Lists: ol start, li value, type=A/a/I/i/1; ul disc/circle/square/none
- [x] Tables: header styling + cell text-align
- [x] Paragraph fidelity via RichTextBlock + word-break/overflow-wrap mapping
- [x] Fixed background simulation (html/body) with host brush callback
- [x] Flexbox: flex-direction reverse variants (row-reverse, column-reverse)
- [x] Flexbox: enhanced flex shorthand parsing (grow shrink basis)
- [x] Flexbox: improved justify-content (flex-start, flex-end keywords)
- [x] Flexbox: gap property mapping for main-axis spacing

---

## How to Update

1) Implement a checklist item.
2) Change its [ ] to [x].
3) Re-estimate its area's points and update the Current Score Calculation.
4) Update the top Score line (out of 100). Commit with a short note.

Example
- Implement sticky table header fallback
  - Mark [x] in Upcoming and add to Recently Landed.
  - Raise Tables from 3/5 to 4/5.
  - Score becomes 57/100. Update the first line accordingly.

---

## Notes on Multithreading

- XAML element creation must run on the UI thread (WP8.1 constraint). We parallelize where safe:
  - CSS network fetches (bounded concurrency)
  - CSS parsing (bounded concurrency)
  - @import expansion (planned) under the same gate
  - Background pre-tokenization/measuring (planned) with marshal-back to UI only to set properties

Keep the semaphore limit conservative (4) on memory-constrained devices.

```
