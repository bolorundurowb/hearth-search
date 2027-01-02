# Sign-in and access control

[Issue 62](https://github.com/bolorundurowb/hearth-search/issues/62) adds named accounts and optional private search. Existing deployments keep anonymous search and their administrator bearer token. No database migration is needed.

## Permissions

| Visitor | Search, suggestions, settings, index status, click metrics and report submission | Crawl, index, configuration, report moderation, session revocation and [Operations](operator-alerts.md) |
| --- | --- | --- |
| Anonymous | Allowed unless `Browser__RequireSignIn=true` | Denied |
| Search-only account | Allowed | Denied |
| Operator account or administrator token | Allowed | Allowed |

Feature flags, forwarding consent and rate limits still apply. Static files, the access policy, sign-in, sign-out and health probes remain reachable on a private instance. Restrict probes at the reverse proxy if necessary. A missing, expired or revoked credential returns 401. A search-only session attempting management receives 403.

## Configure accounts

Use HTTPS. Generate a separate random access key for each person, for example with `openssl rand -hex 32`. Supply keys through a secret store. Do not record request bodies, bearer headers or session responses. The deployment supplies the following environment variables. Replace both placeholders with distinct secrets before starting the application.

```text
Browser__RequireSignIn=true
Browser__Users__0__Name=Ada
Browser__Users__0__Role=operator
Browser__Users__0__Key=<operator secret>
Browser__Users__1__Name=Ola
Browser__Users__1__Role=search-only
Browser__Users__1__Key=<search secret>
```

Configure up to 256 users. Names contain 1–64 ASCII letters, digits, dots, hyphens or underscores. They must be unique ignoring case. Sign in using the configured case. The name `admin` is reserved for the existing `Browser__AdminToken`. Keys must be unique, contain 32–256 characters without whitespace and differ from the administrator token. Private search requires at least one operator or the administrator token.

Choose **Sign in** on a public instance with accounts. Private instances show the form immediately. Enter the account name and access key. Operators can then open **Administration**. **Sign out** revokes the current session. Reloading forgets the session in the tab. Sessions expire after 15 minutes even while active. Saved items, optional history, preferences and browser history remain on the device and can be visible to the next person using the same browser profile. Use a separate profile on shared devices.

## Change access and recover administration

- To migrate from token access, add an operator account, restart and verify that it can open **Administration**. Set `Browser__RequireSignIn=true` if appropriate. Remove the token and restart once all clients have moved to named accounts. The original **Connect** flow still works on public instances with a token.
- To revoke every current session for a name, send an operator-authenticated `DELETE /api/sessions/Ada`. A revoked tab returns to sign-in on its next authenticated request. Previously admitted work can finish. The key still permits signing in again.
- To revoke a key permanently, remove the user or rotate the key and restart. Change roles in deployment configuration and restart. A restart clears all sessions. A single instance keeps sessions in process memory.
- If locked out, use deployment access to set a new random `Browser__AdminToken`, correct invalid options and restart. On a private instance sign in as `admin` with that token. Restore a named operator, verify access and remove the temporary token. Restart again. Session revocation cannot invalidate the long-lived deployment token itself.

## HTTP contract

| Endpoint | Behaviour |
| --- | --- |
| GET `/api/access` | Reports whether sign-in is required, whether the form is available and the deployed source link. |
| POST `/api/session` | Send JSON fields `name` and `key`. Returns a random bearer token, name, role and UTC expiry. Invalid credentials return 401. |
| DELETE `/api/session` | Discards the supplied session and returns 204. |
| DELETE `/api/sessions/{name}` | Operators revoke all sessions for the exact name. Returns 204. |

Pass the session as `Authorization: Bearer <token>`. The application holds it only in tab memory. The server limits sign-in bodies to 4 KiB, attempts to 60 per instance per minute and live sessions to 1,024. Rate or session exhaustion returns 429. Apply per-client limits at the reverse proxy. See the [operations guide](../operations.md#secrets).

## Verification

The integration suite checks anonymous and private requests, token compatibility, role changes across restart, sign-out, revocation and expiry with a controlled clock. Configuration tests cover operator recovery requirements and duplicate identities. The browser suite exercises keyboard sign-in, role-specific navigation, sign-out, revocation and contrast, labels and horizontal scrolling at 360 and 1280 pixels in both themes.
