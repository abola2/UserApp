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
