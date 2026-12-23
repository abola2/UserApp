# 📚 Simple Auth API

A user authentication system built with ASP.NET Core 10 and Entity Framework Core 10. Designed as a backend training exercise for learning modern API development and secure authentication patterns.

## Running with Docker Compose

Start the API and PostgreSQL together using the prebuilt images from GitHub
Container Registry. Generate a password once into `.env` so it is persisted
across restarts and reused with the same database volume:

```sh
[ -f .env ] || { printf 'POSTGRES_PASSWORD=%s\n' "$(openssl rand -hex 24)" > .env && chmod 600 .env; }
docker compose pull
docker compose up -d
```

The API is available at `http://localhost:8080` (override the host port with
`API_PORT`). To update to newer images, run `docker compose pull && docker compose up -d`.
`docker compose down` stops the stack without deleting the PostgreSQL data volume.

### Deployment configuration

- `Accounts__AllowRegistration` (default `true`): set to `false` to disable
  `POST /api/register` (`403 Forbidden`) after creating your accounts on a
  self-hosted instance.
- `RateLimiting__GlobalPermitLimit` / `RateLimiting__GlobalWindow` (defaults
  `100` per `00:01:00`) and `RateLimiting__LoginPermitLimit` /
  `RateLimiting__LoginWindow` (defaults `10` per `00:01:00`).

When running the API outside Compose, set `ConnectionStrings__DefaultConnection`
to a PostgreSQL connection string for a reachable database. The API initializes
the schema on first startup. Existing SQLite data is not imported automatically.

### Deploying behind a reverse proxy

The API runs `UseForwardedHeaders()` before rate limiting (`X-Forwarded-For` and
`X-Forwarded-Proto`), trusting loopback (`127.0.0.1`, `::1`) by default with
`ForwardLimit = 1`. When running inside Docker behind a host reverse proxy
(Caddy, Nginx, Traefik), add your Docker bridge subnet or proxy IP so rate
limiting partitions by real client IP without allowing header spoofing:

```sh
ForwardedHeaders__KnownNetworks__0=172.16.0.0/12
# or specific proxy IP(s):
# ForwardedHeaders__KnownProxies__0=172.18.0.1
```

## Accounts and sessions

- `POST /api/register` accepts `name` and `password`, and returns `201` with
  only `id` and `name`. Invalid input returns `400`; duplicate names return `409`.
- `POST /api/login/user` accepts `name`, `password`, and an optional `deviceName`
  (up to 100 characters). Invalid credentials return `401`. Each login creates
  an independent per-device session (multiple concurrent logins are allowed) and
  returns a JSON token bundle with `Cache-Control: no-store`:
  ```json
  {
    "accessToken": "<64-hex-token>",
    "tokenType": "Bearer",
    "expiresIn": 900,
    "expiresAt": "2026-12-23T16:35:09Z",
    "refreshToken": "<64-hex-token>",
    "refreshExpiresAt": "2027-01-22T16:20:09Z",
    "sessionId": "0194..."
  }
  ```
  Both tokens are 256-bit random opaque values stored only as SHA-256 hashes.
  By default, access tokens expire after 15 minutes, refresh tokens expire after
  30 days (sliding on each rotation), and sessions have a 90-day absolute
  lifetime from login. Override these via `Sessions__AccessTokenLifetime`,
  `Sessions__RefreshTokenLifetime`, and `Sessions__AbsoluteSessionLifetime`
  (as `TimeSpan` values, e.g. `00:15:00`, `30.00:00:00`, `90.00:00:00`).
- `POST /api/login/refresh` accepts `{ "refreshToken": "<token>" }`, rotates
  the refresh token, invalidates the session's previous access token, and
  returns a new token bundle with the same `sessionId`. Unknown, expired,
  revoked, or reused tokens return `401`. Replaying any previously rotated
  refresh token revokes the entire session (including its active access and
  refresh tokens) without affecting other devices.
- Send `Authorization: Bearer <accessToken>` to `GET /api/me` to fetch the
  signed-in account's stable `id` and `name`, or to `POST /api/login/hello` to
  check your session.
- `POST /api/login/logout` revokes only the current device session and its
  refresh tokens and returns `204`.
- `GET /api/sessions` lists the signed-in account's active sessions (`id`,
  `deviceName`, `createdAt`, `lastRefreshedAt`, `expiresAt`, `current`).
  `DELETE /api/sessions/{id}` revokes one of the account's active sessions and
  returns `204` (`404` if missing, already revoked, or owned by another
  account).
  Deploy behind HTTPS outside local development.

Breaking change: `POST /api/login/user` now returns the JSON object above
instead of a single token string. Clients using the previous single-string
response or the legacy cookie/raw-token header must sign in again, read
`accessToken`/`refreshToken`, and call `POST /api/login/refresh` when the
access token expires. On startup the API adds the `UserSessions` and
`RefreshTokens` tables to existing databases and adds a unique username index
if missing. If an existing database already contains duplicate names, resolve
them before deploying this version.

