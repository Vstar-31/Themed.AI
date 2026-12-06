# Backend endpoint review, 30 November 2026

**Scope.** Read-only source review of `Vstar-31/vibefinderai` `main` at `312cda5`. Nothing was run, deployed or probed. Items marked "needs live check" depend on the Render deployment, which was not inspected. Every fix below touches `main` and waits for an explicit go-ahead.

| ID | Severity | Finding | Suggested fix |
| --- | --- | --- | --- |
| F1 | High | A slowapi `Limiter` is created, but no route uses it. Login, register, analyze, metrics auth and the view counter are unlimited. Only the Last.fm proxy budget and a global Gemini limiter (13 per 60 s) exist. | Apply per-route limits, strictest on login, register and metrics auth. |
| F2 | High, needs live check | uvicorn has no trusted-proxy setting. Behind Render, per-client limits may collapse into one shared bucket. | Configure forwarded-header trust, then confirm the key function sees real client addresses. |
| F3 | Medium | `VibeRequest` has no bounds on `text`, `track_limit` or the lists, and there is no request body size limit. | Add field constraints and a body-size cap. |
| F4 | Medium | `UserCreate` has no validation. The signup reply reveals whether an email or username already exists. | Validate fields. Return a uniform reply. |
| F5 | Medium | The metrics passphrase login can be guessed in parallel. The token lasts 7 days and cannot be revoked. | Rate-limit, shorten the token life, add revocation. |
| F6 | Medium | `WebEmbedUrl` in widget packages is not validated. Widget WebViews have no navigation, new-window or permission handlers. | Restrict to https and an allowlist. Add the handlers. Do this before the remote gallery. |
| F7 | Low | The view counter is unauthenticated. | Rate-limit or require auth. |
| F8 | Low | Spotify routes echo exception text to the caller. | Return generic errors and log the detail. |
| F9 | Low | The `/vibes/feed` `limit` has no lower bound. | Constrain to a positive range. |
| F10 | Low | Localhost origins are allowed in production CORS. | Gate them on environment. |
| F11 | Info | WebView2 uses the default profile folder. | Set an explicit `UserDataFolder` under `%LOCALAPPDATA%\ThemeManager.AI` before the installer. |

F6 and F11 are desktop-side and can be done on the Themed.AI repo. F1 to F5 and F7 to F10 are backend changes.
