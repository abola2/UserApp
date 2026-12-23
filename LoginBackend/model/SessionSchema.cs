using Microsoft.EntityFrameworkCore;

namespace LoginBackend.model;

internal static class SessionSchema
{
    // EnsureCreated does not add tables to a database that already has earlier release tables.
    internal static void EnsureCreated(UserDatabase db) => db.Database.ExecuteSqlRaw("""
        CREATE TABLE IF NOT EXISTS "UserSessions" (
            "Id" uuid NOT NULL,
            "UserId" text NOT NULL,
            "AccessTokenHash" character varying(64) NOT NULL,
            "AccessTokenExpiresAt" timestamp with time zone NOT NULL,
            "CreatedAt" timestamp with time zone NOT NULL,
            "LastRefreshedAt" timestamp with time zone NOT NULL,
            "AbsoluteExpiresAt" timestamp with time zone NOT NULL,
            "RevokedAt" timestamp with time zone NULL,
            "DeviceName" character varying(100) NULL,
            CONSTRAINT "PK_UserSessions" PRIMARY KEY ("Id"),
            CONSTRAINT "FK_UserSessions_Users_UserId" FOREIGN KEY ("UserId") REFERENCES "Users" ("Uuid") ON DELETE CASCADE
        );
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_UserSessions_AccessTokenHash" ON "UserSessions" ("AccessTokenHash");
        CREATE INDEX IF NOT EXISTS "IX_UserSessions_UserId" ON "UserSessions" ("UserId");

        CREATE TABLE IF NOT EXISTS "RefreshTokens" (
            "Id" uuid NOT NULL,
            "SessionId" uuid NOT NULL,
            "TokenHash" character varying(64) NOT NULL,
            "CreatedAt" timestamp with time zone NOT NULL,
            "ExpiresAt" timestamp with time zone NOT NULL,
            "ConsumedAt" timestamp with time zone NULL,
            "ReplacedByTokenId" uuid NULL,
            "RevokedAt" timestamp with time zone NULL,
            CONSTRAINT "PK_RefreshTokens" PRIMARY KEY ("Id"),
            CONSTRAINT "FK_RefreshTokens_UserSessions_SessionId" FOREIGN KEY ("SessionId") REFERENCES "UserSessions" ("Id") ON DELETE CASCADE
        );
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_RefreshTokens_TokenHash" ON "RefreshTokens" ("TokenHash");
        CREATE INDEX IF NOT EXISTS "IX_RefreshTokens_SessionId" ON "RefreshTokens" ("SessionId");
        """);
}