### Account tests

With the .NET 10 SDK installed and Docker running, run `dotnet test` from the
repository root. The xUnit suite hosts the real API and uses Testcontainers to
start and remove an isolated PostgreSQL/PostGIS database. No Compose stack or
database configuration is needed.

## Completed activities

Record GPS points locally during an activity, such as a run or walk, even
when offline. After Finish, keep the completed activity locally until upload
succeeds. There is no live upload endpoint. If the access token has expired,
call `POST /api/login/refresh` (or sign in again if the refresh token has
expired or been revoked) before syncing; keep pending activities tied to the
account that recorded them.

All activity endpoints require `Authorization: Bearer <token>`:

- `POST /api/activities` saves one completed activity and returns `201` with its summary
  and a detail URL. Retrying the same ID under the same account returns `200`
  with the original summary and does not overwrite the route.
- `GET /api/activities?offset=0&limit=50&archived=false` lists the account's summaries, newest first,
  without GPS points. The maximum limit is 100. Omit `archived` to list both
  active and archived activities; every summary and detail includes `archived`.
- `PATCH /api/activities/{id}` with `{ "archived": true }` archives an activity
  (or `false` restores it) without deleting its route and returns the updated
  summary. A missing activity or one owned by another account returns `404`.
- `GET /api/activities/changes?cursor=0&limit=50` returns edits since a cursor
  without refetching all history: `{ cursor, hasMore, upserted, deleted }`.
  `upserted` holds summaries of activities uploaded or archived/restored since
  the cursor, `deleted` holds IDs deleted since then. Start with `cursor=0`,
  apply the page, store the returned `cursor`, and repeat while `hasMore` is
  true. The limit is 1–100.
- `GET /api/activities/{id}` returns the summary and ordered timed points. A
  missing activity or one owned by another account returns `404`.
- `DELETE /api/activities/{id}` deletes the caller's activity and GPS points,
  records a deletion tombstone for sync reconciliation, and returns `204`
  idempotently.

```json
{
  "id": "30f02879-67b5-4800-83b8-663829be58f4",
  "startedAt": "2026-12-13T09:00:00Z",
  "durationMs": 4000,
  "points": [
    { "lat": 51.507351, "lon": -0.127758, "elapsedMs": 0 },
    { "lat": 51.507410, "lon": -0.127665, "elapsedMs": 4000 }
  ]
}
```

Generate the ID on the phone and reuse it across retries. `elapsedMs` is time
since the activity started, not time since the previous sample. Uploads default
to 2–100,000 points and at most 16 MiB. Set `ActivityUpload__MaxPoints` and
`ActivityUpload__MaxRequestBytes` to tune these independently. Restart the API
(or run `docker compose up -d` to apply updated Compose environment variables)
without rebuilding the image. A reverse proxy may enforce its own body limit.
Points are stored as PostGIS
`geometry(Point, 4326)` with longitude as X and latitude as Y.

The Compose database image includes PostGIS. For external PostgreSQL, install
PostGIS and ensure the extension exists or allow the API startup role to
create it. Startup adds activity tables without dropping account data.

### Point telemetry and summary metrics

Each point may also carry optional `altitude` (meters), `verticalAccuracy`
(meters, nonnegative), `speed` (m/s, nonnegative) and `segment` (integer,
default `0`). Missing readings stay `null` and are returned as sent. Increment
`segment` after a resume or a long GPS gap so clients can break the route line
and restart elevation tracking.

Uploads may include `distanceMeters`. When omitted, the server sums the
distance between consecutive points within the same segment, skipping gaps over
five minutes and speeds above 25 m/s. History summaries and activity detail
return `activeDurationMs` and `distanceMeters`, so lists do not need GPS points.

### Pauses

The client records pause and resume times locally and includes completed
intervals in the same upload, for example
`"pauses": [{ "startElapsedMs": 1000, "endElapsedMs": 2500 }]`.
Both offsets use the same timeline as the GPS samples and must be within
`durationMs`. Send intervals in chronological order without overlaps; gaps
between GPS samples are never assumed to be pauses.

Activity detail returns `pauses` and `activeDurationMs` (total duration minus
paused time). `durationMs` and point timestamps still include paused time.
Uploads that omit pauses and previously saved activities have an empty pause
list and an active duration equal to their total duration. Pause data is
stored in the activity's `jsonb` metadata, not on individual GPS points.

### Transfer compression

For uploads, gzip the JSON bytes and send `Content-Type: application/json`
and `Content-Encoding: gzip`. Plain JSON still works. The configured byte
limit also applies to the decompressed JSON, and the point limit is unchanged.

For history and activity detail, send `Accept-Encoding: gzip` to receive
compressed JSON when negotiated. Browsers normally negotiate and decode
this automatically; for example, use `curl --compressed` to do the same.
