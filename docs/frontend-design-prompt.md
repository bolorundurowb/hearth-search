# Hearth Search frontend design prompt

Provide this prompt with the [logo](../assets/branding/hearth-search-logo.png), [icon](../assets/branding/hearth-search-icon.png) and [CSS theme tokens](../assets/branding/hearth-search-theme.css).

## Product overview

Design an interactive Angular application for people who run their own search engine. Operators should be able to start a public-web crawl from seed URLs, monitor indexing and search the pages they have collected. Make it clear that one instance cannot copy the entire internet, and when a search will send a query to an external provider. Write interface text in Nigerian English (en-NG).

## Visual direction

Follow the [approved prototype](design/hearth-search.html) and [typography guide](features/web-frontend.md#approved-design). Use Plus Jakarta Sans for the wordmark, headings and result titles, Instrument Sans for controls and body text, and Geist Mono for URLs and technical details. Serve all three locally with system fallbacks.

Keep the layered landscape on the homepage and the compact results list on a plain background. Use warm neutral surfaces, subtle borders, rounded corners, ember primary actions, blue result links and gold highlights. Keep motion subtle and purposeful.

| Role | Light | Dark |
| --- | --- | --- |
| Primary | #C4452D | #E06A4A |
| Accent | #E9A23B | #F2B45C |
| Background | #FBF6EE | #171512 |
| Surface | #FFFDF9 | #211E1A |
| Text | #1F1D1A | #F4EDE3 |
| Muted text | #6B625A | #B8AEA3 |
| Border | #D8CEC2 | #3A342E |
| Links | #2F6F8F | #7FB6D4 |

Use the supplied CSS tokens for success (#4F7A5A), warning (#B7791F) and error (#B23A3A), with accessible contrast in both themes.

## Screens

1. **Search homepage.** Prominent logo, centred search input, keyboard-accessible autocomplete, Web/Images/Videos categories, Local/Live/Blended source modes with Local as default, settings, theme selection, administration navigation and a corresponding-source link in the footer.
2. **Web results.** Compact persistent search header, categories, filters, source selection, result count and timing where available, result titles, favicons, domains, URLs, highlighted snippets, source attribution and pagination.
3. **Image results.** Responsive image grid with natural aspect ratios, titles, sources, accessible expanded previews, links to the originating page and original image, and missing-image states.
4. **Video results.** Thumbnails, durations where available, titles, descriptions and source attribution, accessible previews and links to original sources.
5. **Search preferences.** System/light/dark theme, SafeSearch, default source, available external provider selection, explicit notice when queries are forwarded externally and persistent preferences.
6. **Administration overview.** Readiness and index health, document count, indexing progress and lag, active crawl jobs and recent failures, with clear navigation to management views where authorised and supported.
7. **Crawl management.** Seed URL submission, supported crawl limits and depth, validation feedback, job history and details where supported, discovered/queued/fetched/indexed/failed counters, progress and cancellation.
8. **Index management.** Index status, generation, document statistics, refresh and rebuild controls, progress and confirmation dialogs.

## Interface states

Show loading and skeleton states, empty results, autocomplete, invalid inputs, failed or unavailable providers, partial results, empty crawl history, queued/running/completed/cancelled/failed crawl jobs, index rebuilding and service unavailability. Make unavailable operations and their status clear.

## Accessibility and responsiveness

- Meet WCAG 2.2 AA, including text contrast and visible keyboard focus.
- Support semantic HTML, accessible form labels, tabs, dialogs, autocomplete, keyboard navigation and reduced-motion preferences.
- Deliver desktop, tablet and mobile layouts with touch-friendly controls and responsive grids.
- Respect the system theme and persist a manual selection.

## Implementation requirements

- Use Angular with TypeScript, Angular CLI, standalone components, Angular Router, Angular Signals and RxJS.
- Use reactive forms for crawl submission and preferences, typed HttpClient services for REST integration, and lazy-loaded administration routes.
- Use reusable UI components with semantic HTML, CSS custom properties from the supplied theme tokens, Flexbox and Grid.
- Produce a client-rendered Angular application that builds to static browser assets for ASP.NET Core .NET 10 hosting. Use same-origin REST requests.
- Use realistic mock data with clear service integration points for search, autocomplete, crawl creation/status/cancellation, index refresh/status and health endpoints. Treat additional dashboard capabilities as design proposals pending backend contracts.
- Keep credentials and server configuration exclusively server-side, and show administrative controls only where authorised. The backend enforces authorisation.
- Keep dependencies minimal and use assets with compatible open-source licences. Avoid third-party tracking.

## Deliverables

- Complete interactive Angular prototype with working navigation and representative interactions.
- All requested screens and interface states in light and dark modes.
- Desktop and mobile layouts.
- Shared design system for typography, spacing, buttons, inputs, tabs, badges, cards, dialogs and navigation.
- Consistent sample data, typed service interfaces and mock services that can be replaced with REST-backed implementations.
- Setup instructions with pinned compatible package versions and a reproducible production build.

The result should feel like a polished, independent search engine with a distinctive Hearth Search identity.
