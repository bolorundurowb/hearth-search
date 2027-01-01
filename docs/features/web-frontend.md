# Angular web frontend

The [technical plan](../technical-plan.md#8-web-api-and-frontend) schedules the Angular interface for Phase 5. Search and administration will share a single browser application.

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
