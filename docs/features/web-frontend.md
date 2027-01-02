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

Use the flame icon with one centred wordmark, a short tagline, a prominent search field and the layered landscape on the homepage. Keep the moon and current theme beside the sliders icon and Preferences in the top right. Hide only the theme label on small screens. The moon opens Appearance directly. Administration has its own link in the header, separate from personal preferences, and is hidden for [search-only accounts](access-control.md). Show the source selector only when an external engine is available. Default to Local. Name the provider before sending a query externally and never switch to Live automatically.

On results pages, replace the landscape with a compact header. Use a single column with blue linked titles, gold match highlights, subtle separators and a single result count. Show freshness where available and identify the source of each blended result. Keep search categories, filters and source selection usable on narrow screens.

### Font licences

Serve the fonts locally. The prototype embeds the following unmodified variable fonts from Google Fonts under the SIL Open Font License 1.1. Its `licenses` template contains the copyright notices and full licence texts. Retain them when packaging the fonts for the application.

| Family and version | SHA-256 of embedded TTF |
| --- | --- |
| [Plus Jakarta Sans 2.071](https://github.com/google/fonts/tree/main/ofl/plusjakartasans) | `89b3fb38aa0d275d7a731d0d817a4f1622b316b4d7fbdedcf02ee9099ff68bc8` |
| [Instrument Sans 1.000](https://github.com/google/fonts/tree/main/ofl/instrumentsans) | `b24f1812584816958afcf22e22d08e44318c5e51651e25d2438efdde389b33b1` |
| [Geist Mono 1.701](https://github.com/google/fonts/tree/main/ofl/geistmono) | `d00e590b8eb3a59acc329b2d044fd143ae935090b7da33199ebee27cc7de8196` |

## Framework and architecture

Run the [build instructions](../../README.md#development) before starting or publishing the API. The build uses the Angular 22.3.4 ahead-of-time compiler and linker directly with esbuild 0.28.2, TypeScript 6.0.3, RxJS 7.8.2 and Node.js 26.13.0. This avoids installing a full CLI workspace for two routes. See the build output for compressed bundle sizes. Administration loads on demand. The build extracts and verifies the three fonts from the prototype.

- Use standalone components, Angular Router and reactive forms where appropriate.
- Use Signals for local UI state and RxJS for asynchronous request flows, including debounced autocomplete and cancellation of superseded searches.
- Centralise typed REST integration in HttpClient services. Keep search scope and pagination reproducible through URL parameters.
- Use semantic HTML, responsive CSS and the supplied [theme tokens](../../assets/branding/hearth-search-theme.css). Retain system theme detection and persistent manual selection.
- Review the [Angular compatibility table](https://angular.dev/reference/versions) before upgrades. The [build](../../web/build.mjs) checks the reviewed lockfile digest and licence identifiers. Review every changed package and binary before updating that digest. The lock includes MIT, Apache-2.0, ISC and 0BSD packages and CC-BY-4.0 browser compatibility data used by build tooling. Keep notices.txt for Angular, RxJS, tslib and the three fonts in the publish output.

## Hosting and operations

CI builds into the API's generated wwwroot. Hash routes keep client navigation separate from API and health endpoints. The footer uses the assembly revision. For releases built outside Git pass the deployed commit as the MSBuild SourceRevisionId property and verify the link. Development builds without revision metadata fall back to master. The runtime image uses ASP.NET Core. Keep provider credentials and administrative authorisation on the server. Use polling for operation progress initially.

## Search preferences and privacy

Open **Preferences** from the homepage or results. The [preferences page](../design/experience/preferences.png) uses `#/?view=preferences` with the current search parameters. It groups every personal setting under General, Appearance, Privacy and data, and Search. Returning keeps the result set. Changing SafeSearch reruns an active search. The theme can also be changed from the control in the header. SafeSearch also has an instance default (`Search:DefaultSafeSearch`), which the operator sets on the server, `/api/settings` returns as `defaultSafeSearch`, and the preferences page shows. A preference stored in this browser overrides that default for searches from this browser; when no choice is stored, the instance default applies.

When the instance has external engines, choose **Local index**, **External search** or **Local + external** and an engine separately for Web, Images and Videos. The API calls these modes local, live and blended. Local is the initial default and the fallback for unavailable providers. A stored preference can select an engine, but the [consent dialog](../design/experience/consent.png) must be accepted before forwarding. It names the engine and gateway and shows the query. Changing engine requires fresh consent. If an operator [disables and restores an engine](search-api.md#manage-external-providers), a tab using the previous consent retries locally and asks again before the next external search. Reloading, leaving the search component or resetting clears consent. Shared URLs, bookmarks of search pages opened in a fresh tab and reopened search records start locally. The [API guide](search-api.md) explains external requests and logging.

Preferences use browser local storage. If storage is blocked, the page displays a warning and changes can be lost on reload. **Reset preferences** restores system theme, the instance SafeSearch default, Local, English and keyboard shortcuts, stops history recording and personalised suggestions, and hides thumbnails. It preserves items you have kept.

- Select **Filters** to narrow local results by domain, exact language tag and inclusive UTC update dates. The chips show the current filters. Select a chip to remove that filter, or clear them all to re-enable external engines. Pagination and browser navigation retain the filters.
- **Saved and recent** lists up to 100 explicitly bookmarked links and saved searches together. Search records include category and filters. Saving a duplicate keeps its existing name. Only HTTP and HTTPS links without embedded credentials can be reopened.
- Recording is off by default. Enable **Record recent searches** for the latest 20 distinct first-page searches. The list affects suggestions only when you also turn on [personalised suggestions](#personalised-suggestions). Anyone with access to the browser profile can see these records. Turn recording off to stop collection. Use **Remove** or the separate clear buttons to erase either list. **Undo clear** restores the last cleared list until you leave or reload the page. Browser history and server logs have separate lifetimes.
- Use **Shortcuts** for help. J and K focus the next and previous results. Slash returns to the query field. These shortcuts ignore editing controls, modified keys and open dialogs. Disable them in Preferences when using conflicting assistive technology.
- In the [gallery](../design/experience/gallery.png), use the arrows, buttons or a horizontal swipe to move through the current results. Loading external thumbnails shares your network address with their hosts. Video playback needs a separate action and a direct HTTPS MP4, WebM or Ogg video link. Unsupported formats and failed previews offer links to the original and its source page. SafeSearch still applies to the search request.
- Select **Report** to preview the page address, category and optional comment. Avoid personal details, including in URL paths. Operators use **Administration → Review reports** to resolve or delete submissions. See [report limits and retention](search-api.md#result-reports).

### Personalised suggestions

**Personalise suggestions** is off by default and needs **Record recent searches**. The browser then moves suggestions that resemble recent searches to the front. A recent search counts only if it contains every complete word already typed. Newer searches count for more, with a half-life of 30 days. Everything else keeps the order from the server.

- **Nothing extra is sent.** The [ranking](../../web/ranking.ts) runs in the page. Autocomplete requests carry the typed text and SafeSearch setting, as they do without personalisation.
- **No text is added.** Recent searches only change the order of the suggestions returned by the server, so SafeSearch and deleted-page checks still apply. A past search that SafeSearch would block cannot reappear as a suggestion.
- **Stopping and deleting.** Turning off recording also turns personalisation off, and it stays off if recording starts again. Removed or cleared searches stop having an effect immediately in that tab. Other open tabs need a reload.
- **Blocked storage.** Without readable storage there is no stored choice, so suggestions keep the server order.

Because nothing is added, personalisation cannot help when the intended search is not among the eight suggestions. See the [measured effect](local-search.md#recency-and-personalisation) for new and returning users.

When a local search finds nothing, the page checks the index checkpoint. If nothing has ever been indexed, it says that the index is empty and points to Administration. Otherwise it suggests removing a filter or changing the query.

## Administration

The administration page shows instance health, guides the first crawl and manages jobs and crawl schedules. New crawls default to the public web. See [crawl administration](crawl-administration.md) for its screens and behaviour.

## Contributing translations

The interface language is independent of the result language. English (Nigeria) is the fallback. French uses the [French catalogue](../../web/fr.ts). The right-to-left pseudo-locale expands strings to expose clipping. The browser formats dates and numbers with the chosen locale. Provider names, result text, technical API output and user content remain unchanged.

To add a language, copy the English keys in the catalogue and translate their values. Register the locale tag, direction and fallback in [locale.ts](../../web/locale.ts) and add an option to [search.html](../../web/search.html). Route new user-facing text, errors and accessible names through `t()`. Check long labels in both themes and add a browser assertion for the new language.

## Design and verification

Chromium screenshots of the published application show the [desktop homepage](../design/search-home.png), [preferences page](../design/experience/preferences.png), [web results](../design/web-results.png) and [mobile image results in dark mode](../design/mobile-images.png). The result pages use a local test site. External thumbnails remain off until requested.

### Automated browser tests

The [search experience tests](../../web/tests/experience.test.mjs) start the real API with temporary storage and use deterministic result and provider fixtures. Set `HEARTH_SCREENSHOTS` to an output directory to capture screens. Tests cover keyboard navigation, touch, narrow dark and desktop light layouts, local storage failures, shared links, consent, filtering, personalised suggestions and report moderation. Verify actual providers in the target environment.

[The browser suite](../../web/tests/browser.test.mjs) starts the built API with a temporary database, crawls a local test site through the administration page and then uses the interface in an installed browser. It covers search types, operators, pagination, suggestions, keyboard use, dialogs, errors, index status, consent for external engines, saved preferences and rejected admin tokens. It also checks text contrast against WCAG AA, accessible names and sideways scrolling for each view in both themes at 1280 and 360 pixels.

Build the web client and the Release API, then run:

```sh
npm --prefix web test
```

The suite uses Chrome. Set `HEARTH_TEST_BROWSER=msedge` to use Edge. CI runs it on Linux. It needs [playwright-core](https://github.com/microsoft/playwright) 1.66.1 (Apache-2.0, no dependencies), which is a development dependency and is not shipped. Automated checks do not replace a screen-reader review.

### Design review

See the [interface design prompt](../frontend-design-prompt.md) for planned screens and interaction states. Confirm layouts on mobile and desktop, keyboard and screen-reader interaction, WCAG AA contrast, theme persistence, search cancellation, partial failures, administrative authorisation, deep linking, and the version-specific corresponding-source link. Verify the production build, dependency audit and integration with the published ASP.NET Core application. In Chromium, search a crawled page, switch categories, toggle the theme and check administration on a narrow viewport. Open a shared live-search URL in a fresh tab and verify that it defaults to Local.
