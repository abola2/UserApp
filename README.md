# 📚 Simple Auth API

A user authentication system built with ASP.NET Core 10 and Entity Framework Core 10. Designed as a backend training exercise for learning modern API development and secure authentication patterns.

## Running locally

Start the API and PostgreSQL together with Docker Compose. Generate a local
password once and reuse it when restarting the stack with the same database volume.

```sh
export POSTGRES_PASSWORD="$(openssl rand -hex 24)"
docker compose up --build
```

The API is available at `http://localhost:8080`. `docker compose down` stops
the stack without deleting the PostgreSQL data volume.

When running the API outside Compose, set `ConnectionStrings__DefaultConnection`
to a PostgreSQL connection string for a reachable database. The API initializes
the schema on first startup. Existing SQLite data is not imported automatically.

## Accounts and sessions

- `POST /api/register` accepts `name` and `password`, and returns `201` with
  only `id` and `name`. Invalid input returns `400`; duplicate names return `409`.
- `POST /api/login/user` accepts the same credentials and returns a session
  token as a string. Invalid credentials return `401`. A new login replaces
  the account's previous session; sessions expire after 12 hours.
- Send `Authorization: Bearer <token>` to `POST /api/login/hello` and the book
  endpoints. `POST /api/login/logout` revokes the current token and returns `204`.
  Deploy behind HTTPS outside local development.

Clients using the old cookie or raw-token header must sign in again and switch
to the Bearer header. On startup the API adds a unique username index to
existing databases. If an existing database already contains duplicate names,
resolve them before deploying this version.
