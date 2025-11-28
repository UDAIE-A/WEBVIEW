# Missing / Partially Supported CSS Features

This document summarizes CSS features that are missing or only partially supported by the custom WEBVIEW engine, based on inspection of `CssLoader`, `CssParser`, `DomBasicRenderer`, `RenderTreeBuilder`, and layout/render code.

- Modern selector helpers are not parsed.

## 3. Layout Modules

- **Flexbox: partial**

  - The engine implements a custom flex layout in `RenderBox`/`DomBasicRenderer` and uses properties like `display:flex`, `flex-direction`, `flex-wrap`, `justify-content`, `align-items`, `align-content`, `flex-grow`, `flex-shrink`, `flex-basis` and gap shorthands.
  - Missing or simplified aspects:
    - Advanced alignment keywords (`space-evenly`, `safe center`, etc.).
    - `flex-flow` shorthand parsing.
    - Min/max size resolution and flex item intrinsic sizing corner cases.

- **CSS Grid: approximated only**

  - `display:grid` is mapped to a fallback like `SimpleWrapPanel`.
  - Proper grid track sizing (`grid-template-rows/columns`, `fr` units), named lines/areas, and grid auto‑placement are not implemented.

- **No Multi‑column layout (`column-count`, `column-width`)**
- **No CSS Shapes, Exclusions, Regions**
- **No Sticky positioning**
  - Only basic `position:static|relative|absolute|fixed` behaviors are partially supported.

## 4. Visual Effects

- **Transforms**

  - 2D/3D transforms (`transform: rotate(...)`, `scale`, `translate3d`, etc.) are not wired into the layout or XAML render tree.

- **Transitions & Animations**

  - `transition-*` and `animation-*` properties are parsed at most as raw strings but not executed; there is no timing engine driving animated changes.

- **Filters**

  - `filter: blur(...)` and similar are not implemented.

- **Backdrop filters & mix-blend-mode**
  - Not supported.

## 5. Typography

- **@font-face: not fully supported**

  - There is no full implementation of `@font-face` rules, font loading, or font fallback stacks.
  - `CssLoader` resolves `font-family` names into a single `FontFamilyName` string, using a basic selection helper rather than the full CSS Fonts 4 algorithm.

- **Limited font properties**

  - Supported: `font-size`, `font-weight`, `font-style`, basic `font-family`.
  - Missing: `font-variant-*`, `font-feature-settings`, variable font axes.

- **Text decoration & effects**
  - `text-decoration` is handled as a simple string; more advanced decorations (`underline-offset`, `text-decoration-thickness`, `text-shadow`, etc.) are not implemented.
  - Hyphenation (`hyphens`) is present as a string property but not integrated with a full hyphenation engine.

## 6. Colors & Backgrounds

- **Color parsing limited to named colors, hex, rgb/rgba, hsl/hsla**

  - Newer CSS Color 4 features like `color-mix`, `lab()`, `lch()`, system colors, and `currentColor` propagation are not implemented.

- **Backgrounds**

  - `background-color` and simple `background` shorthands are understood.
  - Missing/partial:
    - Multiple background layers with independent sizing/positioning.
    - Background blend modes and clipping (`background-clip`, `background-origin`).

- **Borders & Outlines**
  - Basic `border-width`, `border-style`, `border-color`, and `border-radius` are mapped to XAML properties on borders.
  - `outline-*`, complex border images (`border-image`), and logical border properties are not supported.

## 7. Sizing & Box Model

- ~~Box sizing~~

  - ~~`box-sizing: border-box` vs `content-box` distinctions are simplified.~~ (Implemented support for both)

- **Logical properties**

  - Flow‑relative properties like `margin-inline-start`, `padding-block-end` are not parsed.

- **Aspect Ratio**
  - `aspect-ratio` property is not implemented.

## 8. Responsive & Media Queries

- **Basic media query support only**

  - The engine exposes `CssParser.MediaViewportWidth`, `MediaViewportHeight`, and `MediaDppx` for evaluation.
  - Simple `@media` queries over width/height/density are expected; more complex queries (color gamut, prefers-reduced-motion, pointer/hover, nested conditions) are not supported.

- **No container queries**
  - `@container` and related properties are unsupported.

## 9. CSS Variables (Custom Properties)

- **Custom properties supported with limitations**
  - `CssLoader` implements `--var` storage and `var(--name, fallback)` resolution with inheritance.
  - This is string‑based and works for many simple tokens.
  - Advanced behaviors (cyclic dependency detection beyond simple guards, interaction with shorthand expansion, and typed OM) are simplified.

## 10. Pseudo‑Classes & Pseudo‑Elements

- **Interaction pseudo‑classes not wired**

  - `:hover`, `:active`, `:focus`, `:focus-visible`, etc., are not dynamically toggled based on pointer/keyboard events.

- **Form state pseudo‑classes**

  - `:checked`, `:disabled`, `:valid`, `:invalid`, etc., are not fully honoured because the form control state model is minimal.

- **Pseudo‑elements**
  - `::before`, `::after`, `::placeholder`, `::selection` are not supported; there is no synthetic content insertion.

## 11. Advanced Features

- **No CSS Grid layout beyond basic wrap approximation**
- **No Subgrid, masonry layout, or advanced alignment**
- **No Scroll‑snap** (`scroll-snap-type`, `scroll-snap-align`)
- **No CSS Masks, clip‑path, or shapes**
- **No `position:sticky` / scroll-linked effects**

## 12. Printing & Paged Media

- **No print‑specific rendering**
  - `@page`, `size`, and other paged media rules are ignored.

---

This list focuses on what the C# engine can realistically interpret and map onto Windows Phone 8.1 XAML. Many unsupported properties are simply ignored; some are stored as raw strings in `CssComputed.Map` without any effect on layout or visuals.
