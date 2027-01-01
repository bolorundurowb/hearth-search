# Angular web frontend

Status: planned for Phase 5 of the [technical implementation plan](../../TECHNICAL_PLAN.md#8-web-api-and-frontend).

## Framework and architecture

Use Angular with TypeScript and Angular CLI to establish consistent component, routing, dependency injection and form conventions across search and administration. Angular's larger framework footprint warrants monitoring initial bundle size and lazy-loading administrative features.

- Use standalone components, Angular Router and reactive forms where appropriate.
- Use Signals for local UI state and RxJS for asynchronous request flows, including debounced autocomplete and cancellation of superseded searches.
- Centralize typed REST integration in HttpClient services. Keep search scope and pagination reproducible through URL parameters.
- Use semantic HTML, responsive CSS and the supplied [theme tokens](../../assets/branding/hearth-search-theme.css). Retain system theme detection and persistent manual selection.
- Pin supported Angular, Node.js, TypeScript and RxJS versions using the [Angular compatibility table](https://angular.dev/reference/versions) at scaffolding. Commit the npm lockfile and audit exact direct and transitive dependency licenses before adoption.

## Hosting and operations

Build static browser assets using Angular CLI in CI and the container build. Include them in ASP.NET Core's publish output, serving requests to the same origin with a client-route fallback that preserves API and health responses. The runtime image uses ASP.NET Core. Keep provider credentials and administrative authorization on the server. Use polling for operation progress initially.

## Design and verification

See the [interface design prompt](../frontend-design-prompt.md) for planned screens and interaction states. Confirm layouts on mobile and desktop, keyboard and screen-reader interaction, WCAG AA contrast, theme persistence, search cancellation, partial failures, administrative authorization, deep linking, and the version-specific corresponding-source link. Verify the production build, dependency audit and integration with the published ASP.NET Core application. Select exact frontend testing tools during scaffolding.
