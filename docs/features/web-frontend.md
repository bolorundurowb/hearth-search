# Angular web frontend

The [technical plan](../technical-plan.md#8-web-api-and-frontend) schedules the Angular interface for Phase 5. Search and administration will share a single browser application.

## Approved design

The [offline prototype](../design/hearth-search.html) is the visual reference for [issue #24](https://github.com/bolorundurowb/hearth-search/issues/24). Download the HTML file and open it directly in a browser. Press `/`, type `wood`, select a suggestion with the arrow keys and press Enter. Try the result filters, open a preview and switch themes.

The prototype uses sample records, simulated Live and Blended searches and a fixed index status. It needs no server or network connection. Its project link opens GitHub. Keep the prototype in the documentation. Build the application in Angular and use the [design brief](../frontend-design-prompt.md) for screens and states beyond this example.

| Element | Typeface | Treatment |
| --- | --- | --- |
| Wordmark, headings and result titles | Plus Jakarta Sans | Hearth at 700, Search at 450 and result titles at 600 |
| Search field, controls, body and snippets | Instrument Sans | Regular text and stronger action labels |
| URLs, timestamps and keyboard hints | Geist Mono | Compact technical details |

Use the flame icon with one centred wordmark, a short tagline, a prominent search field and the layered landscape on the homepage. Place the source selector and privacy explanation together. Default to Local. Name the provider before sending a query externally and never switch to Live automatically.

On results pages, replace the landscape with a compact header. Use a single column with blue linked titles, gold match highlights, subtle separators and a single result count. Show freshness where available and identify the source of each blended result. Keep search categories, filters and source selection usable on narrow screens.

### Font licences

Serve the fonts locally. The prototype embeds the following unmodified variable fonts from Google Fonts under the SIL Open Font License 1.1. Its `licenses` template contains the copyright notices and full licence texts. Retain them when packaging the fonts for the application.

| Family and version | SHA-256 of embedded TTF |
| --- | --- |
| [Plus Jakarta Sans 2.071](https://github.com/google/fonts/tree/main/ofl/plusjakartasans) | `89b3fb38aa0d275d7a731d0d817a4f1622b316b4d7fbdedcf02ee9099ff68bc8` |
| [Instrument Sans 1.000](https://github.com/google/fonts/tree/main/ofl/instrumentsans) | `b24f1812584816958afcf22e22d08e44318c5e51651e25d2438efdde389b33b1` |
| [Geist Mono 1.701](https://github.com/google/fonts/tree/main/ofl/geistmono) | `d00e590b8eb3a59acc329b2d044fd143ae935090b7da33199ebee27cc7de8196` |

## Framework and architecture

Use TypeScript and the Angular CLI. Measure the initial download size and load administration routes only when users open them.

- Use standalone components, Angular Router and reactive forms where appropriate.
- Use Signals for local UI state and RxJS for asynchronous request flows, including debounced autocomplete and cancellation of superseded searches.
- Centralise typed REST integration in HttpClient services. Keep search scope and pagination reproducible through URL parameters.
- Use semantic HTML, responsive CSS and the supplied [theme tokens](../../assets/branding/hearth-search-theme.css). Retain system theme detection and persistent manual selection.
- Pin supported Angular, Node.js, TypeScript and RxJS versions using the [Angular compatibility table](https://angular.dev/reference/versions) at scaffolding. Commit the npm lockfile and audit exact direct and transitive dependency licences before adoption.

## Hosting and operations

Build static browser assets using Angular CLI in CI and the container build. Include them in ASP.NET Core's publish output, serving requests to the same origin with a client-route fallback that preserves API and health responses. The runtime image uses ASP.NET Core. Keep provider credentials and administrative authorisation on the server. Use polling for operation progress initially.

## Design and verification

See the [interface design prompt](../frontend-design-prompt.md) for planned screens and interaction states. Confirm layouts on mobile and desktop, keyboard and screen-reader interaction, WCAG AA contrast, theme persistence, search cancellation, partial failures, administrative authorisation, deep linking, and the version-specific corresponding-source link. Verify the production build, dependency audit and integration with the published ASP.NET Core application. Select exact frontend testing tools during scaffolding.
