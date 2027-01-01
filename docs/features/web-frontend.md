# Angular web frontend

The [Angular client](../../web/main.ts) provides search and administration through the [HTTP API](search-api.md).

## Approved design

The [offline prototype](../design/hearth-search.html) is the visual reference for [issue #24](https://github.com/bolorundurowb/hearth-search/issues/24). Download the HTML file and open it directly in a browser. Press `/`, type `wood`, select a suggestion with the arrow keys and press Enter. Try the result filters, open a preview and switch themes.

The prototype uses sample records, simulated Live and Blended searches and a fixed index status. It needs no server or network connection. Its project link opens GitHub. Keep the prototype in the documentation. Build the application in Angular and use the [design brief](../frontend-design-prompt.md) for screens and states beyond this example.

| Element | Typeface | Treatment |
| --- | --- | --- |
| Wordmark, headings and result titles | Plus Jakarta Sans | Hearth at 700, Search at 450 and result titles at 600 |
| Search field, controls, body and snippets | Instrument Sans | Regular text and stronger action labels |
| URLs, timestamps and keyboard hints | Geist Mono | Compact technical details |

Use the flame icon with one centred wordmark, a short tagline, a prominent search field and the layered landscape on the homepage. Keep the moon and current theme beside the sliders icon and Settings in the top right. Hide only the theme label on small screens. The moon opens Appearance directly. Settings also provides search source, privacy, SafeSearch and administration when enabled. Place the source selector and privacy explanation together. Default to Local. Name the provider before sending a query externally and never switch to Live automatically.

On results pages, replace the landscape with a compact header. Use a single column with blue linked titles, gold match highlights, subtle separators and a single result count. Show freshness where available and identify the source of each blended result. Keep search categories, filters and source selection usable on narrow screens.

### Font licences

Serve the fonts locally. The prototype embeds the following unmodified variable fonts from Google Fonts under the SIL Open Font License 1.1. Its `licenses` template contains the copyright notices and full licence texts. Retain them when packaging the fonts for the application.

| Family and version | SHA-256 of embedded TTF |
| --- | --- |
| [Plus Jakarta Sans 2.071](https://github.com/google/fonts/tree/main/ofl/plusjakartasans) | `89b3fb38aa0d275d7a731d0d817a4f1622b316b4d7fbdedcf02ee9099ff68bc8` |
| [Instrument Sans 1.000](https://github.com/google/fonts/tree/main/ofl/instrumentsans) | `b24f1812584816958afcf22e22d08e44318c5e51651e25d2438efdde389b33b1` |
| [Geist Mono 1.701](https://github.com/google/fonts/tree/main/ofl/geistmono) | `d00e590b8eb3a59acc329b2d044fd143ae935090b7da33199ebee27cc7de8196` |

## Framework and architecture

Run the [build instructions](../../README.md#development) before starting or publishing the API. The build uses the Angular 22.3.4 ahead-of-time compiler and linker directly with esbuild 0.28.2, TypeScript 6.0.3, RxJS 7.8.2 and Node.js 26.13.0. This avoids installing a full CLI workspace for two routes. Initial JavaScript measured about 156 KiB with gzip. Administration loads on demand. The build extracts and verifies the three fonts from the prototype.

- Use standalone components, Angular Router and reactive forms where appropriate.
- Use Signals for local UI state and RxJS for asynchronous request flows, including debounced autocomplete and cancellation of superseded searches.
- Centralise typed REST integration in HttpClient services. Keep search scope and pagination reproducible through URL parameters.
- Use semantic HTML, responsive CSS and the supplied [theme tokens](../../assets/branding/hearth-search-theme.css). Retain system theme detection and persistent manual selection.
- Review the [Angular compatibility table](https://angular.dev/reference/versions) before upgrades. The [build](../../web/build.mjs) checks the reviewed lockfile digest and licence identifiers. Review every changed package and binary before updating that digest. The lock includes MIT, Apache-2.0, ISC and 0BSD packages and CC-BY-4.0 browser compatibility data used by build tooling. Keep notices.txt for Angular, RxJS, tslib and the three fonts in the publish output.

## Hosting and operations

CI builds into the API's generated wwwroot. Hash routes keep client navigation separate from API and health endpoints. The footer uses the assembly revision. For releases built outside Git pass the deployed commit as the MSBuild SourceRevisionId property and verify the link. Development builds without revision metadata fall back to master. The runtime image uses ASP.NET Core. Keep provider credentials and administrative authorisation on the server. Use polling for operation progress initially.

## Design and verification

Chromium screenshots of the published application show the [desktop homepage](../design/search-home.png), [settings dialog](../design/search-settings.png), [web results](../design/web-results.png) and [mobile image results in dark mode](../design/mobile-images.png). The result pages use a local test site. External thumbnails remain off until requested.

### Automated browser tests

[The browser suite](../../web/tests/browser.test.mjs) starts the built API with a temporary database, crawls a local test site through the administration page and then uses the interface in an installed browser. It covers search types, operators, pagination, suggestions, keyboard use, dialogs, errors, index status, consent for external engines, saved preferences and rejected admin tokens. It also checks text contrast against WCAG AA, accessible names and sideways scrolling for each view in both themes at 1280 and 360 pixels.

Build the web client and the Release API, then run:

```sh
npm --prefix web test
```

The suite uses Chrome. Set `HEARTH_TEST_BROWSER=msedge` to use Edge. CI runs it on Linux. It needs [playwright-core](https://github.com/microsoft/playwright) 1.66.1 (Apache-2.0, no dependencies), which is a development dependency and is not shipped. Automated checks do not replace a screen-reader review.

### Design review

See the [interface design prompt](../frontend-design-prompt.md) for planned screens and interaction states. Confirm layouts on mobile and desktop, keyboard and screen-reader interaction, WCAG AA contrast, theme persistence, search cancellation, partial failures, administrative authorisation, deep linking, and the version-specific corresponding-source link. Verify the production build, dependency audit and integration with the published ASP.NET Core application. In Chromium, search a crawled page, switch categories, toggle the theme and check administration on a narrow viewport. Open a shared live-search URL in a fresh tab and verify that it defaults to Local.
